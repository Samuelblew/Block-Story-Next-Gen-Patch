using Blocksters.MathLib;
using Blocksters.Terrain.chunk;
using Blocksters.Terrain.renderer;
using UnityEngine;
using UnityEngine.Rendering;

// Grama dinamica:
//  - fios de grama 3D sobre os blocos de grama perto do jogador (GrassBlades.shader);
//  - pisada: jogador, mobs perto e o rastro recente do jogador empurram os fios e as
//    plantas de grama do jogo (Trample.hlsl, usado tambem pelo Grass.shader).
// A varredura do mundo e feita aos poucos (algumas linhas de colunas por quadro).
internal sealed class GrassField
{
    private static readonly int PatchesId = Shader.PropertyToID("_BSGrassPatches");
    private static readonly int AtlasStId = Shader.PropertyToID("_BSGrassAtlasST");
    private static readonly int ParamsId = Shader.PropertyToID("_BSGrassParams");
    private static readonly int WindId = Shader.PropertyToID("_BSGrassWind");
    private static readonly int LightId = Shader.PropertyToID("_BSGrassLight");
    private static readonly int SunId = Shader.PropertyToID("_BSGrassSun");
    private static readonly int BladesId = Shader.PropertyToID("_BSGrassBlades");
    private static readonly int CameraId = Shader.PropertyToID("_BSGrassCamera");
    private static readonly int SunDirId = Shader.PropertyToID("_BSGrassSunDir");
    private static readonly int JobId = Shader.PropertyToID("_BSGrassJob");
    private static readonly int DrawId = Shader.PropertyToID("_BSGrassDraw");
    private static readonly int TuftStId = Shader.PropertyToID("_BSGrassTuftST");
    private static readonly int TramplersId = Shader.PropertyToID("_BSTramplers");
    private static readonly int TrampleParamsId = Shader.PropertyToID("_BSTrampleParams");
    private const int MaxTramplers = 16;
    private const int TrailLength = 10;

    private readonly Material material;
    private readonly System.Action<string> log;
    private ComputeBuffer patches;
    private int patchCount;
    private readonly System.Collections.Generic.List<Vector4> building = new System.Collections.Generic.List<Vector4>();
    private readonly System.Collections.Generic.List<Vector4> ready = new System.Collections.Generic.List<Vector4>();
    private Vector3Int scanCenter;
    private int scanRow;
    private bool scanning;   // a linha comeca negativa: nao serve de sinal
    private int scanRadius;
    private Vector3 lastScanPosition = new Vector3(1e9f, 0, 0);
    private float nextRescan;
    private int topSide = -1;
    private IWorld world;
    private bool reported;

    private readonly Vector4[] tramplers = new Vector4[MaxTramplers];
    private readonly Vector4[] trail = new Vector4[TrailLength];   // xyz pe, w momento
    private int trailHead;
    private Vector3 lastTrailPoint = new Vector3(1e9f, 0, 0);
    private readonly System.Collections.Generic.List<Vector3> mobFeet = new System.Collections.Generic.List<Vector3>();
    private float nextMobScan;

    // Ajustes (menu F11).
    public bool BladesOn { get; set; } = true;
    public bool TrampleOn { get; set; } = true;
    public float Strength { get; set; } = 1f;
    public int BladesPerBlock { get; set; } = 6;
    public float Height { get; set; } = 0.55f;
    public int Radius { get; set; } = 28;

    private readonly ComputeShader compute;
    private readonly int kernel = -1;
    private ComputeBuffer blades;

    // Versao com raios (sombra por tufo na cena de raios) e o que liga a cena a ela.
    private readonly ComputeShader computeRays;
    private readonly int kernelRays = -1;
    private CommandBuffer dispatch;
    public System.Func<bool> RaysReady { get; set; }
    public System.Action<CommandBuffer, ComputeShader, int> BindRays { get; set; }

