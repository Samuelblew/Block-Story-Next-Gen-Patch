using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

public sealed class MeshAccel
{
    private const float Reach = 360f;

    private RayTracingAccelerationStructure accel;
    private RayTracingAccelerationStructure reflectAccel;
    private readonly List<Vector4> surfaceColors = new List<Vector4>();
    private ComputeBuffer colorBuffer;
    private readonly List<Renderer> renderers = new List<Renderer>();
    private readonly List<Renderer> solidCasters = new List<Renderer>();
    private readonly List<CutTri> triangles = new List<CutTri>();
    private readonly List<CutInst> instances = new List<CutInst>();
    private readonly List<Renderer> reflectSources = new List<Renderer>();
    private readonly List<CutTri> reflectTriangles = new List<CutTri>();
    private readonly List<CutInst> reflectInstances = new List<CutInst>();
    private ComputeBuffer reflectTriangleBuffer;
    private ComputeBuffer reflectInstanceBuffer;
    private int reflectSignature = int.MinValue;
    private bool loggedReflect;
    private readonly Dictionary<ulong, CachedMesh> cutCache = new Dictionary<ulong, CachedMesh>();
    private readonly List<uint> instMap = new List<uint>();
    private ComputeBuffer triangleBuffer;
    private ComputeBuffer instanceBuffer;
    private ComputeBuffer mapBuffer;
    private bool loggedSample;
    private int cutSignature = int.MinValue;
    private bool loggedUnread;
    private float nextScan;
    private bool reported;
    private int keptSignature = int.MinValue;
    private float nextFullBuild;
    private readonly List<Renderer> sunKept = new List<Renderer>();
    private readonly List<Renderer> reflectKept = new List<Renderer>();
    private readonly Dictionary<ulong, GeometryStamp> geometryStamps = new Dictionary<ulong, GeometryStamp>();

    public bool Update(Camera camera, Action<string> log)
    {
        if (camera == null || !SystemInfo.supportsRayTracing)
        {
            Disable();
            return false;
        }

        Ensure();
        if (Time.unscaledTime >= nextScan)
        {
            nextScan = Time.unscaledTime + 0.35f;
            Collect(camera);
        }

        try
        {
            int signature = StructureSignature();
            if (signature == keptSignature && Time.unscaledTime < nextFullBuild &&
                (sunKept.Count > 0 || reflectKept.Count > 0) && RefreshKept())
                return true;

            accel.ClearInstances();
            reflectAccel.ClearInstances();
            RestoreCasters();
            surfaceColors.Clear();
            reflectSources.Clear();
            sunKept.Clear();
            reflectKept.Clear();
            int added = 0;
            int reflected = 0;
            for (int i = 0; i < renderers.Count; i++)
            {
                Renderer renderer = renderers[i];
                if (!Alive(renderer))
                    continue;
                RayTracingMode mode = RebuildGeometry(renderer)
                    ? RayTracingMode.DynamicGeometry
                    : RayTracingMode.DynamicTransform;
                if (renderer.rayTracingMode != mode)
                    renderer.rayTracingMode = mode;
                int subMeshes = SubMeshCount(renderer);
                if (subMeshes <= 0)
                    continue;
                var sunFlags = new RayTracingSubMeshFlags[subMeshes];
                var reflectFlags = new RayTracingSubMeshFlags[subMeshes];
                Material[] materials = renderer.sharedMaterials;
                bool anySolid = false;
                bool anyCut = false;
                bool anyReflect = false;
                Color tint = Color.black;
                int tintCount = 0;
                for (int sub = 0; sub < subMeshes; sub++)
                {
                    Material material = sub < materials.Length ? materials[sub] : null;
                    if (Skip(material))
                    {
                        sunFlags[sub] = RayTracingSubMeshFlags.Disabled;
                        reflectFlags[sub] = RayTracingSubMeshFlags.Disabled;
                        continue;
                    }
                    if (GlassLike(material))
                    {
                        sunFlags[sub] = RayTracingSubMeshFlags.Disabled;
                        reflectFlags[sub] = RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly;
                        anyReflect = true;
                    }
                    else if (CutsOut(material))
                    {
                        sunFlags[sub] = RayTracingSubMeshFlags.Disabled;
                        reflectFlags[sub] = RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly;
                        anyCut = true;
                        anyReflect = true;
                    }
                    else
                    {
                        sunFlags[sub] = RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly;
                        reflectFlags[sub] = RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly;
                        anySolid = true;
                        anyReflect = true;
                    }
                    tint += Albedo(material, CutsOut(material) && !GlassLike(material));
                    tintCount++;
                }
                if (anyCut || anySolid)
                    renderer.shadowCastingMode = ShadowCastingMode.On;
                if (!anySolid && !anyReflect)
                    continue;
                Color average = tintCount > 0 ? tint / tintCount : new Color(0.5f, 0.48f, 0.4f);
                uint id = (uint)surfaceColors.Count;
                surfaceColors.Add(new Vector4(average.r, average.g, average.b, anyCut ? 1f : 0f));
                reflectSources.Add(renderer);
                if (anySolid)
                {
                    accel.AddInstance(renderer, sunFlags, false, false, 0x1u, id);
                    sunKept.Add(renderer);
                    added++;
                }
                if (anyReflect)
                {
                    reflectAccel.AddInstance(renderer, reflectFlags, false, false, 0x1u, id);
                    reflectKept.Add(renderer);
                    reflected++;
                }
            }
            if (added == 0 && reflected == 0)
            {
                Disable();
                return false;
            }
            accel.Build();
            reflectAccel.Build();
            PublishColors();
            PublishReflect(log);
            keptSignature = signature;
            nextFullBuild = Time.unscaledTime + 0.5f;
            Shader.SetGlobalRayTracingAccelerationStructure("_BSAccel", accel);
            Shader.SetGlobalRayTracingAccelerationStructure("_BSReflectAccel", reflectAccel);
            Shader.SetGlobalFloat("_BSMeshRt", 1f);
            if (!reported)
            {
                reported = true;
                log("Folhas e grama usam o mapa de sombra. Blocos usam o raio. Instâncias: " + added + ".");
            }
            return true;
        }
        catch (Exception error)
        {
            RestoreCasters();
            Disable();
            if (!reported)
            {
                reported = true;
                log("Ray tracing da malha indisponível: " + error.Message);
            }
            return false;
        }
    }

