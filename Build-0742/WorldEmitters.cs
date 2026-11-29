using System.Collections.Generic;
using Blocksters.Terrain.chunk;
using UnityEngine;

internal sealed class WorldEmitters
{
    private const int Radius = 22;
    private const int BlocksPerFrame = 3200;
    private static readonly Vector3Int[] SearchOffsets = CreateSearchOffsets();
    private const int Capacity = 8;
    private const int ShadowSlots = 4;
    private const float LightRange = 13f;
    private static readonly int Emitters = Shader.PropertyToID("_BSWorldEmitters");
    private static readonly int WeightsA = Shader.PropertyToID("_BSEmitterWeightsA");
    private static readonly int WeightsB = Shader.PropertyToID("_BSEmitterWeightsB");
    private static readonly Vector3Int[] Faces =
        { Vector3Int.up, Vector3Int.right, Vector3Int.left, Vector3Int.forward, Vector3Int.back, Vector3Int.down };
    private readonly Vector3Int?[] assignedTiles = new Vector3Int?[Capacity];
    private readonly float[] weights = new float[Capacity];
    private readonly Light[] lights = new Light[Capacity];
    private readonly Vector4[] positions = new Vector4[Capacity];
    private readonly List<Source> closest = new List<Source>(Capacity + 1);
    private readonly List<Source> nearby = new List<Source>(Capacity);
    private readonly List<Source> distant = new List<Source>(Capacity);
    private readonly List<Source> pool = new List<Source>(Capacity * 2);
    private Vector3Int center;
    private Vector3 rankOrigin;
    private int cursor = SearchOffsets.Length;
    private IWorld lastWorld;
    private Light liquidFill;

    private float nextScan;
    private float nextNearby;
    private int previousCount = -1;

    public void Update(Transform player, Vector3 bodyPosition, System.Action<string> report)
    {
        var database = MasterDatabase.instance;
        IWorld world = database != null && database.terrain != null ? database.terrain.world : null;
        if (player == null || world == null)
        {
            Clear();
            return;
        }

        if (!ReferenceEquals(world, lastWorld))
        {
            Clear();
            lastWorld = world;
        }

        rankOrigin = player.position;
        UpdateLiquidFill(world, bodyPosition);
        if (Time.unscaledTime < nextNearby)
            return;
        nextNearby = Time.unscaledTime + 0.25f;
        Vector3Int playerBlock = Vector3Int.FloorToInt(player.position);
        ScanDistant(world, playerBlock);
        pool.Clear();
        foreach (Vector3Int offset in SearchOffsets)
        {
            if (offset.sqrMagnitude > 64)
                break;
            if (TryGetSource(world, playerBlock + offset, out Source source))
                Consider(pool, source);
        }
        foreach (Source candidate in distant)
        {
            if ((candidate.Tile - playerBlock).sqrMagnitude <= 64)
                continue;
            if (TryGetSource(world, candidate.Tile, out Source source))
                Consider(pool, source);
        }
        nearby.Clear();
        nearby.AddRange(pool);
        Apply(report);
    }

    private void ScanDistant(IWorld world, Vector3Int playerBlock)
    {
        if (cursor >= SearchOffsets.Length)
        {
            if (Time.unscaledTime < nextScan)
                return;
            center = playerBlock;
            closest.Clear();
            cursor = 0;
        }

        int limit = Mathf.Min(cursor + BlocksPerFrame, SearchOffsets.Length);
        while (cursor < limit)
        {
            Vector3Int offset = SearchOffsets[cursor++];
            Vector3Int tile = center + offset;
            if (TryGetSource(world, tile, out Source source))
                Consider(closest, source);
        }

        if (cursor < SearchOffsets.Length)
            return;
        cursor = SearchOffsets.Length;
        distant.Clear();
        distant.AddRange(closest);
        nextScan = Time.unscaledTime + 0.16f;
    }

