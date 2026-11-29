using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

internal sealed class TerrainLighting
{
    private const float LampReach = 14f;
    private const float SunRadius = 20f;
    private const float ShadowReach = 28f;
    private const int RaysPerChunk = 144;
    private const int MaxChunks = 20;
    private readonly Dictionary<Mesh, ChunkColors> active = new Dictionary<Mesh, ChunkColors>();
    private readonly List<Mesh> expired = new List<Mesh>();
    private readonly List<ChunkCandidate> nearby = new List<ChunkCandidate>();
    private ChunkLoader[] chunks = Array.Empty<ChunkLoader>();
    private float nextScan;
    private float nextUpdate;
    private bool lampReported;
    private bool sunReported;

    public void Update(Camera camera, Light lamp, Light sun, Action<string> report)
    {
        bool lampOn = lamp != null && lamp.enabled;
        Vector3 toSun = sun != null ? -sun.transform.forward : Vector3.zero;
        bool sunOn = sun != null && sun.isActiveAndEnabled && toSun.y > 0.04f;
        if (camera == null || (!lampOn && !sunOn))
        {
            Clear();
            return;
        }

        float now = Time.unscaledTime;
        if (now < nextUpdate)
            return;
        nextUpdate = now + 0.08f;
        if (now >= nextScan)
        {
            chunks = Object.FindObjectsByType<ChunkLoader>();
            nextScan = now + 0.35f;
        }

        Vector3 eye = camera.transform.position;
        Vector3 lampOrigin = lampOn ? lamp.transform.position : eye;
        Vector3 forward = lampOn ? lamp.transform.forward : Vector3.zero;
        int layer = LayerMask.NameToLayer("Model");
        int mask = layer >= 0 ? 1 << layer : Physics.DefaultRaycastLayers;
        float radius = sunOn ? SunRadius : LampReach;
        nearby.Clear();

        foreach (var chunk in chunks)
        {
            if (chunk == null || !chunk.isActiveAndEnabled)
                continue;
            var filter = chunk.GetComponent<MeshFilter>();
            var mesh = filter != null ? filter.sharedMesh : null;
            var renderer = chunk.GetComponent<MeshRenderer>();
            if (mesh == null || !mesh.isReadable || renderer == null || !renderer.enabled)
                continue;
            float distance = renderer.bounds.SqrDistance(eye);
            if (distance < radius * radius)
                nearby.Add(new ChunkCandidate(filter, mesh, distance));
        }

        nearby.Sort((left, right) => left.Distance.CompareTo(right.Distance));
        foreach (var colors in active.Values)
            colors.Seen = false;

        int lampVertices = 0;
        int lampChunks = 0;
        int shadedVertices = 0;
        int shadedChunks = 0;
        int count = Mathf.Min(nearby.Count, MaxChunks);
        for (int index = 0; index < count; index++)
        {
            var entry = nearby[index];
            var mesh = entry.Mesh;
            if (!active.TryGetValue(mesh, out var colors))
            {
                colors = new ChunkColors(mesh);
                active.Add(mesh, colors);
            }

            colors.Seen = true;
            if (colors.Base.Length != colors.Vertices.Length)
                continue;

            Matrix4x4 world = entry.Filter.transform.localToWorldMatrix;
            int lampRays = 0;
            int sunRays = 0;
            int litHere = 0;
            int shadedHere = 0;
            bool changed = false;
            colors.LampVisibility.Clear();
            colors.SunOcclusion.Clear();
            for (int i = 0; i < colors.Vertices.Length; i++)
            {
                Color32 baseline = colors.Base[i];
                Color32 result = baseline;
                Vector3 point = world.MultiplyPoint3x4(colors.Vertices[i]);
                Vector3 normal = DecodeNormal(baseline);
                Vector3 surface = point + normal * 0.055f;
                if (sunOn && (baseline.a & 63) > 0 && Vector3.Dot(normal, toSun) > 0.08f)
                {
                    float distance = (point - eye).magnitude;
                    float falloff = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(12f, SunRadius, distance));
                    if (falloff > 0f && TryOcclusion(colors.SunOcclusion, surface, toSun, ShadowReach, mask, ref sunRays, out bool sunBlocked) && sunBlocked)
                    {
                        result.a = (byte)((baseline.a & 0xC0) | Mathf.RoundToInt((baseline.a & 63) * (1f - 0.68f * falloff)));
                        if (result.a != baseline.a)
                            shadedHere++;
                    }
                }

                if (lampOn)
                {
                    Vector3 delta = point - lampOrigin;
                    float distance = delta.magnitude;
                    if (distance > 0.35f && distance < LampReach)
                    {
                        Vector3 direction = delta / distance;
                        float beam = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.64f, 0.92f, Vector3.Dot(direction, forward)));
                        float facing = Mathf.Clamp01(Vector3.Dot(normal, -direction));
                        if (beam > 0f && facing > 0f && TryOcclusion(colors.LampVisibility, surface, -direction, distance - 0.32f, mask, ref lampRays, out bool lampBlocked) && !lampBlocked)
                        {
                            float amount = beam * Mathf.Sqrt(facing) * (1f - distance / LampReach);
                            result.r = Boost(baseline.r, amount * 0.78f);
                            result.g = Boost(baseline.g, amount * 0.69f);
                            result.b = Boost(baseline.b, amount * 0.55f);
                            litHere++;
                        }
                    }
                }

