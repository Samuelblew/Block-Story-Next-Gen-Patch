using System.Collections.Concurrent;
using Blocksters.MathLib;
using Blocksters.Terrain.chunk;
using Blocksters.Terrain.renderer;
using UnityEngine;
using UnityEngine.Rendering;

internal sealed class WorldBounce
{
    private const int Halo = 5;
    private const int Width = BounceAtlas.TileCells + Halo * 2;
    private const int Area = Width * Width;
    private const int Count = Area * Width;
    private int propagationPasses = 8;
    private const int PageWidth = BounceAtlas.PageWidth;
    private const int PageVoxels = PageWidth * PageWidth * PageWidth;
    private static readonly int Strength = Shader.PropertyToID("_BSBounceStrength");
    private static readonly int Sun = Shader.PropertyToID("_BSBounceSun");
    private static readonly int Clock = Shader.PropertyToID("_BSBounceClock");
    private static readonly int[] Offsets = { Area, -Area, -1, 1, -Width, Width };
    private static readonly Vector3 HalfBlock = Vector3.one * 0.5f;

    private readonly Block[] blocks = new Block[Count];
    private readonly bool[] solid = new bool[Count];
    private readonly Irradiance[] seeds = new Irradiance[Count];
    private readonly Color32[] pixels = new Color32[PageVoxels * 2];
    private Irradiance[] light = new Irradiance[Count];
    private Irradiance[] scratch = new Irradiance[Count];
    private readonly BounceAtlas fine = new BounceAtlas("Fine", 5, 1);
    private readonly BounceAtlas broad = new BounceAtlas("Broad", 7, 4);
    private readonly ConcurrentQueue<Vector3Int> changedBlocks = new ConcurrentQueue<Vector3Int>();
    private readonly Vector3[] palette = new Vector3[256];
    private readonly bool[] paletteValid = new bool[256];
    private Texture textureAtlas;
    private Vector2 atlasScale;
    private Vector2 atlasOffset;
    private IWorld world;
    private Vector3Int origin;
    private Vector3Int tile;
    private BounceAtlas baking;
    private int pass = -1;
    private int cursor;
    private int publishedFine;
    private int publishedBroad;
    private float nextResolve;
    private Vector3 skyDirection;
    private Lamp testLamp;
    private Lamp equipmentLamp;