    public void Clear()
    {
        RestoreCasters();
        Disable();
        renderers.Clear();
        cutCache.Clear();
        geometryStamps.Clear();
        cutSignature = int.MinValue;
        keptSignature = int.MinValue;
        sunKept.Clear();
        reflectKept.Clear();
        reported = false;
        loggedUnread = false;
        loggedSample = false;
        ReleaseCutouts();
    }

    private bool RefreshKept()
    {
        try
        {
            for (int i = 0; i < sunKept.Count; i++)
            {
                if (Alive(sunKept[i]))
                    accel.UpdateInstanceTransform(sunKept[i]);
            }
            for (int i = 0; i < reflectKept.Count; i++)
            {
                if (Alive(reflectKept[i]))
                    reflectAccel.UpdateInstanceTransform(reflectKept[i]);
            }
            var build = new RayTracingAccelerationStructure.BuildSettings(
                RayTracingAccelerationStructureBuildFlags.PreferFastTrace, Vector3.zero);
            accel.Build(build);
            reflectAccel.Build(build);
            Shader.SetGlobalRayTracingAccelerationStructure("_BSAccel", accel);
            Shader.SetGlobalRayTracingAccelerationStructure("_BSReflectAccel", reflectAccel);
            Shader.SetGlobalFloat("_BSMeshRt", 1f);
            return true;
        }
        catch (Exception)
        {
            keptSignature = int.MinValue;
            return false;
        }
    }

    private int StructureSignature()
    {
        unchecked
        {
            int hash = 17;
            for (int i = 0; i < renderers.Count; i++)
            {
                Renderer renderer = renderers[i];
                hash = hash * 31 + (renderer != null ? renderer.GetEntityId().GetHashCode() : 0);
                hash = hash * 31 + (Alive(renderer) ? 1 : 0);
                Mesh mesh = renderer != null ? SourceMesh(renderer) : null;
                hash = hash * 31 + (mesh != null ? mesh.GetEntityId().GetHashCode() : 0);
                hash = hash * 31 + (mesh != null ? mesh.vertexCount : 0);
            }
            return hash;
        }
    }

    private void Ensure()
    {
        if (accel != null)
            return;
        var settings = new RayTracingAccelerationStructure.Settings(
            RayTracingAccelerationStructure.ManagementMode.Manual,
            RayTracingAccelerationStructure.RayTracingModeMask.Everything,
            -1);
        accel = new RayTracingAccelerationStructure(settings);
        reflectAccel = new RayTracingAccelerationStructure(settings);
    }

