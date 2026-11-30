using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

public sealed class MeshAccel
{
    private const float Reach = 110f;
    private const float ReflectReach = 176f;

    private RayTracingAccelerationStructure accel;
    private RayTracingAccelerationStructure reflectAccel;
    private readonly List<Vector4> surfaceColors = new List<Vector4>();
    private ComputeBuffer colorBuffer;
    private readonly List<Renderer> renderers = new List<Renderer>();
    private readonly List<Renderer> solidCasters = new List<Renderer>();
    private readonly List<CutTri> triangles = new List<CutTri>();
    private readonly List<CutInst> instances = new List<CutInst>();
    private readonly List<CutTri> reflectTriangles = new List<CutTri>();
    private readonly List<CutInst> reflectInstances = new List<CutInst>();
    private ComputeBuffer reflectTriangleBuffer;
    private ComputeBuffer reflectInstanceBuffer;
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
    private float nextFastBuild;
    private int sunCount;
    private int reflectCount;
    private readonly Dictionary<Renderer, Piece> pieces = new Dictionary<Renderer, Piece>();
    private readonly List<Piece> byId = new List<Piece>();
    private readonly List<int> freeIds = new List<int>();
    private readonly HashSet<Renderer> seen = new HashSet<Renderer>();
    private readonly List<Piece> sweep = new List<Piece>();
    private readonly List<CutTri> scratch = new List<CutTri>();
    private readonly List<TriRange> freeTris = new List<TriRange>();
    private readonly Dictionary<ulong, GeometryStamp> geometryStamps = new Dictionary<ulong, GeometryStamp>();
    private bool draining;
    private bool sweeping;
    private int admitCursor;
    private int sweepCursor;
    private Action<string> frameLog;
    private Vector3 collectOrigin;