    public GrassField(Shader shader, ComputeShader bladeCompute, ComputeShader bladeComputeRays, System.Action<string> log)
    {
        compute = bladeCompute;
        computeRays = bladeComputeRays;
        if (computeRays != null && SystemInfo.supportsComputeShaders && SystemInfo.supportsInlineRayTracing)
            try { kernelRays = computeRays.FindKernel("Blades"); } catch (System.Exception) { kernelRays = -1; }
        if (compute != null && SystemInfo.supportsComputeShaders)
            try { kernel = compute.FindKernel("Blades"); } catch (System.Exception) { kernel = -1; }
        material = shader != null && shader.isSupported ? new Material(shader) { hideFlags = HideFlags.HideAndDontSave } : null;
        this.log = log;
        log?.Invoke(material != null ? "Grama 3D: shader carregado."
            : "Grama 3D indisponivel: shader " + (shader == null ? "ausente no bundle" : "nao suportado") + ".");
    }

    private int scansLogged;
    private string lastState;

    public void Update(Camera camera, Transform player, Material terrain, Material grassPlants,
        Color sky, Color sun)
    {
        var database = MasterDatabase.instance;
        IWorld activeWorld = database != null && database.terrain != null ? database.terrain.world : null;
        string state = "Grama 3D: camera " + (camera != null) + ", jogador " + (player != null) + ", mundo " + (activeWorld != null)
            + ", terreno " + (terrain != null) + ", grama 3D " + BladesOn + ".";
        if (state != lastState)
        {
            lastState = state;
            log?.Invoke(state);
        }
        if (camera == null || player == null || activeWorld == null)
        {
            Shader.SetGlobalVector(TrampleParamsId, Vector4.zero);
            return;
        }
        if (!ReferenceEquals(world, activeWorld))
        {
            if (world != null)
                world.BlockPlacedEvent -= OnBlockChanged;
            world = activeWorld;
            world.BlockPlacedEvent += OnBlockChanged;
            ready.Clear();
            building.Clear();
            scanning = false;
            patchCount = 0;
        }
        Vector3 feet = Feet(player);
        UpdateTramplers(feet, camera.transform.position);
        if (material == null || !BladesOn || terrain == null)
            return;

        ScanStep(feet);
        ApplyChanges();
        Draw(camera, terrain, grassPlants, sky, sun);
    }

    private static Vector3 Feet(Transform player)
    {
        var body = player.GetComponentInParent<CharacterController>();
        if (body == null)
            return player.position;
        return body.transform.TransformPoint(body.center - Vector3.up * (body.height * 0.5f));
    }

    // ------------------------------------------------------------------ pisada
    private void UpdateTramplers(Vector3 feet, Vector3 eye)
    {
        if (!TrampleOn || Strength <= 0f)
        {
            Shader.SetGlobalVector(TrampleParamsId, Vector4.zero);
            return;
        }
        float now = Time.time;
        // Rastro: um ponto a cada 0,6 bloco andado.
        if ((feet - lastTrailPoint).sqrMagnitude > 0.36f)
        {
            lastTrailPoint = feet;
            trail[trailHead] = new Vector4(feet.x, feet.y, feet.z, now);
            trailHead = (trailHead + 1) % TrailLength;
        }
        if (Time.unscaledTime >= nextMobScan)
        {
            nextMobScan = Time.unscaledTime + 0.5f;
            ScanMobs(eye);
        }
        int n = 0;
        tramplers[n++] = new Vector4(feet.x, feet.y, feet.z, 0.9f);
        foreach (var m in mobFeet)
        {
            if (n >= 6)
                break;
            tramplers[n++] = new Vector4(m.x, m.y, m.z, 0.85f);
        }
        // Rastro: a grama volta em ~3 s.
        for (int i = 0; i < TrailLength && n < MaxTramplers; i++)
        {
            Vector4 p = trail[i];
            float age = now - p.w;
            if (p.w <= 0f || age > 3f || age < 0f)
                continue;
            float strength = 1f - age / 3f;
            tramplers[n++] = new Vector4(p.x, p.y, p.z, 0.8f * strength * strength);
        }
        for (int i = n; i < MaxTramplers; i++)
            tramplers[i] = Vector4.zero;
        Shader.SetGlobalVectorArray(TramplersId, tramplers);
        Shader.SetGlobalVector(TrampleParamsId, new Vector4(n, Mathf.Clamp01(Strength), 0.9f, 0f));
    }