    private void PublishReflect(Action<string> log)
    {
        int signature = 17;
        for (int i = 0; i < reflectSources.Count; i++)
        {
            Renderer renderer = reflectSources[i];
            Mesh mesh = renderer != null ? SourceMesh(renderer) : null;
            signature = signature * 31 + (renderer != null ? renderer.GetEntityId().GetHashCode() : 0);
            signature = signature * 31 + (mesh != null ? mesh.vertexCount : 0);
        }
        if (signature == reflectSignature && reflectInstanceBuffer != null)
            return;
        reflectSignature = signature;
        reflectTriangles.Clear();
        reflectInstances.Clear();
        var textures = new List<Texture>();
        for (int i = 0; i < reflectSources.Count; i++)
            reflectInstances.Add(DescribeReflect(reflectSources[i], textures, log));
        Upload(ref reflectTriangleBuffer, reflectTriangles, Marshal.SizeOf<CutTri>());
        Upload(ref reflectInstanceBuffer, reflectInstances, Marshal.SizeOf<CutInst>());
        if (reflectTriangleBuffer != null)
            Shader.SetGlobalBuffer("_BSReflectTri", reflectTriangleBuffer);
        if (reflectInstanceBuffer != null)
            Shader.SetGlobalBuffer("_BSReflectInst", reflectInstanceBuffer);
        Shader.SetGlobalFloat("_BSReflectCount", reflectInstances.Count);
        for (int i = 0; i < 4; i++)
            Shader.SetGlobalTexture("_BSReflectTex" + i, i < textures.Count ? textures[i] : Texture2D.whiteTexture);
        if (!loggedReflect)
        {
            loggedReflect = true;
            log("Reflexo colorido pela textura de cada face. Triangulos: " + reflectTriangles.Count + ".");
        }
    }

    private CutInst DescribeReflect(Renderer renderer, List<Texture> textures, Action<string> log)
    {
        var inst = new CutInst { st = new Vector4(1f, 1f, 0f, 0f) };
        Mesh mesh = SourceMesh(renderer);
        Material[] materials = renderer != null ? renderer.sharedMaterials : null;
        if (mesh == null || materials == null)
            return inst;
        ulong key = EntityId.ToULong(mesh.GetEntityId());
        if (!cutCache.TryGetValue(key, out CachedMesh cached) || cached.vertices != mesh.vertexCount)
        {
            cached = Extract(mesh, log);
            cutCache[key] = cached;
        }
        Material first = null;
        int slot = 0;
        for (int sub = 0; sub < materials.Length && slot < 8; sub++)
        {
            Material material = materials[sub];
            if (Skip(material))
                continue;
            if (first == null && material != null)
                first = material;
            CutTri[] geo = cached.geos != null && sub < cached.geos.Length ? cached.geos[sub] : null;
            uint start = (uint)reflectTriangles.Count;
            uint count = 0;
            if (geo != null && geo.Length > 0)
            {
                bool cross = material != null && Cross(material);
                float cutoff = cross && material.HasProperty("_Cutoff") ? material.GetFloat("_Cutoff") : 0f;
                float tex = material != null ? ReflectTexture(textures, material.mainTexture) : 255f;
                for (int tri = 0; tri < geo.Length; tri++)
                {
                    CutTri face = geo[tri];
                    face.uv2pad.z = tex * 4f + (cross ? 1f : 0f);
                    face.uv2pad.w = cutoff;
                    reflectTriangles.Add(face);
                }
                count = (uint)geo.Length;
            }
            WriteGeo(ref inst, slot, start, count);
            slot++;
        }
        if (first != null)
        {
            Vector2 scale = first.mainTextureScale;
            Vector2 offset = first.mainTextureOffset;
            inst.st = new Vector4(scale.x, scale.y, offset.x, offset.y);
        }
        return inst;
    }

    private static float ReflectTexture(List<Texture> textures, Texture texture)
    {
        if (texture == null)
            return 255f;
        for (int i = 0; i < textures.Count; i++)
            if (textures[i] == texture)
                return i;
        if (textures.Count >= 4)
            return 255f;
        textures.Add(texture);
        return textures.Count - 1;
    }

    private void PublishColors()
    {
        if (surfaceColors.Count == 0)
            return;
        if (colorBuffer == null || colorBuffer.count < surfaceColors.Count)
        {
            if (colorBuffer != null)
                colorBuffer.Release();
            colorBuffer = new ComputeBuffer(surfaceColors.Count, 16);
        }
        colorBuffer.SetData(surfaceColors);
        Shader.SetGlobalBuffer("_BSSurfColor", colorBuffer);
        Shader.SetGlobalFloat("_BSSurfCount", surfaceColors.Count);
    }

