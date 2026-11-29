using System.Collections.Generic;
using Blocksters.Terrain.chunk;
using UnityEngine;

internal sealed class WorldEmitters
{
    private const int Radius = 22;
    private const int BlocksPerFrame = 6400;
    private static readonly Vector3Int[] SearchOffsets = CreateSearchOffsets();
    private const int Capacity = 4;
    private const float LightRange = 13f;
    private static readonly int Emitters = Shader.PropertyToID("_BSWorldEmitters");
    private static readonly Vector3Int[] Faces =
        { Vector3Int.up, Vector3Int.right, Vector3Int.left, Vector3Int.forward, Vector3Int.back, Vector3Int.down };
    private readonly Light[] lights = new Light[Capacity];
    private readonly Vector4[] positions = new Vector4[Capacity];
    private readonly List<Source> closest = new List<Source>(Capacity + 1);
    private Vector3Int center;
    private int cursor = SearchOffsets.Length;
    private float nextScan;
    private IWorld lastWorld;
    private int previousCount = -1;

    public void Update(Camera camera, System.Action<string> report)
    {
        var database = MasterDatabase.instance;
        IWorld world = database != null && database.terrain != null ? database.terrain.world : null;
        if (camera == null || world == null)
        {
            Clear();
            return;
        }

        if (world != lastWorld)
        {
            Clear();
            lastWorld = world;
        }

        var cameraBlock = Vector3Int.FloorToInt(camera.transform.position);
        if (cursor < SearchOffsets.Length && (cameraBlock - center).sqrMagnitude >= 25)
            cursor = SearchOffsets.Length;
        if (cursor >= SearchOffsets.Length)
        {
            if (Time.unscaledTime < nextScan)
                return;
            center = cameraBlock;
            closest.Clear();
            cursor = 0;
        }

        int limit = Mathf.Min(cursor + BlocksPerFrame, SearchOffsets.Length);
        while (cursor < limit && closest.Count < Capacity)
        {
            Vector3Int offset = SearchOffsets[cursor++];
            Vector3Int tile = center + offset;
            Block block = world[tile.x, tile.y, tile.z];
            BlockLight emission = block.type.getLight(block);
            int peak = Mathf.Max(emission.R, Mathf.Max(emission.G, emission.B));
            if (peak < 4)
                continue;

            Vector3 position = (Vector3)tile + new Vector3(0.5f, 0.56f, 0.5f);
            if (block.type.solid)
            {
                bool exposed = false;
                float nearest = float.PositiveInfinity;
                Vector3 origin = position;
                foreach (Vector3Int face in Faces)
                {
                    Vector3Int neighbor = tile + face;
                    if (world[neighbor.x, neighbor.y, neighbor.z].type.solid)
                        continue;
                    Vector3 candidate = origin + (Vector3)face * 0.58f;
                    float score = (camera.transform.position - candidate).sqrMagnitude;
                    if (score >= nearest)
                        continue;
                    nearest = score;
                    exposed = true;
                    position = candidate;
                }
                if (!exposed)
                    continue;
            }

            var color = new Color(emission.R / (float)peak, emission.G / (float)peak, emission.B / (float)peak);
            closest.Add(new Source(position, color, peak / 15f));
        }

        if (cursor < SearchOffsets.Length && closest.Count < Capacity)
            return;
        cursor = SearchOffsets.Length;
        nextScan = Time.unscaledTime + 0.16f;
        for (int i = 0; i < Capacity; i++)
        {
            if (i >= closest.Count)
            {
                if (lights[i] != null)
                    lights[i].enabled = false;
                positions[i] = Vector4.zero;
                continue;
            }
            Source source = closest[i];
            if (lights[i] == null)
            {
                var light = new GameObject("Block Story - emissor local").AddComponent<Light>();
                light.type = LightType.Point;
                light.renderMode = LightRenderMode.ForcePixel;
                light.shadows = LightShadows.Soft;
                light.shadowNearPlane = 0.10f;
                light.shadowCustomResolution = 512;
                light.range = LightRange;
                lights[i] = light;
            }
            lights[i].transform.position = source.Position;
            lights[i].color = source.Color;
            lights[i].intensity = 0f;
            lights[i].enabled = false;
            positions[i] = Vector4.zero;
        }
        Shader.SetGlobalVectorArray(Emitters, positions);
        if (previousCount != closest.Count)
        {
            previousCount = closest.Count;
            report($"Busca de emissores ativa, sem luz na tela: {closest.Count}/{Capacity}.");
        }
    }

    public void Clear()
    {
        if (lastWorld == null)
            return;
        lastWorld = null;
        cursor = SearchOffsets.Length;
        nextScan = 0f;
        previousCount = -1;
        closest.Clear();
        for (int i = 0; i < Capacity; i++)
        {
            if (lights[i] != null)
            {
                lights[i].enabled = false;
                Object.Destroy(lights[i].gameObject);
                lights[i] = null;
            }
            positions[i] = Vector4.zero;
        }
        Shader.SetGlobalVectorArray(Emitters, positions);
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
        public readonly Vector3 Position;
        public readonly Color Color;
        public readonly float Strength;
        public Source(Vector3 position, Color color, float strength)
        {
            Position = position;
            Color = color;
            Strength = strength;
        }
    }
}