    private void ScanMobs(Vector3 eye)
    {
        mobFeet.Clear();
        foreach (var r in Object.FindObjectsByType<SkinnedMeshRenderer>(FindObjectsSortMode.None))
        {
            if (r == null || !r.enabled || !r.gameObject.activeInHierarchy)
                continue;
            Bounds b = r.bounds;
            Vector3 foot = new Vector3(b.center.x, b.min.y, b.center.z);
            if ((foot - eye).sqrMagnitude > 24f * 24f || (foot - eye).sqrMagnitude < 1.5f)
                continue;
            bool merged = false;
            foreach (var m in mobFeet)
                if ((new Vector2(m.x - foot.x, m.z - foot.z)).sqrMagnitude < 1f && Mathf.Abs(m.y - foot.y) < 2f)
                {
                    merged = true;
                    break;
                }
            if (!merged)
                mobFeet.Add(foot);
        }
        mobFeet.Sort((a, c) => (a - eye).sqrMagnitude.CompareTo((c - eye).sqrMagnitude));
    }

    // ------------------------------------------------------------------ varredura
    private int TopSide()
    {
        if (topSide >= 0)
            return topSide;
        for (int i = 0; i < BlockFace.normalf.Length; i++)
            if (BlockFace.normalf[i].y > 0.5f)
                topSide = i;
        return topSide;
    }

    private static bool IsGrassBlock(BlockType type) =>
        type == BlockTypes.Sod || type == BlockTypes.JungleSod || type == BlockTypes.SpaceSod || type == BlockTypes.ForgottenGrass;

    // Textura do tufo (atlas das plantas): a grama alta do jogo; no ceu, a do ceu.
    private static int TuftTexture(BlockType type) => type == BlockTypes.ForgottenGrass ? 96 : 55;

    private void ScanStep(Vector3 feet)
    {
        if (!scanning)
        {
            // Refaz ao andar 8 blocos (antes 3: varria o mundo o tempo todo andando).
            bool moved = (feet - lastScanPosition).sqrMagnitude > 64f;
            if (!moved && Time.unscaledTime < nextRescan)
                return;
            lastScanPosition = feet;
            nextRescan = Time.unscaledTime + 6f;
            scanCenter = Vector3Int.FloorToInt(feet);
            scanRadius = Mathf.Clamp(Radius, 8, 128);
            scanRow = -scanRadius;
            scanning = true;
            building.Clear();
        }
        int side = TopSide();
        int rows = 0;
        while (scanRow <= scanRadius && rows < 6)
        {
            int z = scanCenter.z + scanRow;
            for (int dx = -scanRadius; dx <= scanRadius; dx++)
            {
                if (dx * dx + scanRow * scanRow > scanRadius * scanRadius)
                    continue;
                int x = scanCenter.x + dx;
                ScanColumn(x, z, side);
            }
            scanRow++;
            rows++;
        }
        if (scanRow > scanRadius)
        {
            scanning = false;
            ready.Clear();
            ready.AddRange(building);
            Upload();
        }
    }

    // Todo bloco de grama da coluna ganha fios (nao so o primeiro de cima): grama
    // debaixo de arvores, de telhados ou de pontes tambem. Cada um leva a luz
    // gravada pelo jogo no espaco logo acima (ceu e tochas), como o chao.
    // Bloco colocado ou quebrado: a coluna e refeita na hora (antes o tufo ficava
    // flutuando ate a proxima varredura).
    private readonly System.Collections.Concurrent.ConcurrentQueue<Vector3Int> changed = new System.Collections.Concurrent.ConcurrentQueue<Vector3Int>();
    private readonly System.Collections.Generic.HashSet<long> changedColumns = new System.Collections.Generic.HashSet<long>();

    private void OnBlockChanged(Vector3i position, Block block) =>
        changed.Enqueue(new Vector3Int(position.X, position.Y, position.Z));