    private static Color Albedo(Material material, bool foliage)
    {
        if (material != null && material.HasProperty("_Color"))
        {
            Color tint = material.color;
            if (tint.maxColorComponent > 0.08f && tint.a > 0.05f)
                return tint;
        }
        if (material != null && material.HasProperty("_MainTex") && material.GetTexture("_MainTex") is Texture2D image
            && image.isReadable && image.width > 0 && image.height > 0)
        {
            try
            {
                return image.GetPixel(image.width / 2, image.height / 2);
            }
            catch (UnityException)
            {
            }
        }
        if (foliage)
            return new Color(0.24f, 0.40f, 0.14f);
        if (GlassLike(material))
            return new Color(0.62f, 0.78f, 0.86f);
        return new Color(0.58f, 0.50f, 0.38f);
    }

    private void Collect(Camera camera)
    {
        renderers.Clear();
        Vector3 place = camera.transform.position;
        float reachSqr = Reach * Reach;
        Transform playerRoot = PlayerRoot();
        foreach (Renderer renderer in UnityEngine.Object.FindObjectsByType<Renderer>())
        {
            if (!Alive(renderer) || renderer is ParticleSystemRenderer || renderer is TrailRenderer || renderer is LineRenderer)
                continue;
            if (HiddenFromWorld(renderer) || BelongsTo(renderer, playerRoot))
                continue;
            if (renderer.bounds.SqrDistance(place) > reachSqr)
                continue;
            if (SubMeshCount(renderer) <= 0)
                continue;
            renderers.Add(renderer);
        }
    }

    private static bool Alive(Renderer renderer)
    {
        return renderer != null && renderer.enabled && renderer.gameObject.activeInHierarchy;
    }

    private static bool HiddenFromWorld(Renderer renderer)
    {
        int layer = renderer.gameObject.layer;
        return layer == 30 || layer == 31;
    }

    private static Transform PlayerRoot()
    {
        DayTimeManager world = DayTimeManager.instance;
        Transform player = world != null ? world.player : null;
        if (player == null)
            return null;
        CharacterController body = player.GetComponentInParent<CharacterController>();
        return body != null ? body.transform : player;
    }

    private static bool BelongsTo(Renderer renderer, Transform playerRoot)
    {
        return playerRoot != null && renderer.transform.IsChildOf(playerRoot);
    }

    private bool RebuildGeometry(Renderer renderer)
    {
        if (renderer is SkinnedMeshRenderer)
            return true;
        Mesh mesh = SourceMesh(renderer);
        ulong key = EntityId.ToULong(renderer.GetEntityId());
        var stamp = new GeometryStamp
        {
            Mesh = mesh != null ? EntityId.ToULong(mesh.GetEntityId()) : 0ul,
            Vertices = mesh != null ? mesh.vertexCount : 0,
            Size = mesh != null ? mesh.bounds.size : Vector3.zero
        };
        if (!geometryStamps.TryGetValue(key, out GeometryStamp previous)
            || previous.Mesh != stamp.Mesh
            || previous.Vertices != stamp.Vertices
            || (previous.Size - stamp.Size).sqrMagnitude > 0.01f)
        {
            geometryStamps[key] = stamp;
            return true;
        }
        return false;
    }

    private struct GeometryStamp
    {
        public ulong Mesh;
        public int Vertices;
        public Vector3 Size;
    }

    private static Mesh SourceMesh(Renderer renderer)
    {
        if (renderer is SkinnedMeshRenderer skin)
            return skin.sharedMesh;
        MeshFilter filter = renderer.GetComponent<MeshFilter>();
        return filter != null ? filter.sharedMesh : null;
    }

    private static int SubMeshCount(Renderer renderer)
    {
        if (renderer is SkinnedMeshRenderer skin)
            return skin.sharedMesh != null ? skin.sharedMesh.subMeshCount : 0;
        MeshFilter filter = renderer.GetComponent<MeshFilter>();
        return filter != null && filter.sharedMesh != null ? filter.sharedMesh.subMeshCount : 0;
    }

    public void Suspend()
    {
        RestoreCasters();
        Disable();
    }

    private void RestoreCasters()
    {
        for (int i = 0; i < solidCasters.Count; i++)
        {
            Renderer renderer = solidCasters[i];
            if (renderer != null)
                renderer.shadowCastingMode = ShadowCastingMode.On;
        }
        solidCasters.Clear();
    }