    public void Update(Camera camera, Material terrain, Light sky, Vector4 skyLight, Light test,
        Light equipment, float strength, System.Action<string> report)
    {
        var database = MasterDatabase.instance;
        IWorld activeWorld = database != null && database.terrain != null ? database.terrain.world : null;
        if (camera == null || terrain == null || activeWorld == null || strength <= 0f ||
            (SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) == 0 ||
            SystemInfo.maxTextureSize < 6272 || !SystemInfo.SupportsTextureFormat(TextureFormat.RGBAFloat))
        {
            Clear();
            return;
        }

        if (!ReferenceEquals(world, activeWorld))
        {
            Clear();
            world = activeWorld;
            world.BlockPlacedEvent += OnBlockPlaced;
        }
        var atlas = terrain.GetTexture("_MainTex");
        if (atlas == null)
        {
            Shader.SetGlobalFloat(Strength, 0f);
            return;
        }
        Vector2 scale = terrain.GetTextureScale("_MainTex");
        Vector2 offset = terrain.GetTextureOffset("_MainTex");
        if (atlas != textureAtlas || scale != atlasScale || offset != atlasOffset)
        {
            ReadPalette(atlas, scale, offset);
            textureAtlas = atlas;
            atlasScale = scale;
            atlasOffset = offset;
            ClearPages();
        }

        float now = Time.unscaledTime;
        var direction = new Vector3(skyLight.x, skyLight.y, skyLight.z);
        float elevation = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.08f, 0.72f, direction.y));
        var temperature = skyLight.w < 0f ? new Vector3(0.56f, 0.79f, 1.06f)
            : Vector3.Lerp(new Vector3(1.18f, 0.69f, 0.41f), new Vector3(1.05f, 0.98f, 0.89f), elevation);
        Vector3 skyColor = sky != null
            ? Vector3.Scale(LightColor(sky), temperature) * Mathf.Abs(skyLight.w)
            : Vector3.zero;
        Shader.SetGlobalVector(Sun, skyColor);
        Shader.SetGlobalFloat(Clock, now);
        Shader.SetGlobalFloat(Strength, strength);
        for (int i = 0; i < 64 && changedBlocks.TryDequeue(out var changed); i++)
        {
            fine.Invalidate(changed);
            broad.Invalidate(changed);
        }

        Vector3Int center = Vector3Int.FloorToInt(camera.transform.position);
        double deadline = Time.realtimeSinceStartupAsDouble + 0.0018;
        for (int work = 0; work < 24000 && Time.realtimeSinceStartupAsDouble < deadline; work += 256)
        {
            if (pass < 0)
            {
                if (now < nextResolve)
                    return;
                if (!SelectTile(center, now))
                {
                    nextResolve = now + 0.07f;
                    return;
                }
                origin = tile * baking.Span - Vector3Int.one * (Halo * baking.Step);
                skyDirection = direction.y > 0.01f ? direction : Vector3.up;
                testLamp = new Lamp(test);
                equipmentLamp = new Lamp(equipment);
                propagationPasses = baking.Step == 1 ? 8 : 4;
                pass = 0;
                cursor = 0;
            }
            if (!Advance(256))
                continue;
            baking.Publish(tile, pixels, now);
            if (baking == fine && ++publishedFine == 1)
                report("Luz indireta em paginas fixas do terreno ativa.");
            if (baking == broad && ++publishedBroad == 8)
                report("Luz indireta distante ativa, paginas de 48 blocos.");
            pass = -1;
            return;
        }
    }

    private bool SelectTile(Vector3Int center, float now)
    {
        // Interleave new coverage and refreshes so nearby edits do not wait behind the horizon.
        int phase = (publishedFine + publishedBroad) % 9;
        if (phase == 0 && fine.TrySelect(world, center, now, false, 1, out tile))
        {
            baking = fine;
            return true;
        }
        if (phase != 1 && phase != 4 && phase != 7 &&
            broad.TrySelect(world, center, now, true, 4, out tile))
        {
            baking = broad;
            return true;
        }
        if (fine.TrySelect(world, center, now, phase != 7, 2, out tile))
        {
            baking = fine;
            return true;
        }
        baking = broad;
        return broad.TrySelect(world, center, now, false, 4, out tile);
    }

    private bool Advance(int budget)
    {
        int step = baking.Step;
        int end = Mathf.Min(cursor + budget, Count);
        for (; cursor < end; cursor++)
        {
            int x = cursor % Width;
            int y = cursor / Area;
            int z = cursor / Width % Width;
            if (pass == 0)
            {
                Block block = world[origin.x + x * step + step / 2, origin.y + y * step + step / 2,
                    origin.z + z * step + step / 2];
                blocks[cursor] = block;
                BlockType type = block.type;
                solid[cursor] = type == BlockTypes.Unknown || type.cullOthers;
                continue;
            }

            bool interior = x > 0 && x < Width - 1 && y > 0 && y < Width - 1 && z > 0 && z < Width - 1;
            if (pass == 1)
            {
                Irradiance incident = interior && !solid[cursor] ? Seed(cursor, new Vector3(x, y, z) + HalfBlock) : default;
                seeds[cursor] = incident;
                light[cursor] = incident;
                continue;
            }

            Irradiance result = default;
            if (interior && !solid[cursor])
            {
                Irradiance spread = default;
                foreach (int side in Offsets)
                {
                    Irradiance neighbor = light[cursor + side];
                    spread.Sky = MaxComponent(spread.Sky, neighbor.Sky);
                    spread.Local = MaxComponent(spread.Local, neighbor.Local);
                }
                result.Sky = MaxComponent(seeds[cursor].Sky, spread.Sky * 0.80f);
                result.Local = MaxComponent(seeds[cursor].Local, spread.Local * 0.80f);
            }
            scratch[cursor] = result;
            const int pageStart = Halo - 1;
            if (pass == propagationPasses + 1 &&
                (uint)(x - pageStart) < PageWidth && (uint)(y - pageStart) < PageWidth &&
                (uint)(z - pageStart) < PageWidth)
            {
                int pixel = x - pageStart + PageWidth * (y - pageStart + PageWidth * (z - pageStart));
                float occlusion = ContactOcclusion(cursor);
                pixels[pixel] = Encode(result.Sky, occlusion);
                pixels[pixel + PageVoxels] = Encode(result.Local, occlusion);
            }
        }
        if (cursor < Count)
            return false;

        if (pass >= 2)
            (light, scratch) = (scratch, light);
        cursor = 0;
        return ++pass > propagationPasses + 1;
    }

    private Irradiance Seed(int cell, Vector3 position)
    {
        Irradiance result = default;
        int step = baking.Step;
        for (int side = 0; side < Offsets.Length; side++)
        {
            Block donor = blocks[cell - Offsets[side]];
            BlockType type = donor.type;
            if (type.air || type.liquid || !type.visible || !type.solid || type == BlockTypes.Unknown)
                continue;
            Vector3 normal = BlockFace.normalf[side];
            BlockLight baked = blocks[cell].light;
            Vector3 facePosition = (Vector3)origin + (position - normal * 0.43f) * step;
            if (step > 1)
            {
                // Locate the face between the sampled cells before reading its material and light.
                Vector3Int sample = origin + Vector3Int.FloorToInt((position - normal) * step);
                Vector3Int axis = Vector3Int.RoundToInt(normal);
                for (int i = 1; i <= step; i++)
                {
                    sample += axis;
                    Block next = world[sample.x, sample.y, sample.z];
                    if (!next.type.solid)
                    {
                        baked = next.light;
                        facePosition = (Vector3)sample + HalfBlock - normal * 0.43f;
                        break;
                    }
                    donor = next;
                }
                type = donor.type;
                if (type.liquid || type == BlockTypes.Unknown)
                    continue;
            }
            Surface face = type.GetSurface(side, donor);
            if (!face.Visible || face.Texture >= palette.Length || !paletteValid[face.Texture])
                continue;
            int hue = RYBUtil.RGBEnc2[face.Hue & 63];
            const float tintScale = 1f / 15f;
            Vector3 reflectance = Vector3.Scale(palette[face.Texture],
                new Vector3((hue >> 8) & 15, (hue >> 4) & 15, hue & 15) * tintScale);
            if (reflectance.sqrMagnitude < 0.003f)
                continue;

            Vector3 local = new Vector3(baked.R, baked.G, baked.B) * (0.36f / 15f);
            if (step == 1)
                local += testLamp.At(this, facePosition, normal) + equipmentLamp.At(this, facePosition, normal);
            float facing = Vector3.Dot(normal, skyDirection);
            if (facing > 0.01f && !Blocked(facePosition, skyDirection, 15f))
                result.Sky += reflectance * (0.32f * facing * Mathf.Lerp(0.18f, 1f, baked.S / 15f));
            result.Local += Vector3.Scale(reflectance, local) * 0.32f;
        }
        return result;
    }

    private float ContactOcclusion(int cell)
    {
        int solids = 0;
        int corners = 0;
        bool Face(int index) => solid[cell + Offsets[index]];
        for (int i = 0; i < Offsets.Length; i++)
            if (Face(i))
                solids++;
        for (int y = 0; y < 2; y++)
        for (int x = 2; x < 4; x++)
            if (Face(y) && Face(x))
                corners++;
        for (int y = 0; y < 2; y++)
        for (int z = 4; z < 6; z++)
            if (Face(y) && Face(z))
                corners++;
        for (int x = 2; x < 4; x++)
        for (int z = 4; z < 6; z++)
            if (Face(x) && Face(z))
                corners++;
        return Mathf.Clamp01(1f - solids * 0.07f - corners * 0.09f);
    }

    private static Vector3 MaxComponent(Vector3 first, Vector3 second) =>
        new Vector3(Mathf.Max(first.x, second.x), Mathf.Max(first.y, second.y), Mathf.Max(first.z, second.z));

    private bool Blocked(Vector3 position, Vector3 direction, float distance)
    {
        for (float travel = 0.51f; travel < distance; travel += travel < 3f ? 0.76f : 1.4f)
        {
            Vector3Int cell = Vector3Int.FloorToInt(position + direction * travel);
            Vector3Int relative = cell - origin;
            bool cached = baking.Step == 1 && (uint)relative.x < Width && (uint)relative.y < Width &&
                (uint)relative.z < Width;
            if (cached ? solid[relative.x + relative.z * Width + relative.y * Area]
                : world[cell.x, cell.y, cell.z].type.cullOthers)
                return true;
        }
        return false;
    }


    private void ReadPalette(Texture atlas, Vector2 scale, Vector2 offset)
    {
        var target = RenderTexture.GetTemporary(128, 256, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        var copy = new Texture2D(128, 256, TextureFormat.RGBA32, false, true);
        RenderTexture previous = RenderTexture.active;
        bool previousSrgbWrite = GL.sRGBWrite;
        try
        {
            GL.sRGBWrite = false;
            Graphics.Blit(atlas, target);
            RenderTexture.active = target;
            copy.ReadPixels(new Rect(0, 0, copy.width, copy.height), 0, 0, false);
            var colors = copy.GetPixels32();
            for (int tile = 0; tile < palette.Length; tile++)
            {
                Vector2 start = offset + Vector2.Scale(scale, new Vector2(tile & 7, tile >> 3));
                paletteValid[tile] = start.x >= -0.01f && start.y >= -0.01f &&
                    start.x + scale.x * 0.7f < 1f && start.y + scale.y * 0.7f < 1f;
                if (!paletteValid[tile])
                    continue;
                Vector3 color = Vector3.zero;
                float weight = 0f;
                for (int y = 1; y <= 5; y++)
                for (int x = 1; x <= 5; x++)
                {
                    int u = Mathf.Clamp((int)((start.x + scale.x * x / 6f) * copy.width), 0, copy.width - 1);
                    int v = Mathf.Clamp((int)((start.y + scale.y * y / 6f) * copy.height), 0, copy.height - 1);
                    Color32 sample = colors[u + v * copy.width];
                    float alpha = sample.a / 255f;
                    color += new Vector3(sample.r, sample.g, sample.b) * (alpha / 255f);
                    weight += alpha;
                }
                palette[tile] = color / Mathf.Max(1f, weight);
            }
        }
        finally
        {
            GL.sRGBWrite = previousSrgbWrite;
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(target);
            Object.Destroy(copy);
        }
    }

    private static Vector3 LightColor(Light light)
    {
        Color color = QualitySettings.activeColorSpace == ColorSpace.Linear ? light.color.linear : light.color;
        return new Vector3(color.r, color.g, color.b) * light.intensity;
    }

    private static byte Encode(float value) => (byte)Mathf.RoundToInt(Mathf.Clamp01(value * 2f) * 255f);

    private static Color32 Encode(Vector3 value, float occlusion) => new Color32(
        Encode(value.x), Encode(value.y), Encode(value.z),
        (byte)Mathf.RoundToInt(Mathf.Clamp01(occlusion) * 255f));

    private void ClearPages()
    {
        fine.Clear();
        broad.Clear();
        pass = -1;
        nextResolve = 0f;
        publishedFine = 0;
        publishedBroad = 0;
    }

    private void OnBlockPlaced(Vector3i position, Block block) =>
        // PriorityWorld.set_Item raises this for placement and removal.
        changedBlocks.Enqueue(new Vector3Int(position.X, position.Y, position.Z));

    public void Clear()
    {
        Shader.SetGlobalFloat(Strength, 0f);
        if (world != null)
            world.BlockPlacedEvent -= OnBlockPlaced;
        world = null;
        while (changedBlocks.TryDequeue(out _))
        {
        }
        ClearPages();
    }

    private struct Irradiance
    {
        public Vector3 Sky;
        public Vector3 Local;

        public static Irradiance operator +(Irradiance first, Irradiance second) =>
            new Irradiance { Sky = first.Sky + second.Sky, Local = first.Local + second.Local };

        public static Irradiance operator *(Irradiance value, float weight) =>
            new Irradiance { Sky = value.Sky * weight, Local = value.Local * weight };
    }


    private readonly struct Lamp
    {
        private readonly Vector3 worldPosition;
        private readonly Vector3 radiance;
        private readonly float range;

        public Lamp(Light source)
        {
            bool enabled = source != null && source.isActiveAndEnabled;
            worldPosition = enabled ? source.transform.position : Vector3.zero;
            radiance = enabled ? LightColor(source) : Vector3.zero;
            range = enabled ? Mathf.Min(source.range, 10f) : 0f;
        }

        public Vector3 At(WorldBounce volume, Vector3 surface, Vector3 normal)
        {
            if (range <= 0f)
                return Vector3.zero;
            Vector3 span = worldPosition - surface;
            float length = span.magnitude;
            if (length < 0.001f || length >= range)
                return Vector3.zero;
            Vector3 direction = span / length;
            float cosine = Vector3.Dot(direction, normal);
            if (cosine <= 0f || volume.Blocked(surface, direction, length - 0.25f))
                return Vector3.zero;
            float falloff = 1f - length / range;
            return radiance * (cosine * falloff * falloff);
        }
    }
}