    private void Consider(List<Source> list, Source source)
    {
        float score = Score(source);
        int index = list.Count;
        for (int i = 0; i < list.Count; i++)
        {
            if (score > Score(list[i]))
            {
                index = i;
                break;
            }
        }
        if (index >= Capacity && list.Count >= Capacity)
            return;
        list.Insert(index, source);
        if (list.Count > Capacity)
            list.RemoveAt(list.Count - 1);
    }

    private int CompareScore(Source left, Source right) => Score(right).CompareTo(Score(left));

    private float Score(Source source)
    {
        float falloff = 1f / (1f + Vector3.Distance(source.Position, rankOrigin));
        float score = source.Strength * falloff;
        if (source.Liquid)
            score *= 0.22f;
        return score;
    }

    private static bool TryGetSource(IWorld world, Vector3Int tile, out Source source)
    {
        source = default;
        Block block = world[tile.x, tile.y, tile.z];
        if (block.type.liquid && !IsLiquidAnchor(world, tile))
            return false;
        BlockLight emission = block.type.getLight(block);
        int peak = Mathf.Max(emission.R, Mathf.Max(emission.G, emission.B));
        if (peak < 4)
            return false;

        Vector3 centerPoint = (Vector3)tile + new Vector3(0.5f, 0.5f, 0.5f);
        Vector3 push = Vector3.zero;
        int openingCount = 0;
        Vector3Int firstOpening = Vector3Int.up;
        foreach (Vector3Int face in Faces)
        {
            Vector3Int neighbor = tile + face;
            Block beside = world[neighbor.x, neighbor.y, neighbor.z];
            if (beside.type.solid || beside.type.cullOthers)
                continue;
            openingCount++;
            if (openingCount == 1)
                firstOpening = face;
            push += (Vector3)face;
        }
        if (block.type.solid && openingCount == 0)
            return false;

        Vector3 position;
        bool castShadows;
        if (block.type.liquid)
        {
            position = centerPoint;
            castShadows = false;
        }
        else if (!block.type.solid)
        {
            position = push.sqrMagnitude > 0.01f
                ? centerPoint + push.normalized * 0.32f
                : centerPoint + Vector3.up * 0.2f;
            castShadows = true;
        }
        else if (openingCount == 1)
        {
            position = centerPoint + (Vector3)firstOpening * 0.62f;
            castShadows = true;
        }
        else
        {
            position = centerPoint;
            castShadows = true;
        }

        var color = new Color(emission.R / (float)peak, emission.G / (float)peak, emission.B / (float)peak);
        source = new Source(tile, position, color, peak / 15f * (block.type.liquid ? 0.75f : 1f),
            block.type.liquid, castShadows);
        return true;
    }