    public bool Update(Camera camera, Action<string> log)
    {
        if (camera == null || !SystemInfo.supportsRayTracing)
        {
            Disable();
            return false;
        }

        Ensure();
        try
        {
            frameLog = log;
            int admitted = 0;
            if (!draining && Time.unscaledTime >= nextScan)
            {
                Collect(camera);
                seen.Clear();
                admitCursor = 0;
                sweeping = false;
                draining = true;
            }
            // 16 por quadro: a cena de raios fica completa em poucos quadros em vez
            // de segundos (com 2, a luz indireta via buracos por chunks faltando).
            if (draining)
                admitted = Drain(16);
            // Malhas que o jogo trocou (chunk refeito/carregado): atualiza os dados de
            // superficie ANTES da reconstrucao. A estrutura usa a malha nova assim que
            // e reconstruida; se os dados ficassem para a varredura (0,8 s), os indices
            // dos triangulos apontavam para a malha antiga (reflexo piscando, com
            // textura errada e buracos ao carregar chunks).
            // So troca de OBJETO de malha (chunk carregado/refeito com malha nova), com
            // limite por quadro. Mudanca de forma na mesma malha fica para a varredura:
            // alguns objetos atualizam a malha no lugar todo quadro, e reconstrui-los
            // sempre fez o buffer de triangulos crescer ate faltar memoria (crash).
            admitted += RefreshChanged(32, out _);
            bool moved = false;
            if (!draining && Time.unscaledTime >= nextFastBuild)
            {
                nextFastBuild = Time.unscaledTime + 0.25f;
                moved = SyncTransforms();
            }
            if (admitted == 0 && !moved)
                return sunCount > 0 || reflectCount > 0;
            if (sunCount == 0 && reflectCount == 0)
            {
                Disable();
                return false;
            }
            var build = new RayTracingAccelerationStructure.BuildSettings(
                RayTracingAccelerationStructureBuildFlags.PreferFastTrace, Vector3.zero);
            if (sunCount > 0)
                accel.Build(build);
            if (reflectCount > 0)
                reflectAccel.Build(build);
            if (admitted > 0)
            {
                PublishColors();
                nextFastBuild = Time.unscaledTime + 0.25f;
            }
            Shader.SetGlobalRayTracingAccelerationStructure("_BSAccel", accel);
            Shader.SetGlobalRayTracingAccelerationStructure("_BSReflectAccel", reflectAccel);
            Shader.SetGlobalFloat("_BSMeshRt", 1f);
            if (!reported)
            {
                reported = true;
                log("Chunk em cota de 2 por quadro. Reflexo até " + ReflectReach + ".");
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

    public RayTracingAccelerationStructure Scene => reflectAccel;

    // Cena pronta para o passe de luz por raios (estrutura e dados de superficie).
    public bool ComputeReady => reflectAccel != null && reflectCount > 0
        && reflectTriangleBuffer != null && reflectInstanceBuffer != null;

    // Liga a cena de raios e os dados de superficie a um kernel de compute. Os
    // globais do Shader.SetGlobal nao chegam com seguranca ao compute.
    public void BindCompute(CommandBuffer cmd, ComputeShader shader, int kernel)
    {
        cmd.SetRayTracingAccelerationStructure(shader, kernel, "_BSReflectAccel", reflectAccel);
        cmd.SetComputeBufferParam(shader, kernel, "_BSReflectTri", reflectTriangleBuffer);
        cmd.SetComputeBufferParam(shader, kernel, "_BSReflectInst", reflectInstanceBuffer);
        if (colorBuffer != null)
            cmd.SetComputeBufferParam(shader, kernel, "_BSSurfColor", colorBuffer);
        for (int i = 0; i < 4; i++)
            cmd.SetComputeTextureParam(shader, kernel, "_BSReflectTex" + i,
                i < reflectTextures.Count && reflectTextures[i] != null ? reflectTextures[i] : Texture2D.whiteTexture);
        cmd.SetComputeFloatParam(shader, "_BSReflectCount", reflectInstances.Count);
        cmd.SetComputeFloatParam(shader, "_BSSurfCount", colorBuffer != null ? surfaceColors.Count : 0);
        cmd.SetComputeFloatParam(shader, "_BSMeshRt", 1f);
    }

    public void Clear()
    {
        RestoreCasters();
        Disable();
        if (accel != null)
            accel.ClearInstances();
        if (reflectAccel != null)
            reflectAccel.ClearInstances();
        pieces.Clear();
        byId.Clear();
        freeIds.Clear();
        seen.Clear();
        sweep.Clear();
        scratch.Clear();
        freeTris.Clear();
        reflectTriangles.Clear();
        reflectInstances.Clear();
        draining = false;
        sweeping = false;
        admitCursor = 0;
        sweepCursor = 0;
        sunCount = 0;
        reflectCount = 0;
        renderers.Clear();
        cutCache.Clear();
        geometryStamps.Clear();
        cutSignature = int.MinValue;
        reported = false;
        loggedUnread = false;
        loggedSample = false;
        ReleaseCutouts();
    }

    private int Drain(int budget)
    {
        int used = 0;
        while (used < budget && admitCursor < renderers.Count)
        {
            Renderer renderer = renderers[admitCursor++];
            if (!Alive(renderer) || SubMeshCount(renderer) <= 0)
                continue;
            seen.Add(renderer);
            Mesh mesh = SourceMesh(renderer);
            ulong meshId = mesh != null ? EntityId.ToULong(mesh.GetEntityId()) : 0ul;
            int vertices = mesh != null ? mesh.vertexCount : 0;
            if (!pieces.TryGetValue(renderer, out Piece piece))
            {
                Introduce(renderer, meshId, vertices);
                used++;
                continue;
            }
            // O jogo reaproveita o objeto do chunk: ao andar, o mesmo renderer vai
            // para outra posicao com uma malha nova e a antiga e destruida. So a mesma
            // malha (mesmo objeto) mantem a geometria; malha nova sempre reconstroi,
            // mesmo com o mesmo numero de indices (antes o chunk sumia dos raios).
            if (piece.Mesh == meshId && SameShape(piece, mesh))
            {
                piece.Vertices = vertices;
                bool nearSun = renderer.bounds.SqrDistance(collectOrigin) <= Reach * Reach;
                if (piece.CanSun && nearSun && !piece.Sun)
                {
                    AdmitSun(piece);
                    used++;
                }
                else if (piece.Sun && !nearSun)
                {
                    accel.RemoveInstance(renderer);
                    piece.Sun = false;
                    sunCount = Mathf.Max(0, sunCount - 1);
                    used++;
                }
                continue;
            }
            Detach(piece);
            Attach(piece, meshId, vertices);
            used++;
        }
        if (admitCursor < renderers.Count)
            return used;
        if (!sweeping)
        {
            sweep.Clear();
            foreach (var pair in pieces)
            {
                if (!seen.Contains(pair.Key))
                    sweep.Add(pair.Value);
            }
            sweepCursor = 0;
            sweeping = true;
        }
        while (used < budget && sweepCursor < sweep.Count)
        {
            Forget(sweep[sweepCursor++]);
            used++;
        }
        if (sweepCursor >= sweep.Count)
        {
            draining = false;
            nextScan = Time.unscaledTime + 0.8f;
        }
        return used;
    }

    private readonly List<Piece> changedScratch = new List<Piece>();

    private int RefreshChanged(int budget, out bool pending)
    {
        pending = false;
        changedScratch.Clear();
        foreach (var pair in pieces)
        {
            Piece piece = pair.Value;
            Renderer renderer = piece.Renderer;
            if (renderer == null || renderer is SkinnedMeshRenderer || !Alive(renderer))
                continue;
            if (!piece.Sun && !piece.Reflect)
                continue;
            Mesh mesh = SourceMesh(renderer);
            ulong meshId = mesh != null ? EntityId.ToULong(mesh.GetEntityId()) : 0ul;
            if (piece.Mesh == meshId || meshId == 0ul)
                continue;
            if (changedScratch.Count >= budget)
            {
                pending = true;
                break;
            }
            changedScratch.Add(piece);
        }
        foreach (Piece piece in changedScratch)
        {
            Mesh mesh = SourceMesh(piece.Renderer);
            ulong meshId = mesh != null ? EntityId.ToULong(mesh.GetEntityId()) : 0ul;
            Detach(piece);
            Attach(piece, meshId, mesh != null ? mesh.vertexCount : 0);
        }
        return changedScratch.Count;
    }

    private static bool SameShape(Piece piece, Mesh mesh)
    {
        if (mesh == null)
            return piece.Indices == 0;
        int subMeshes = mesh.subMeshCount;
        int indices = 0;
        for (int sub = 0; sub < subMeshes; sub++)
            indices += (int)mesh.GetIndexCount(sub);
        return piece.SubMeshes == subMeshes
            && piece.Indices == indices
            && (piece.Size - mesh.bounds.size).sqrMagnitude <= 0.01f;
    }

    private bool SyncTransforms()
    {
        bool moved = false;
        foreach (var pair in pieces)
        {
            Piece piece = pair.Value;
            Renderer renderer = piece.Renderer;
            if (renderer == null)
                continue;
            bool skinned = renderer is SkinnedMeshRenderer;
            if (!skinned && !Moved(piece))
                continue;
            if (skinned)
                RememberPose(piece);
            if (piece.Sun)
                accel.UpdateInstanceTransform(renderer);
            if (piece.Reflect)
                reflectAccel.UpdateInstanceTransform(renderer);
            moved = true;
        }
        return moved;
    }

    private void Introduce(Renderer renderer, ulong meshId, int vertices)
    {
        int id = freeIds.Count > 0 ? freeIds[freeIds.Count - 1] : byId.Count;
        if (freeIds.Count > 0)
            freeIds.RemoveAt(freeIds.Count - 1);
        var piece = new Piece { Renderer = renderer, Id = id };
        if (id == byId.Count)
            byId.Add(piece);
        else
            byId[id] = piece;
        pieces.Add(renderer, piece);
        Attach(piece, meshId, vertices);
    }

    private void Forget(Piece piece)
    {
        Detach(piece);
        pieces.Remove(piece.Renderer);
        if (piece.Id >= 0 && piece.Id < byId.Count)
            byId[piece.Id] = null;
        freeIds.Add(piece.Id);
    }

    private void AdmitSun(Piece piece)
    {
        Renderer renderer = piece.Renderer;
        if (renderer == null)
            return;
        Classify(renderer, out RayTracingSubMeshFlags[] sunFlags, out _, out bool sun, out _, out _);
        if (!sun)
            return;
        accel.AddInstance(renderer, sunFlags, false, false, 0x1u, (uint)piece.Id);
        piece.Sun = true;
        sunCount++;
    }

    private void Attach(Piece piece, ulong meshId, int vertices)
    {
        Renderer renderer = piece.Renderer;
        piece.Mesh = meshId;
        piece.Vertices = vertices;
        RememberPose(piece);
        Classify(renderer, out RayTracingSubMeshFlags[] sunFlags, out RayTracingSubMeshFlags[] reflectFlags,
            out bool sun, out bool reflect, out Vector4 color);
        renderer.rayTracingMode = renderer is SkinnedMeshRenderer
            ? RayTracingMode.DynamicGeometry
            : RayTracingMode.DynamicTransform;
        if (sun || reflect)
            renderer.shadowCastingMode = ShadowCastingMode.On;
        while (surfaceColors.Count <= piece.Id)
            surfaceColors.Add(Vector4.zero);
        surfaceColors[piece.Id] = color;
        piece.CanSun = sun;
        uint id = (uint)piece.Id;
        bool nearSun = renderer.bounds.SqrDistance(collectOrigin) <= Reach * Reach;
        if (sun && nearSun)
        {
            accel.AddInstance(renderer, sunFlags, false, false, 0x1u, id);
            piece.Sun = true;
            sunCount++;
        }
        if (reflect)
        {
            reflectAccel.AddInstance(renderer, reflectFlags, false, false, 0x1u, id);
            piece.Reflect = true;
            reflectCount++;
        }
        Mesh mesh = SourceMesh(renderer);
        RememberShape(piece, mesh);
        if (reflect)
            WriteReflect(piece);
        else
            ClearReflectSlot(piece);
    }

    private void Detach(Piece piece)
    {
        // Triangulos da malha antiga: o jogo destroi a malha ao trocar de chunk.
        if (piece.Mesh != 0ul)
            cutCache.Remove(piece.Mesh);
        Renderer renderer = piece.Renderer;
        if (renderer != null)
        {
            if (piece.Sun)
                accel.RemoveInstance(renderer);
            if (piece.Reflect)
                reflectAccel.RemoveInstance(renderer);
        }
        if (piece.Sun)
            sunCount = Mathf.Max(0, sunCount - 1);
        if (piece.Reflect)
            reflectCount = Mathf.Max(0, reflectCount - 1);
        piece.Sun = false;
        piece.Reflect = false;
        ReleaseTris(piece);
        ClearReflectSlot(piece);
    }

    private static void RememberShape(Piece piece, Mesh mesh)
    {
        if (mesh == null)
        {
            piece.Indices = 0;
            piece.SubMeshes = 0;
            piece.Size = Vector3.zero;
            return;
        }
        int indices = 0;
        for (int sub = 0; sub < mesh.subMeshCount; sub++)
            indices += (int)mesh.GetIndexCount(sub);
        piece.Indices = indices;
        piece.SubMeshes = mesh.subMeshCount;
        piece.Size = mesh.bounds.size;
    }

    private void WriteReflect(Piece piece)
    {
        scratch.Clear();
        CutInst inst = DescribeReflect(piece.Renderer, frameLog);
        int count = scratch.Count;
        int start = AllocateTris(piece, count);
        for (int i = 0; i < count; i++)
            reflectTriangles[start + i] = scratch[i];
        ShiftGeo(ref inst, start);
        while (reflectInstances.Count <= piece.Id)
            reflectInstances.Add(new CutInst { st = new Vector4(1f, 1f, 0f, 0f) });
        reflectInstances[piece.Id] = inst;
        UploadTriangles(start, count);
        UploadInstance(piece.Id);
        for (int i = 0; i < 4; i++)
            Shader.SetGlobalTexture("_BSReflectTex" + i, i < reflectTextures.Count ? reflectTextures[i] : Texture2D.whiteTexture);
    }

    private void ClearReflectSlot(Piece piece)
    {
        ReleaseTris(piece);
        if (piece.Id < 0)
            return;
        while (reflectInstances.Count <= piece.Id)
            reflectInstances.Add(new CutInst { st = new Vector4(1f, 1f, 0f, 0f) });
        reflectInstances[piece.Id] = new CutInst { st = new Vector4(1f, 1f, 0f, 0f) };
        UploadInstance(piece.Id);
    }

    private int AllocateTris(Piece piece, int count)
    {
        ReleaseTris(piece);
        if (count <= 0)
            return 0;
        for (int i = 0; i < freeTris.Count; i++)
        {
            if (freeTris[i].Count < count)
                continue;
            int start = freeTris[i].Start;
            int left = freeTris[i].Count - count;
            if (left == 0)
                freeTris.RemoveAt(i);
            else
                freeTris[i] = new TriRange { Start = start + count, Count = left };
            piece.TriStart = start;
            piece.TriCount = count;
            return start;
        }
        int append = reflectTriangles.Count;
        for (int i = 0; i < count; i++)
            reflectTriangles.Add(default);
        piece.TriStart = append;
        piece.TriCount = count;
        return append;
    }

    private void ReleaseTris(Piece piece)
    {
        if (piece.TriCount <= 0)
            return;
        // Lista ordenada e com faixas vizinhas juntadas: sem isso o espaco livre se
        // fragmentava e o buffer so crescia.
        int start = piece.TriStart, count = piece.TriCount;
        int at = 0;
        while (at < freeTris.Count && freeTris[at].Start < start)
            at++;
        if (at > 0 && freeTris[at - 1].Start + freeTris[at - 1].Count == start)
        {
            at--;
            start = freeTris[at].Start;
            count += freeTris[at].Count;
            freeTris.RemoveAt(at);
        }
        if (at < freeTris.Count && start + count == freeTris[at].Start)
        {
            count += freeTris[at].Count;
            freeTris.RemoveAt(at);
        }
        freeTris.Insert(at, new TriRange { Start = start, Count = count });
        piece.TriStart = 0;
        piece.TriCount = 0;
    }

    private static void ShiftGeo(ref CutInst inst, int delta)
    {
        uint shift = (uint)delta;
        if (inst.c0 > 0) inst.s0 += shift;
        if (inst.c1 > 0) inst.s1 += shift;
        if (inst.c2 > 0) inst.s2 += shift;
        if (inst.c3 > 0) inst.s3 += shift;
        if (inst.c4 > 0) inst.s4 += shift;
        if (inst.c5 > 0) inst.s5 += shift;
        if (inst.c6 > 0) inst.s6 += shift;
        if (inst.c7 > 0) inst.s7 += shift;
    }

    private void UploadTriangles(int start, int count)
    {
        if (count <= 0)
            return;
        int stride = Marshal.SizeOf<CutTri>();
        int need = reflectTriangles.Count;
        if (reflectTriangleBuffer == null || reflectTriangleBuffer.count < need)
        {
            int capacity = reflectTriangleBuffer == null ? Mathf.Max(need, 256) : Mathf.Max(need, reflectTriangleBuffer.count * 2);
            if (reflectTriangleBuffer != null)
                reflectTriangleBuffer.Release();
            reflectTriangleBuffer = new ComputeBuffer(capacity, stride, ComputeBufferType.Structured);
            reflectTriangleBuffer.SetData(reflectTriangles);
        }
        else
            reflectTriangleBuffer.SetData(reflectTriangles, start, start, count);
        Shader.SetGlobalBuffer("_BSReflectTri", reflectTriangleBuffer);
    }

    private void UploadInstance(int id)
    {
        if (id < 0 || id >= reflectInstances.Count)
            return;
        int stride = Marshal.SizeOf<CutInst>();
        int need = reflectInstances.Count;
        if (reflectInstanceBuffer == null || reflectInstanceBuffer.count < need)
        {
            int capacity = reflectInstanceBuffer == null ? Mathf.Max(need, 64) : Mathf.Max(need, reflectInstanceBuffer.count * 2);
            if (reflectInstanceBuffer != null)
                reflectInstanceBuffer.Release();
            reflectInstanceBuffer = new ComputeBuffer(capacity, stride, ComputeBufferType.Structured);
            reflectInstanceBuffer.SetData(reflectInstances);
        }
        else
            reflectInstanceBuffer.SetData(reflectInstances, id, id, 1);
        Shader.SetGlobalBuffer("_BSReflectInst", reflectInstanceBuffer);
        Shader.SetGlobalFloat("_BSReflectCount", reflectInstances.Count);
        if (!loggedReflect)
        {
            loggedReflect = true;
            if (frameLog != null)
                frameLog("Reflexo reaproveita o chunk que já entrou. Triangulos: " + reflectTriangles.Count + ".");
        }
    }

    private static void RememberPose(Piece piece)
    {
        Transform transform = piece.Renderer.transform;
        piece.Position = transform.position;
        piece.Rotation = transform.rotation;
    }

    private static bool Moved(Piece piece)
    {
        Transform transform = piece.Renderer.transform;
        bool moved = (transform.position - piece.Position).sqrMagnitude > 0.0004f
            || Quaternion.Angle(transform.rotation, piece.Rotation) > 0.5f;
        if (moved)
            RememberPose(piece);
        return moved;
    }

    private void Classify(Renderer renderer, out RayTracingSubMeshFlags[] sunFlags, out RayTracingSubMeshFlags[] reflectFlags,
        out bool sun, out bool reflect, out Vector4 color)
    {
        int subMeshes = SubMeshCount(renderer);
        sunFlags = new RayTracingSubMeshFlags[subMeshes];
        reflectFlags = new RayTracingSubMeshFlags[subMeshes];
        sun = false;
        reflect = false;
        Material[] materials = renderer.sharedMaterials;
        Color tint = Color.black;
        int tintCount = 0;
        bool cut = false;
        for (int sub = 0; sub < subMeshes; sub++)
        {
            Material material = materials != null && sub < materials.Length ? materials[sub] : null;
            if (Skip(material))
            {
                sunFlags[sub] = RayTracingSubMeshFlags.Disabled;
                reflectFlags[sub] = RayTracingSubMeshFlags.Disabled;
                continue;
            }
            // Vidro e recortes (folha, grama) entram como nao opacos: o tracado da
            // cena testa o alfa da textura (o raio passa pelos buracos) e deixa a luz
            // atravessar o vidro.
            if (GlassLike(material))
            {
                sunFlags[sub] = RayTracingSubMeshFlags.Disabled;
                reflectFlags[sub] = RayTracingSubMeshFlags.Enabled;
                reflect = true;
            }
            else if (CutsOut(material))
            {
                sunFlags[sub] = RayTracingSubMeshFlags.Disabled;
                reflectFlags[sub] = RayTracingSubMeshFlags.Enabled;
                reflect = true;
                cut = true;
            }
            else
            {
                sunFlags[sub] = RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly;
                reflectFlags[sub] = RayTracingSubMeshFlags.Enabled | RayTracingSubMeshFlags.ClosestHitOnly;
                sun = true;
                reflect = true;
            }
            tint += Albedo(material, CutsOut(material) && !GlassLike(material));
            tintCount++;
        }
        Color average = tintCount > 0 ? tint / tintCount : new Color(0.5f, 0.48f, 0.4f);
        color = new Vector4(average.r, average.g, average.b, cut ? 1f : 0f);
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

    private readonly List<Texture> reflectTextures = new List<Texture>();

    private CutInst DescribeReflect(Renderer renderer, Action<string> log)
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
            uint start = (uint)scratch.Count;
            uint count = 0;
            if (geo != null && geo.Length > 0)
            {
                bool cross = material != null && Cross(material);
                bool glass = GlassLike(material);
                bool clearFace = !cross && (glass || CutsOut(material));
                // Corte de alfa para todo recorte (antes so a grama tinha).
                float cutoff = !glass && CutsOut(material)
                    ? (material.HasProperty("_Cutoff") ? material.GetFloat("_Cutoff") : 0.5f)
                    : 0f;
                float tex = material != null ? ReflectTexture(reflectTextures, material.mainTexture) : 31f;
                // Marca: bit 0 cruz, bit 1 face clara, bit 2 vidro; textura nos bits 3+.
                float mark = (cross ? 1f : 0f) + (clearFace ? 2f : 0f) + (glass ? 4f : 0f);
                for (int tri = 0; tri < geo.Length; tri++)
                {
                    CutTri face = geo[tri];
                    face.uv2pad.z = tex * 8f + mark;
                    face.uv2pad.w = cutoff;
                    scratch.Add(face);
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
        collectOrigin = place;
        float reachSqr = ReflectReach * ReflectReach;
        Transform playerRoot = PlayerRoot();
        foreach (Renderer renderer in UnityEngine.Object.FindObjectsByType<Renderer>())
        {
            if (!Alive(renderer) || renderer is ParticleSystemRenderer || renderer is TrailRenderer || renderer is LineRenderer)
                continue;
            // O horizonte fica fora dos raios: suas secoes ficam sobre o terreno real
            // (escondidas so pelo shader) e fariam sombra em tudo.
            if (HorizonLod.Owns(renderer))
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
        Shader.SetGlobalFloat("_BSReflectCount", 0f);
    }

    private void Disable()
    {
        Shader.SetGlobalFloat("_BSMeshRt", 0f);
        Shader.SetGlobalFloat("_BSReflectCount", 0f);
    }

    private struct TriRange
    {
        public int Start;
        public int Count;
    }

    private sealed class Piece
    {
        public Renderer Renderer;
        public int Id;
        public bool Sun;
        public bool CanSun;
        public bool Reflect;
        public ulong Mesh;
        public int Vertices;
        public int Indices;
        public int SubMeshes;
        public int TriStart;
        public int TriCount;
        public Vector3 Size;
        public Vector3 Position;
        public Quaternion Rotation;
    }
}