    private void ApplyChanges()
    {
        if (changed.IsEmpty)
            return;
        changedColumns.Clear();
        while (changed.TryDequeue(out Vector3Int p))
        {
            if (Mathf.Abs(p.x - scanCenter.x) > scanRadius || Mathf.Abs(p.z - scanCenter.z) > scanRadius)
                continue;
            changedColumns.Add(((long)p.x << 32) ^ (uint)p.z);
        }
        if (changedColumns.Count == 0 || ready.Count == 0 || scanning)
            return;
        // Tira os patches dessas colunas e varre de novo so elas.
        var kept = new System.Collections.Generic.List<Vector4>(ready.Count);
        for (int i = 0; i + 1 < ready.Count; i += 2)
        {
            Vector4 p = ready[i];
            long key = ((long)Mathf.FloorToInt(p.x) << 32) ^ (uint)Mathf.FloorToInt(p.z);
            if (changedColumns.Contains(key))
                continue;
            kept.Add(p);
            kept.Add(ready[i + 1]);
        }
        building.Clear();
        int side = TopSide();
        foreach (long key in changedColumns)
            ScanColumn((int)(key >> 32), (int)(uint)key, side);
        ready.Clear();
        ready.AddRange(kept);
        ready.AddRange(building);
        building.Clear();
        Upload();
    }

    private void ScanColumn(int x, int z, int side)
    {
        if (side < 0)
            return;
        int top = scanCenter.y + 24;
        int bottom = scanCenter.y - 32;
        Block above = world[x, top + 1, z];
        for (int y = top; y >= bottom; y--)
        {
            Block block = world[x, y, z];
            BlockType type = block.type;
            if (type != null && IsGrassBlock(type))
            {
                Surface s = type.GetSurface(side, block);
                int hue = RYBUtil.RGBEnc2[s.Hue & 63];
                float packed = TuftTexture(type) + hue * (1f / 4096f);
                BlockLight light = above.light;
                // y: altura do topo + textura do topo do bloco / 1024 (cor do tufo = cor do bloco).
                building.Add(new Vector4(x + 0.5f, y + 1f + Mathf.Clamp(s.Texture, 0, 1023) / 1024f, z + 0.5f, packed));
                building.Add(new Vector4(light.R / 15f, light.G / 15f, light.B / 15f, light.S / 15f));
            }
            if (!reported && type != null && (type.solid || type.liquid) && !type.air)
            {
                string key = type.name;
                surfaceTypes.TryGetValue(key, out int count);
                surfaceTypes[key] = count + 1;
            }
            above = block;
        }
    }
    private readonly System.Collections.Generic.Dictionary<string, int> surfaceTypes = new System.Collections.Generic.Dictionary<string, int>();

    private readonly System.Collections.Generic.List<Vector4> sorted = new System.Collections.Generic.List<Vector4>();
    private readonly float[] ringRadius = new float[3];
    private readonly int[] ringStart = new int[3];
    private readonly int[] ringCount = new int[3];
    private readonly MaterialPropertyBlock[] ringProps = { new MaterialPropertyBlock(), new MaterialPropertyBlock(), new MaterialPropertyBlock() };
    private static readonly int LodId = Shader.PropertyToID("_BSGrassLod");