                Color32 previous = colors.Output[i];
                changed |= result.r != previous.r || result.g != previous.g ||
                    result.b != previous.b || result.a != previous.a;
                colors.Output[i] = result;
            }

            if (changed)
                mesh.colors32 = colors.Output;
            lampVertices += litHere;
            shadedVertices += shadedHere;
            if (litHere > 0) lampChunks++;
            if (shadedHere > 0) shadedChunks++;
        }

        expired.Clear();
        foreach (var pair in active)
        {
            if (!pair.Value.Seen)
            {
                Restore(pair.Key, pair.Value);
                expired.Add(pair.Key);
            }
        }
        foreach (var mesh in expired)
            active.Remove(mesh);

        if (!lampReported && lampVertices > 0)
        {
            lampReported = true;
            report($"Lanterna no terreno: {lampVertices} vertices em {lampChunks}/{count} chunks.");
        }
        if (!sunReported && shadedVertices > 0)
        {
            sunReported = true;
            report($"Sombras solares no terreno: {shadedVertices} vertices em {shadedChunks}/{count} chunks.");
        }
        if (!lampOn) lampReported = false;
        if (!sunOn) sunReported = false;
    }

    private static bool TryOcclusion(Dictionary<Vector3, bool> cache, Vector3 origin, Vector3 direction,
        float distance, int mask, ref int rays, out bool hit)
    {
        if (cache.TryGetValue(origin, out hit))
            return true;
        if (rays >= RaysPerChunk)
            return false;
        rays++;
        hit = Physics.Raycast(origin, direction, distance, mask, QueryTriggerInteraction.Ignore);
        cache.Add(origin, hit);
        return true;
    }

    private static Vector3 DecodeNormal(Color32 color) =>
        new Vector3((color.r >> 6) - 1, (color.g >> 6) - 1, (color.b >> 6) - 1);

    private static byte Boost(byte channel, float amount)
    {
        int normal = channel & 0xC0;
        int light = channel & 0x3F;
        return (byte)(normal | Mathf.RoundToInt(light + (63 - light) * amount));
    }

    public void Clear()
    {
        foreach (var pair in active)
            Restore(pair.Key, pair.Value);
        active.Clear();
        chunks = Array.Empty<ChunkLoader>();
        nextScan = 0f;
        nextUpdate = 0f;
        lampReported = false;
        sunReported = false;
    }

    private static void Restore(Mesh mesh, ChunkColors colors)
    {
        if (mesh != null && mesh.isReadable && colors.Base.Length == mesh.vertexCount)
            mesh.colors32 = colors.Base;
    }

    private readonly struct ChunkCandidate
    {
        public readonly MeshFilter Filter;
        public readonly Mesh Mesh;
        public readonly float Distance;

        public ChunkCandidate(MeshFilter filter, Mesh mesh, float distance)
        {
            Filter = filter;
            Mesh = mesh;
            Distance = distance;
        }
    }

    private sealed class ChunkColors
    {
        public readonly Vector3[] Vertices;
        public readonly Color32[] Base;
        public readonly Color32[] Output;
        public readonly Dictionary<Vector3, bool> LampVisibility = new Dictionary<Vector3, bool>();
        public readonly Dictionary<Vector3, bool> SunOcclusion = new Dictionary<Vector3, bool>();
        public bool Seen;

        public ChunkColors(Mesh mesh)
        {
            Vertices = mesh.vertices;
            Base = mesh.colors32;
            Output = (Color32[])Base.Clone();
        }
    }
}