    private void Apply(System.Action<string> report)
    {
        float step = Mathf.Min(Time.unscaledDeltaTime, 0.05f) * 5f;
        for (int i = 0; i < Capacity; i++)
        {
            if (!assignedTiles[i].HasValue)
                continue;
            int index = FindNearby(assignedTiles[i].Value);
            if (index >= 0)
                continue;

            weights[i] = Mathf.MoveTowards(weights[i], 0f, step);
            if (weights[i] == 0f)
            {
                assignedTiles[i] = null;
                lights[i].enabled = false;
                lights[i].shadows = LightShadows.None;
                positions[i] = Vector4.zero;
            }
        }

        int shadowsLeft = ShadowSlots;
        foreach (Source source in nearby)
        {
            int slot = System.Array.IndexOf(assignedTiles, (Vector3Int?)source.Tile);
            if (slot < 0)
            {
                slot = System.Array.IndexOf(assignedTiles, (Vector3Int?)null);
                if (slot < 0)
                    continue;
                assignedTiles[slot] = source.Tile;
                if (lights[slot] == null)
                {
                    var light = new GameObject("Block Story - emissor local").AddComponent<Light>();
                    light.type = LightType.Point;
                    light.renderMode = LightRenderMode.ForcePixel;
                    light.shadowNearPlane = 0.12f;
                    light.shadowBias = 0.05f;
                    light.shadowNormalBias = 0.4f;
                    light.shadowCustomResolution = 256;
                    light.range = LightRange;
                    lights[slot] = light;
                }
                lights[slot].enabled = false;
                lights[slot].intensity = 0f;
                lights[slot].transform.position = source.Position;
                lights[slot].color = source.Color;
            }

            bool shadowed = source.CastShadows && shadowsLeft > 0;
            if (shadowed)
                shadowsLeft--;
            Light emitter = lights[slot];
            emitter.shadows = shadowed ? LightShadows.Soft : LightShadows.None;
            if (emitter.transform.position != source.Position)
                emitter.transform.position = Vector3.MoveTowards(emitter.transform.position, source.Position, step);
            emitter.color = Color.Lerp(emitter.color, source.Color, step);
            weights[slot] = Mathf.MoveTowards(weights[slot], 1f, step);
            float desired = source.Strength * 1.25f * Mathf.SmoothStep(0f, 1f, weights[slot]);
            emitter.intensity = Mathf.MoveTowards(emitter.intensity, desired, 2f * step);
            emitter.enabled = emitter.intensity > 0.001f;
            Vector3 position = emitter.transform.position;
            positions[slot] = new Vector4(position.x, position.y, position.z, LightRange);
        }

        Vector4 weightsA = Vector4.zero;
        Vector4 weightsB = Vector4.zero;
        for (int i = 0; i < Capacity; i++)
        {
            if (assignedTiles[i].HasValue && FindNearby(assignedTiles[i].Value) < 0)
                lights[i].intensity = Mathf.MoveTowards(lights[i].intensity, 0f, 2f * step);
            float weight = Mathf.SmoothStep(0f, 1f, weights[i]);
            if (i < 4)
                weightsA[i] = weight;
            else
                weightsB[i - 4] = weight;
        }
        for (int i = 0; i < Capacity; i++)
            positions[i] = Vector4.zero;
        Shader.SetGlobalVectorArray(Emitters, positions);
        Shader.SetGlobalVector(WeightsA, Vector4.zero);
        Shader.SetGlobalVector(WeightsB, Vector4.zero);
        if (previousCount != nearby.Count)
        {
            previousCount = nearby.Count;
            report($"Luzes do cenario acesas, sem corte na luz gravada: {nearby.Count}/{Capacity}.");
        }
    }

    private int FindNearby(Vector3Int tile)
    {
        for (int i = 0; i < nearby.Count; i++)
            if (nearby[i].Tile == tile)
                return i;
        return -1;
    }

    private static bool IsLiquidAnchor(IWorld world, Vector3Int tile)
    {
        // Thin pools use surface anchors. Continuous liquid uses a sparse world grid.
        if ((tile.x & 3) == 0 && (tile.z & 3) == 0 &&
            ((tile.y & 3) == 0 || !world[tile.x, tile.y + 1, tile.z].type.liquid))
            return true;

        // Preserve light for isolated pools that do not intersect the grid.
        bool edgeX = !world[tile.x - 1, tile.y, tile.z].type.liquid &&
            !world[tile.x + 1, tile.y, tile.z].type.liquid;
        bool edgeZ = !world[tile.x, tile.y, tile.z - 1].type.liquid &&
            !world[tile.x, tile.y, tile.z + 1].type.liquid;
        return edgeX || edgeZ ||
            (!world[tile.x - 1, tile.y, tile.z].type.liquid &&
             !world[tile.x, tile.y, tile.z - 1].type.liquid &&
             !world[tile.x, tile.y + 1, tile.z].type.liquid);
    }

    internal static Color SampleLiquidEmission(IWorld world, Vector3 position)
    {
        // Blocks emit from their centers. Interpolation keeps the probe continuous
        // at cell boundaries and lets it fade as the body crosses the waterline.
        Vector3 sample = position - Vector3.one * 0.5f;
        Vector3Int first = Vector3Int.FloorToInt(sample);
        Vector3 fraction = sample - (Vector3)first;
        Color result = new Color(0f, 0f, 0f, 0f);
        for (int z = 0; z < 2; z++)
        for (int y = 0; y < 2; y++)
        for (int x = 0; x < 2; x++)
        {
            Block block = world[first.x + x, first.y + y, first.z + z];
            if (!block.type.liquid)
                continue;
            float weight = (x == 0 ? 1f - fraction.x : fraction.x)
                * (y == 0 ? 1f - fraction.y : fraction.y)
                * (z == 0 ? 1f - fraction.z : fraction.z);
            BlockLight light = block.type.getLight(block);
            result += new Color(light.R, light.G, light.B, 0f) * (weight / 15f);
        }
        return result;
    }