    private void Upload()
    {
        patchCount = ready.Count / 2;
        if (!reported)
        {
            var list = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, int>>(surfaceTypes);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < list.Count && i < 6; i++)
                text.Append(list[i].Key).Append(' ').Append(list[i].Value).Append("; ");
            log?.Invoke("Grama 3D: varredura em " + scanCenter + " achou " + patchCount + " blocos de grama. Superficies: " + text);
            surfaceTypes.Clear();
            if (++scansLogged >= 3)
                reported = true;
        }
        if (patchCount == 0)
            return;
        // Aneis de detalhe: perto, meio, longe (os patches ficam em ordem de anel).
        float near = Mathf.Clamp(scanRadius * 0.25f, 12f, 32f);
        float mid = Mathf.Max(near + 8f, scanRadius * 0.5f);
        ringRadius[0] = near;
        ringRadius[1] = mid;
        ringRadius[2] = scanRadius;
        sorted.Clear();
        for (int ring = 0; ring < 3; ring++)
        {
            ringStart[ring] = sorted.Count;   // em vetores; vira patch abaixo
            float inner = ring == 0 ? -1f : ringRadius[ring - 1];
            float outer = ringRadius[ring];
            for (int i = 0; i + 1 < ready.Count; i += 2)
            {
                Vector4 p = ready[i];
                float dx = p.x - scanCenter.x, dz = p.z - scanCenter.z;
                float d = Mathf.Sqrt(dx * dx + dz * dz);
                // Folga de 12 blocos: andando ate a proxima varredura (8 blocos) a camera
                // nunca sai do anel reservado; o numero e o tamanho dos tufos seguem a
                // distancia real a cada quadro (sem troca brusca quando a varredura refaz).
                if (ring < 2)
                    outer += 12f;
                if (ring > 0)
                    inner += 12f;
                if (d > inner && (d <= outer || ring == 2))
                {
                    sorted.Add(p);
                    sorted.Add(ready[i + 1]);
                }
            }
            ringCount[ring] = (sorted.Count - ringStart[ring]) / 2;
            ringStart[ring] = ringStart[ring] / 2;
        }
        ready.Clear();
        ready.AddRange(sorted);
        patchCount = ready.Count / 2;
        int vectors = patchCount * 2;
        if (patches == null || patches.count < vectors)
        {
            patches?.Release();
            patches = new ComputeBuffer(Mathf.NextPowerOfTwo(vectors), 16);
        }
        patches.SetData(ready, 0, 0, vectors);
        if (!reported)
        {
            reported = true;
            log?.Invoke("Grama 3D: " + patchCount + " blocos de grama num raio de " + scanRadius + ".");
        }
    }

    // ------------------------------------------------------------------ desenho
    private void Draw(Camera camera, Material terrain, Material grassPlants, Color sky, Color sun)
    {
        if (patchCount == 0 || patches == null)
            return;
        Texture atlas = terrain.HasProperty("_MainTex") ? terrain.GetTexture("_MainTex") : null;
        if (atlas == null)
            return;
        if (compute == null || kernel < 0)
            return;
        Vector2 scale = terrain.GetTextureScale("_MainTex");
        Vector2 offset = terrain.GetTextureOffset("_MainTex");
        int perBlock = Mathf.Clamp(BladesPerBlock, 1, 16);
        Vector4 wind = new Vector4(0.8f, 0.6f, 0.6f, 3.5f);
        if (grassPlants != null && grassPlants.HasProperty("_WindDirection"))
        {
            Vector4 d = grassPlants.GetVector("_WindDirection");
            Vector2 dir = new Vector2(d.x, d.z);
            if (dir.sqrMagnitude > 1e-4f)
                dir.Normalize();
            else
                dir = new Vector2(0.8f, 0.6f);
            float strength = Mathf.Max(grassPlants.GetFloat("_WindStrength"), 0.35f);
            float speed = grassPlants.GetFloat("_WindSpeed");
            wind = new Vector4(dir.x, Mathf.Clamp(strength, 0.2f, 2f), dir.y, speed > 0.01f ? speed : 3.5f);
        }
        // Perto: todos os fios. Meio: um terco, mais largos. Longe: 3 fios largos
        // (cartoes). Na borda de cada anel os fios a mais encolhem ate o numero do
        // proximo anel, e a largura cresce com a distancia: sem degrau na transicao.
        int[] counts = { perBlock, Mathf.Max(2, perBlock / 3), 1 };
        float[] ringScale = { 1f, 1.25f, 1.7f };
        // Textura da grama alta do jogo (Grass 3D = tile 55 do atlas das plantas).
        Texture plantAtlas = grassPlants != null && grassPlants.HasProperty("_MainTex") ? grassPlants.GetTexture("_MainTex") : null;
        if (plantAtlas == null)
            return;
        Vector2 plantScale = grassPlants.GetTextureScale("_MainTex");
        Vector2 plantOffset = grassPlants.GetTextureOffset("_MainTex");
        material.SetTexture("_MainTex", plantAtlas);
        material.SetVector(TuftStId, new Vector4(plantScale.x, plantScale.y, plantOffset.x, plantOffset.y));
        int total = 0;
        for (int ring = 0; ring < 3; ring++)
            total += ringCount[ring] * counts[ring];
        if (total == 0)
            return;
        if (blades == null || blades.count < total * 5)
        {
            blades?.Release();
            blades = new ComputeBuffer(Mathf.NextPowerOfTwo(total * 5), 16);
        }
        // Com raios: a versao que traca a sombra de cada tufo na cena de raios.
        bool rays = kernelRays >= 0 && BindRays != null && RaysReady != null && RaysReady();
        ComputeShader cs = rays ? computeRays : compute;
        int k = rays ? kernelRays : kernel;
        // Luz principal (sol ou lua) para o compute.
        Vector4 skyLight = Shader.GetGlobalVector("_BSSkyLight");
        cs.SetTexture(k, "_MainTex", atlas);
        cs.SetBuffer(k, PatchesId, patches);
        cs.SetBuffer(k, BladesId, blades);
        cs.SetVector(AtlasStId, new Vector4(scale.x, scale.y, offset.x, offset.y));
        cs.SetVector(WindId, wind);
        cs.SetVector(LightId, sky);
        cs.SetVector(SunId, sun);
        Vector3 eye = camera.transform.position;
        cs.SetVector(CameraId, new Vector4(eye.x, eye.y, eye.z, Time.timeSinceLevelLoad));
        cs.SetVector(SunDirId, new Vector4(skyLight.x, skyLight.y, skyLight.z, 0f));
        cs.SetVector("_BSSkyLight", skyLight);
        cs.SetVector("_BSWetness", Shader.GetGlobalVector("_BSWetness"));
        cs.SetVector("_BSCloudLayer", Shader.GetGlobalVector("_BSCloudLayer"));
        cs.SetVector("_BSCloudWind", Shader.GetGlobalVector("_BSCloudWind"));
        cs.SetVector("_BSTrampleParams", Shader.GetGlobalVector("_BSTrampleParams"));
        cs.SetVectorArray("_BSTramplers", tramplers);
        cs.SetVector("_BSGrassRings", new Vector4(ringRadius[0], ringRadius[1], scanRadius, perBlock));
        cs.SetVector("_BSTerrainST", new Vector4(scale.x, scale.y, offset.x, offset.y));
        cs.SetTexture(k, "_BSPlantAtlas", plantAtlas);
        cs.SetVector("_BSPlantST", new Vector4(plantScale.x, plantScale.y, plantOffset.x, plantOffset.y));
        float height = Mathf.Clamp(Height, 0.1f, 1.5f);
        Vector3 c = scanCenter;
        var bounds = new Bounds(c, new Vector3(scanRadius * 2f + 4f, 64f, scanRadius * 2f + 4f));
        material.SetBuffer(BladesId, blades);
        int first = 0;
        for (int ring = 0; ring < 3; ring++)
        {
            int count = ringCount[ring] * counts[ring];
            if (count == 0)
                continue;
            int keep = ring < 2 ? counts[ring + 1] : 0;
            const int verts = 12;
            Vector4 parameters = new Vector4(counts[ring], height, ring == 2 ? scanRadius : 0f, ringScale[ring]);
            Vector4 lod = new Vector4(ringStart[ring], ringRadius[ring], keep, verts);
            cs.SetVector(ParamsId, parameters);
            cs.SetVector(LodId, lod);
            cs.SetVector(JobId, new Vector4(count, first, 0f, 0f));
            if (rays)
            {
                if (dispatch == null)
                    dispatch = new CommandBuffer { name = "Block Story grama (raios)" };
                dispatch.Clear();
                BindRays(dispatch, cs, k);
                dispatch.DispatchCompute(cs, k, (count + 63) / 64, 1, 1);
                Graphics.ExecuteCommandBuffer(dispatch);
            }
            else
                cs.Dispatch(k, (count + 63) / 64, 1, 1);
            var props = ringProps[ring];
            props.SetBuffer(BladesId, blades);
            props.SetVector(LodId, lod);
            props.SetVector(DrawId, new Vector4(first, 55f, 0f, 0f));
            // On: so para entrar na profundidade da camera (o passe de sombra se
            // descarta nos mapas de sombra do sol).
            Graphics.DrawProcedural(material, bounds, MeshTopology.Triangles, verts * count, 1,
                camera, props, ShadowCastingMode.On, true, 0);
            first += count;
        }
    }
    public void Clear()
    {
        if (world != null)
            world.BlockPlacedEvent -= OnBlockChanged;
        world = null;
        patches?.Release();
        patches = null;
        blades?.Release();
        blades = null;
        patchCount = 0;
        ready.Clear();
        building.Clear();
        scanning = false;
        lastScanPosition = new Vector3(1e9f, 0, 0);
        Shader.SetGlobalVector(TrampleParamsId, Vector4.zero);
    }
}