    private static bool Skip(Material material)
    {
        return material != null && material.renderQueue >= 3000;
    }

    private static bool GlassLike(Material material)
    {
        if (material == null || material.shader == null)
            return false;
        string name = material.shader.name;
        return name.IndexOf("Glass", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Ice", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool CutsOut(Material material)
    {
        if (material == null || material.shader == null || material.renderQueue >= 3000)
            return false;
        if (material.renderQueue >= 2450)
            return true;
        string name = material.shader.name;
        return name.IndexOf("Leaves", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Grass", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Cross", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CutTri
    {
        public Vector4 uv01;
        public Vector4 uv2pad;
        public Vector4 p0;
        public Vector4 p1;
        public Vector4 p2;
        public Vector4 color;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CutInst
    {
        public uint s0, s1, s2, s3;
        public uint c0, c1, c2, c3;
        public uint s4, s5, s6, s7;
        public uint c4, c5, c6, c7;
        public Vector4 st;
        public float cutoff;
        public uint tex;
        public uint flags;
        public uint pad;
    }

    private sealed class CachedMesh
    {
        public int vertices;
        public CutTri[][] geos;
    }

    private void PublishCutouts(List<Renderer> cutouts, Action<string> log)
    {
        triangles.Clear();
        instances.Clear();
        instances.Add(default);
        var textures = new List<Texture> { Texture2D.whiteTexture };
        int signature = 17;
        for (int i = 0; i < cutouts.Count; i++)
        {
            Renderer renderer = cutouts[i];
            signature = signature * 31 + (renderer != null ? renderer.GetEntityId().GetHashCode() : 0);
            instances.Add(Describe(renderer, textures, log));
        }
        signature = signature * 31 + triangles.Count;
        if (signature != cutSignature)
        {
            cutSignature = signature;
            Upload(ref triangleBuffer, triangles, Marshal.SizeOf<CutTri>());
            Upload(ref instanceBuffer, instances, Marshal.SizeOf<CutInst>());
        }
        if (triangleBuffer != null)
            Shader.SetGlobalBuffer("_BSCutTri", triangleBuffer);
        if (instanceBuffer != null)
            Shader.SetGlobalBuffer("_BSCutInst", instanceBuffer);
        Shader.SetGlobalFloat("_BSCutCount", instances.Count);
        for (int i = 0; i < 4; i++)
            Shader.SetGlobalTexture("_BSCutTex" + i, i < textures.Count ? textures[i] : Texture2D.whiteTexture);
    }

    private CutInst Describe(Renderer renderer, List<Texture> textures, Action<string> log)
    {
        var inst = new CutInst { cutoff = 0.5f, st = new Vector4(1, 1, 0, 0) };
        Mesh mesh = SourceMesh(renderer);
        Material[] materials = renderer.sharedMaterials;
        if (mesh == null)
            return inst;
        ulong key = EntityId.ToULong(mesh.GetEntityId());
        if (!cutCache.TryGetValue(key, out CachedMesh cached) || cached.vertices != mesh.vertexCount)
        {
            cached = Extract(mesh, log);
            cutCache[key] = cached;
        }
        Material first = null;
        int geos = Mathf.Min(8, materials.Length);
        for (int sub = 0; sub < geos; sub++)
        {
            if (!CutsOut(materials[sub]))
                continue;
            if (first == null)
                first = materials[sub];
            CutTri[] geo = cached.geos != null && sub < cached.geos.Length ? cached.geos[sub] : null;
            uint start = (uint)triangles.Count;
            uint count = 0;
            if (geo != null && geo.Length > 0)
            {
                if (!loggedSample)
                {
                    loggedSample = true;
                    CutTri sample = geo[0];
                    log("Amostra do recorte: uv " + sample.uv01 + " tris " + geo.Length);
                }
                triangles.AddRange(geo);
                count = (uint)geo.Length;
            }
            WriteGeo(ref inst, sub, start, count);
        }
        if (first == null)
            return inst;
        Vector2 scale = first.mainTextureScale;
        Vector2 offset = first.mainTextureOffset;
        inst.st = new Vector4(scale.x, scale.y, offset.x, offset.y);
        inst.cutoff = first.HasProperty("_Cutoff") ? first.GetFloat("_Cutoff") : 0.5f;
        inst.flags = Cross(first) ? 1u : 0u;
        inst.tex = (uint)TextureSlot(textures, first.mainTexture);
        return inst;
    }

    private static void WriteGeo(ref CutInst inst, int geo, uint start, uint count)
    {
        switch (geo)
        {
            case 0: inst.s0 = start; inst.c0 = count; break;
            case 1: inst.s1 = start; inst.c1 = count; break;
            case 2: inst.s2 = start; inst.c2 = count; break;
            case 3: inst.s3 = start; inst.c3 = count; break;
            case 4: inst.s4 = start; inst.c4 = count; break;
            case 5: inst.s5 = start; inst.c5 = count; break;
            case 6: inst.s6 = start; inst.c6 = count; break;
            default: inst.s7 = start; inst.c7 = count; break;
        }
    }

    private CachedMesh Extract(Mesh mesh, Action<string> log)
    {
        if (!mesh.isReadable)
        {
            CachedMesh gpu = ExtractGpu(mesh);
            if (gpu != null)
            {
                if (!loggedUnread)
                {
                    loggedUnread = true;
                    log("Recorte da grama e das folhas lido da malha na GPU.");
                }
                return gpu;
            }
            if (!loggedUnread)
            {
                loggedUnread = true;
                log("A vegetação não expõe a malha. A sombra dela fica no triângulo inteiro. " + gpuFault);
            }
            return new CachedMesh { vertices = mesh.vertexCount };
        }
        var cached = new CachedMesh { vertices = mesh.vertexCount, geos = new CutTri[mesh.subMeshCount][] };
        Vector3[] vertices = mesh.vertices;
        Vector2[] uv = mesh.uv;
        Color32[] colors = mesh.colors32;
        for (int sub = 0; sub < mesh.subMeshCount; sub++)
        {
            int[] indices = mesh.GetTriangles(sub);
            int count = indices.Length / 3;
            var geo = new CutTri[count];
            for (int tri = 0; tri < count; tri++)
            {
                int i0 = indices[tri * 3];
                int i1 = indices[tri * 3 + 1];
                int i2 = indices[tri * 3 + 2];
                Vector2 u0 = uv != null && i0 < uv.Length ? uv[i0] : Vector2.zero;
                Vector2 u1 = uv != null && i1 < uv.Length ? uv[i1] : Vector2.zero;
                Vector2 u2 = uv != null && i2 < uv.Length ? uv[i2] : Vector2.zero;
                Vector3 p0 = i0 < vertices.Length ? vertices[i0] : Vector3.zero;
                Vector3 p1 = i1 < vertices.Length ? vertices[i1] : Vector3.zero;
                Vector3 p2 = i2 < vertices.Length ? vertices[i2] : Vector3.zero;
                Color tint = colors != null && i0 < colors.Length ? colors[i0] : Color.white;
                geo[tri] = new CutTri
                {
                    uv01 = new Vector4(u0.x, u0.y, u1.x, u1.y),
                    uv2pad = new Vector4(u2.x, u2.y, 0, 0),
                    p0 = new Vector4(p0.x, p0.y, p0.z, 0),
                    p1 = new Vector4(p1.x, p1.y, p1.z, 0),
                    p2 = new Vector4(p2.x, p2.y, p2.z, 0),
                    color = tint
                };
            }
            cached.geos[sub] = geo;
        }
        return cached;
    }

    private string gpuFault;

    private CachedMesh ExtractGpu(Mesh mesh)
    {
        GraphicsBuffer[] streams = null;
        GraphicsBuffer indices = null;
        try
        {
            int streamCount = mesh.vertexBufferCount;
            if (streamCount <= 0 || mesh.vertexCount <= 0)
                return null;
            streams = new GraphicsBuffer[streamCount];
            var bytes = new byte[streamCount][];
            var strides = new int[streamCount];
            for (int stream = 0; stream < streamCount; stream++)
            {
                GraphicsBuffer buffer = mesh.GetVertexBuffer(stream);
                if (buffer == null || !buffer.IsValid())
                    return null;
                streams[stream] = buffer;
                strides[stream] = buffer.stride;
                var raw = new byte[buffer.count * buffer.stride];
                buffer.GetData(raw);
                bytes[stream] = raw;
            }
            indices = mesh.GetIndexBuffer();
            if (indices == null || !indices.IsValid())
                return null;
            var indexBytes = new byte[indices.count * indices.stride];
            indices.GetData(indexBytes);
            bool wide = mesh.indexFormat == IndexFormat.UInt32;
            int posStream = mesh.GetVertexAttributeStream(VertexAttribute.Position);
            int posOffset = mesh.GetVertexAttributeOffset(VertexAttribute.Position);
            var posFormat = mesh.GetVertexAttributeFormat(VertexAttribute.Position);
            bool hasUv = mesh.HasVertexAttribute(VertexAttribute.TexCoord0);
            int uvStream = hasUv ? mesh.GetVertexAttributeStream(VertexAttribute.TexCoord0) : -1;
            int uvOffset = hasUv ? mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord0) : 0;
            var uvFormat = hasUv ? mesh.GetVertexAttributeFormat(VertexAttribute.TexCoord0) : VertexAttributeFormat.Float32;
            bool hasColor = mesh.HasVertexAttribute(VertexAttribute.Color);
            int colorStream = hasColor ? mesh.GetVertexAttributeStream(VertexAttribute.Color) : -1;
            int colorOffset = hasColor ? mesh.GetVertexAttributeOffset(VertexAttribute.Color) : 0;
            var colorFormat = hasColor ? mesh.GetVertexAttributeFormat(VertexAttribute.Color) : VertexAttributeFormat.UNorm8;
            var cached = new CachedMesh { vertices = mesh.vertexCount, geos = new CutTri[mesh.subMeshCount][] };
            for (int sub = 0; sub < mesh.subMeshCount; sub++)
            {
                int start = (int)mesh.GetIndexStart(sub);
                int count = (int)mesh.GetIndexCount(sub);
                int baseVertex = (int)mesh.GetBaseVertex(sub);
                int tris = count / 3;
                var geo = new CutTri[tris];
                for (int tri = 0; tri < tris; tri++)
                {
                    int i0 = ReadIndex(indexBytes, wide, start + tri * 3) + baseVertex;
                    int i1 = ReadIndex(indexBytes, wide, start + tri * 3 + 1) + baseVertex;
                    int i2 = ReadIndex(indexBytes, wide, start + tri * 3 + 2) + baseVertex;
                    Vector2 u0 = Read2(bytes, strides, uvStream, uvOffset, uvFormat, i0);
                    Vector2 u1 = Read2(bytes, strides, uvStream, uvOffset, uvFormat, i1);
                    Vector2 u2 = Read2(bytes, strides, uvStream, uvOffset, uvFormat, i2);
                    Vector3 p0 = Read3(bytes, strides, posStream, posOffset, posFormat, i0);
                    Vector3 p1 = Read3(bytes, strides, posStream, posOffset, posFormat, i1);
                    Vector3 p2 = Read3(bytes, strides, posStream, posOffset, posFormat, i2);
                    Color tint = hasColor
                        ? ReadColor(bytes, strides, colorStream, colorOffset, colorFormat, i0)
                        : Color.white;
                    geo[tri] = new CutTri
                    {
                        uv01 = new Vector4(u0.x, u0.y, u1.x, u1.y),
                        uv2pad = new Vector4(u2.x, u2.y, 0, 0),
                        p0 = new Vector4(p0.x, p0.y, p0.z, 0),
                        p1 = new Vector4(p1.x, p1.y, p1.z, 0),
                        p2 = new Vector4(p2.x, p2.y, p2.z, 0),
                        color = tint
                    };
                }
                cached.geos[sub] = geo;
            }
            return cached;
        }
        catch (Exception error)
        {
            gpuFault = error.Message;
            return null;
        }
        finally
        {
            if (streams != null)
            {
                for (int i = 0; i < streams.Length; i++)
                    if (streams[i] != null)
                        streams[i].Release();
            }
            if (indices != null)
                indices.Release();
        }
    }

    private static int ReadIndex(byte[] data, bool wide, int index)
    {
        int address = wide ? index * 4 : index * 2;
        if (address < 0 || address + (wide ? 4 : 2) > data.Length)
            return 0;
        return wide ? BitConverter.ToInt32(data, address) : BitConverter.ToUInt16(data, address);
    }

    private static Vector2 Read2(byte[][] streams, int[] strides, int stream, int offset, VertexAttributeFormat format, int index)
    {
        return new Vector2(
            ReadComponent(streams, strides, stream, offset, format, index, 0),
            ReadComponent(streams, strides, stream, offset, format, index, 1));
    }

    private static Vector3 Read3(byte[][] streams, int[] strides, int stream, int offset, VertexAttributeFormat format, int index)
    {
        return new Vector3(
            ReadComponent(streams, strides, stream, offset, format, index, 0),
            ReadComponent(streams, strides, stream, offset, format, index, 1),
            ReadComponent(streams, strides, stream, offset, format, index, 2));
    }

    private static Color ReadColor(byte[][] streams, int[] strides, int stream, int offset, VertexAttributeFormat format, int index)
    {
        return new Color(
            ReadComponent(streams, strides, stream, offset, format, index, 0),
            ReadComponent(streams, strides, stream, offset, format, index, 1),
            ReadComponent(streams, strides, stream, offset, format, index, 2),
            ReadComponent(streams, strides, stream, offset, format, index, 3));
    }

    private static float ReadComponent(byte[][] streams, int[] strides, int stream, int offset, VertexAttributeFormat format, int index, int component)
    {
        if (stream < 0 || stream >= streams.Length || index < 0)
            return component == 3 ? 1f : 0f;
        int width = format == VertexAttributeFormat.Float32 ? 4
            : format == VertexAttributeFormat.Float16 || format == VertexAttributeFormat.UNorm16 || format == VertexAttributeFormat.SNorm16 ? 2
            : 1;
        int address = index * strides[stream] + offset + component * width;
        byte[] data = streams[stream];
        if (data == null || address < 0 || address + width > data.Length)
            return component == 3 ? 1f : 0f;
        switch (format)
        {
            case VertexAttributeFormat.Float32:
                return BitConverter.ToSingle(data, address);
            case VertexAttributeFormat.Float16:
                return HalfToFloat(BitConverter.ToUInt16(data, address));
            case VertexAttributeFormat.UNorm8:
                return data[address] / 255f;
            case VertexAttributeFormat.UNorm16:
                return BitConverter.ToUInt16(data, address) / 65535f;
            case VertexAttributeFormat.SNorm16:
                return Math.Max(BitConverter.ToInt16(data, address) / 32767f, -1f);
            default:
                return 0f;
        }
    }

    private static float HalfToFloat(ushort value)
    {
        int sign = (value >> 15) & 1;
        int exponent = (value >> 10) & 0x1f;
        int mantissa = value & 0x3ff;
        if (exponent == 0)
            return (sign == 1 ? -1f : 1f) * MathF.Pow(2f, -14) * (mantissa / 1024f);
        if (exponent == 31)
            return mantissa == 0 ? (sign == 1 ? float.NegativeInfinity : float.PositiveInfinity) : float.NaN;
        return (sign == 1 ? -1f : 1f) * MathF.Pow(2f, exponent - 15) * (1f + mantissa / 1024f);
    }

    private static int TextureSlot(List<Texture> textures, Texture texture)
    {
        if (texture == null)
            return 0;
        for (int i = 0; i < textures.Count; i++)
            if (textures[i] == texture)
                return i;
        if (textures.Count >= 4)
            return 0;
        textures.Add(texture);
        return textures.Count - 1;
    }

    private static bool Cross(Material material)
    {
        string name = material.shader != null ? material.shader.name : string.Empty;
        return name.IndexOf("Grass", StringComparison.OrdinalIgnoreCase) >= 0
            || name.IndexOf("Cross", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static void Upload<T>(ref ComputeBuffer buffer, List<T> data, int stride) where T : struct
    {
        if (buffer != null)
            buffer.Release();
        int count = Mathf.Max(1, data.Count);
        buffer = new ComputeBuffer(count, stride, ComputeBufferType.Structured);
        if (data.Count == 0)
            buffer.SetData(new T[1]);
        else
            buffer.SetData(data);
    }

    private void ReleaseCutouts()
    {
        if (triangleBuffer != null)
        {
            triangleBuffer.Release();
            triangleBuffer = null;
        }
        if (instanceBuffer != null)
        {
            instanceBuffer.Release();
            instanceBuffer = null;
        }
        if (mapBuffer != null)
        {
            mapBuffer.Release();
            mapBuffer = null;
        }
        Shader.SetGlobalFloat("_BSCutCount", 0f);
        Shader.SetGlobalFloat("_BSMapCount", 0f);
        if (reflectTriangleBuffer != null)
        {
            reflectTriangleBuffer.Release();
            reflectTriangleBuffer = null;
        }
        if (reflectInstanceBuffer != null)
        {
            reflectInstanceBuffer.Release();
            reflectInstanceBuffer = null;
        }
        reflectSignature = int.MinValue;
        Shader.SetGlobalFloat("_BSReflectCount", 0f);
    }

    private void Disable()
    {
        Shader.SetGlobalFloat("_BSMeshRt", 0f);
        Shader.SetGlobalFloat("_BSReflectCount", 0f);
    }
}