    private void UpdateLiquidFill(IWorld world, Vector3 bodyPosition)
    {
        Color emission = SampleLiquidEmission(world, bodyPosition);
        float peak = emission.maxColorComponent;
        if (liquidFill == null)
        {
            if (peak <= 0.001f)
                return;
            liquidFill = new GameObject("Block Story - preenchimento submerso").AddComponent<Light>();
            liquidFill.type = LightType.Point;
            liquidFill.renderMode = LightRenderMode.ForcePixel;
            liquidFill.shadows = LightShadows.None;
            liquidFill.range = 72f;
            liquidFill.intensity = 0f;
            liquidFill.color = emission / peak;
        }

        float blend = 1f - Mathf.Exp(-13f * Time.unscaledDeltaTime);
        liquidFill.transform.position = bodyPosition;
        liquidFill.range = 72f;
        if (peak > 0.001f)
            liquidFill.color = Color.Lerp(liquidFill.color, emission / peak, blend);
        liquidFill.intensity = Mathf.Lerp(liquidFill.intensity, peak * 0.40f, blend);
        liquidFill.enabled = liquidFill.intensity > 0.001f;
    }

    public void Clear()
    {
        if (lastWorld == null && liquidFill == null)
        {
            Shader.SetGlobalVectorArray(Emitters, positions);
            Shader.SetGlobalVector(WeightsA, Vector4.zero);
            Shader.SetGlobalVector(WeightsB, Vector4.zero);
            return;
        }
        lastWorld = null;
        if (liquidFill != null)
        {
            liquidFill.enabled = false;
            Object.Destroy(liquidFill.gameObject);
            liquidFill = null;
        }
        nextScan = 0f;
        cursor = SearchOffsets.Length;
        previousCount = -1;
        distant.Clear();
        nearby.Clear();
        closest.Clear();
        pool.Clear();
        for (int i = 0; i < Capacity; i++)
        {
            if (lights[i] != null)
            {
                lights[i].enabled = false;
                Object.Destroy(lights[i].gameObject);
                lights[i] = null;
            }
            positions[i] = Vector4.zero;
            assignedTiles[i] = null;
            weights[i] = 0f;
        }
        Shader.SetGlobalVectorArray(Emitters, positions);
        Shader.SetGlobalVector(WeightsA, Vector4.zero);
        Shader.SetGlobalVector(WeightsB, Vector4.zero);
    }

    private static Vector3Int[] CreateSearchOffsets()
    {
        var offsets = new List<Vector3Int>();
        for (int z = -Radius; z <= Radius; z++)
        for (int y = -Radius; y <= Radius; y++)
        for (int x = -Radius; x <= Radius; x++)
        {
            var offset = new Vector3Int(x, y, z);
            if (offset.sqrMagnitude <= Radius * Radius)
                offsets.Add(offset);
        }
        offsets.Sort((left, right) => left.sqrMagnitude.CompareTo(right.sqrMagnitude));
        return offsets.ToArray();
    }

    private readonly struct Source
    {
        public readonly Vector3Int Tile;
        public readonly Vector3 Position;
        public readonly Color Color;
        public readonly float Strength;
        public readonly bool Liquid;
        public readonly bool CastShadows;
        public Source(Vector3Int tile, Vector3 position, Color color, float strength, bool liquid, bool castShadows)
        {
            Tile = tile;
            Position = position;
            Color = color;
            Strength = strength;
            Liquid = liquid;
            CastShadows = castShadows;
        }
    }
}
