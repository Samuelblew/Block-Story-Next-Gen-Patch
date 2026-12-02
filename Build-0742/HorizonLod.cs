using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using Blocksters.Terrain.chunk;
using Blocksters.Terrain.generator;
using UnityEngine;

// Horizonte no estilo Distant Horizons: uma quadtree de secoes de 64x64 colunas.
// Cada nivel dobra o tamanho da coluna (nivel 0 = 1 bloco). As secoes sao
// amostradas do gerador do jogo com as edicoes salvas por cima, geradas em
// threads proprias, guardadas em cache no disco e desenhadas atras do terreno
// real, que abre um "furo" no horizonte pelo shader.
internal sealed class HorizonLod
{
    private const float MaxReach = 10000f;
    private const int MaxLevel = 14;
    private const int Span0 = HorizonMesher.Size;

    private static readonly int HoleMinId = Shader.PropertyToID("_BSHorizonHoleMin");
    private static readonly int HoleMaxId = Shader.PropertyToID("_BSHorizonHoleMax");
    private static readonly int HazeId = Shader.PropertyToID("_BSHorizonHaze");
    private static readonly int HazeColorId = Shader.PropertyToID("_BSHorizonFogColor");
    private static readonly int SunLightId = Shader.PropertyToID("_SunLight");

    private ConfigEntry<float> distance;
    private ConfigEntry<float> quality;
    private ConfigEntry<int> threads;
    private ConfigEntry<float> haze;
    private ConfigEntry<bool> useCache;
    private ConfigEntry<int> memoryLimit;
    // Memoria das malhas na GPU. Passando do teto, o detalhe e o alcance caem
    // (pressao); folgando, voltam. Sem isso o espaco estourava a memoria de video.
    private long meshBytes;
    private int pressure;
    private System.Action<string> report;
    private float reach;
    private float shownReach = -1f;

    // Mundo ligado.
    private object boundWorld;
    private IChunkGenerator worldGenerator;
    private readonly ChunkArchive archive = new ChunkArchive();
    private HorizonCache cache;
    private int terrainLayer;
    // Camadas do mundo (terra, ceu, espaco, hades) e o cache de cada uma.
    private List<HorizonBand> bands = new List<HorizonBand>();
    private HorizonCache[] bandCaches = new HorizonCache[0];
    private readonly HashSet<int> visibleBands = new HashSet<int>();
    private string shownBands = "";

    // Chunks carregados pelo jogo, em coordenadas de chunk.
    private readonly HashSet<Vector3Int> live = new HashSet<Vector3Int>();
    private readonly HashSet<long> liveColumns = new HashSet<long>();
    private float nextWorldScan;

    // Secoes.
    private readonly Dictionary<SectionKey, Section> sections = new Dictionary<SectionKey, Section>();
    private readonly HashSet<SectionKey> selection = new HashSet<SectionKey>();
    private readonly List<Section> wantedList = new List<Section>();
    private readonly List<Section> scratch = new List<Section>();
    private readonly List<long> changedColumns = new List<long>();
    private float nextSelect;
    private Vector3 selectedAt = new Vector3(float.MaxValue, 0f, 0f);
    private bool retireDirty;

    // Threads.
    private readonly object queueGate = new object();
    private readonly List<Job> queue = new List<Job>();
    private readonly ConcurrentQueue<Result> results = new ConcurrentQueue<Result>();
    private readonly ConcurrentQueue<string> workerLog = new ConcurrentQueue<string>();
    private volatile int token;
    private volatile bool paused;
    private volatile float cameraX, cameraY, cameraZ;
    private int workerCount;
    private int sampleErrors;

    // Desenho.
    private GameObject root;
    private Material material;
    private Material sourceMaterial;
    private Shader horizonShader;
    private float nextMaterialSync;
    private Camera farCamera;
    private bool clipHooked;
    private float cullFar;
    private Texture2D tileAverages;
    private Vector3 liveMin, liveMax;
    private bool liveBoundsValid;
    private static readonly int SqueezeId = Shader.PropertyToID("_BSHorizonSqueeze");
    private static readonly int TileAverageId = Shader.PropertyToID("_BSTileAverage");
    private static readonly int TileGridId = Shader.PropertyToID("_BSTileGrid");
    private int uploadedSections;
    private int loggedReady = -1;

    private bool screenOpen;
    private float nextMenuScan;

    public void Bind(ConfigFile config, ConfigEntry<float> distance, System.Action<string> report)
    {
        this.distance = distance;
        this.report = report;
        quality = config.Bind("Horizonte", "Qualidade", 2f,
            new ConfigDescription("Detalhe do horizonte. Cada ponto a mais dobra a distancia em que um nivel de detalhe vale. Mais alto custa mais geracao e memoria.",
                new AcceptableValueRange<float>(1f, 4f)));
        threads = config.Bind("Horizonte", "Threads", 0,
            new ConfigDescription("Threads de geracao do horizonte. Zero escolhe pelo processador.",
                new AcceptableValueRange<int>(0, 8)));
        haze = config.Bind("Horizonte", "Neblina", 0.55f,
            new ConfigDescription("Quanto a distancia se mistura com a cor do ceu no horizonte.",
                new AcceptableValueRange<float>(0f, 1f)));
        useCache = config.Bind("Horizonte", "Cache", true,
            "Guarda as secoes geradas em BepInEx/cache/horizonte para reabrir o mundo sem gerar de novo.");
        memoryLimit = config.Bind("Horizonte", "Memoria maxima (MB)", 1536,
            new ConfigDescription("Teto da memoria de video das malhas do horizonte. Passando dele, o detalhe e o alcance caem sozinhos.",
                new AcceptableValueRange<int>(256, 8192)));
        quality.SettingChanged += (_, __) => nextSelect = 0f;
        Apply(distance != null ? distance.Value : 2000f, false);
    }

    public void SetDistance(float value)
    {
        Apply(value, true);
    }

    public System.Action ExtraGui { get; set; }

    public void ToggleScreen()
    {
        screenOpen = !screenOpen;
        Cursor.lockState = screenOpen ? CursorLockMode.None : CursorLockMode.Locked;
        Cursor.visible = screenOpen;
        report?.Invoke(screenOpen ? "Configuracao do horizonte aberta. F11 fecha." : "Configuracao do horizonte fechada.");
    }

    public void DrawScreen()
    {
        if (!screenOpen)
            return;
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
        float height = ExtraGui != null ? 560f : 280f;
        GUI.Window(47110, new Rect(Screen.width * 0.5f - 230f, Screen.height * 0.5f - height * 0.5f, 460f, height), DrawWindow, "Horizonte e grama");
    }

    private void DrawWindow(int id)
    {
        GUILayout.Label("Distancia do horizonte, em chunks. Zero desliga. Maximo 10000 chunks.");
        GUILayout.Label(reach.ToString("0") + " chunks (" + (reach * Chunk.SizeX).ToString("0") + " blocos)");
        float next = GUILayout.HorizontalSlider(reach, 0f, MaxReach);
        if (Mathf.Abs(next - reach) > 0.5f)
            SetDistance(next);
        GUILayout.Space(8f);
        if (quality != null)
        {
            GUILayout.Label("Qualidade: " + quality.Value.ToString("0.0"));
            float q = GUILayout.HorizontalSlider(quality.Value, 1f, 4f);
            if (Mathf.Abs(q - quality.Value) > 0.05f)
                quality.Value = Mathf.Round(q * 4f) / 4f;
        }
        GUILayout.Space(8f);
        GUILayout.Label(Status());
        GUILayout.Space(8f);
        // Outras secoes do menu F11 (grama dinamica, no TerrainRenderer).
        ExtraGui?.Invoke();
        GUILayout.Space(8f);
        if (GUILayout.Button("Fechar"))
            ToggleScreen();
    }

    private string Status()
    {
        if (boundWorld == null)
            return "Nenhum mundo aberto.";
        if (worldGenerator == null)
            return "Gerador do mundo indisponivel; o horizonte fica vazio.";
        int ready = 0;
        foreach (var section in wantedList)
        {
            if (section.Ready)
                ready++;
        }
        int pending;
        lock (queueGate)
            pending = queue.Count;
        return "Secoes prontas: " + ready + "/" + wantedList.Count + ", malhas " + (meshBytes >> 20) + " MB" +
               (pressure > 0 ? " (reducao " + pressure + "/8)" : "") + ", na fila: " + pending +
               ", threads: " + workerCount + ", chunks salvos: " + archive.SavedChunks + (archive.Ready ? "" : " (lendo)");
    }

    public void Hide()
    {
        paused = true;
        if (root != null)
            root.SetActive(false);
        RestoreFarClip();
    }

    private void Apply(float value, bool persist)
    {
        reach = Mathf.Clamp(value, 0f, MaxReach);
        if (distance != null && persist)
            distance.Value = reach;
        nextSelect = 0f;
        if (reach <= 0f)
            Hide();
        if (Mathf.Abs(shownReach - reach) < 0.5f)
            return;
        shownReach = reach;
        report?.Invoke(reach <= 0f
            ? "Horizonte desligado."
            : "Horizonte até " + reach.ToString("0") + " chunks.");
    }

    public void SetShader(Shader shader)
    {
        horizonShader = shader;
        if (material != null && shader != null)
            material.shader = shader;
    }

    private float BlockReach => reach * Chunk.SizeX;

    public bool Suppressed { get; set; }

    // Ceu aberto (0..15) da camada onde a camera esta (ver HorizonBand.OpenSkyAt).
    public int LayerSky { get; private set; } = 15;

    public void Update(Camera camera)
    {
        FlushWorkerLog();
        if (camera != null)
            LayerSky = HorizonBand.OpenSkyAt(bands, camera.transform.position.y);
        if (camera == null || reach <= 0f)
        {
            Hide();
            return;
        }
        float now = Time.unscaledTime;
        if (now >= nextWorldScan)
        {
            // A mascara do terreno real acompanha o carregamento dos chunks.
            nextWorldScan = now + 0.25f;
            ScanWorld();
        }
        if (boundWorld == null || worldGenerator == null || !EnsureRoot())
        {
            Hide();
            return;
        }
        paused = false;
        Vector3 place = camera.transform.position;
        cameraX = place.x;
        cameraY = place.y;
        cameraZ = place.z;
        bool bandsChanged = UpdateVisibleBands(place.y);
        Vector2 moved = new Vector2(place.x - selectedAt.x, place.z - selectedAt.z);
        if (now >= nextSelect || moved.sqrMagnitude > 16f * 16f || bandsChanged)
        {
            nextSelect = now + 0.5f;
            selectedAt = place;
            Select(place);
        }
        Invalidate();
        Upload();
        if (retireDirty)
        {
            retireDirty = false;
            Retire();
        }
        // Suppressed: so para a medicao de desempenho (F12).
        if (root.activeSelf == Suppressed)
            root.SetActive(!Suppressed);
        UpdateHole(place);
        UpdateMaterial(camera);
        FitDepth(camera, place);
        UpdateFar();
        if (uploadedSections != loggedReady && QueueEmpty())
        {
            loggedReady = uploadedSections;
            report?.Invoke("Horizonte: " + Status());
        }
    }

    // ---------------------------------------------------------------- mundo

    private void ScanWorld()
    {
        live.Clear();
        liveColumns.Clear();
        liveBoundsValid = false;
        object world = null;
        ChunkLoader sample = null;
        liveRanges.Clear();
        maskDirty = true;
        foreach (var loader in Object.FindObjectsByType<ChunkLoader>())
        {
            if (loader == null || loader.chunk == null)
                continue;
            Chunk chunk = loader.chunk;
            var coordinate = new Vector3Int(chunk.wx >> 5, chunk.wy >> 5, chunk.wz >> 5);
            live.Add(coordinate);
            liveColumns.Add(ChunkArchive.Key(coordinate.x, coordinate.z));
            // Para a mascara: so conta o chunk que o jogo ja desenha (tem malha) ou
            // que e vazio de verdade. Chunk carregado sem malha ainda deixa o
            // horizonte aparecer, para nao abrir buraco.
            if (chunk.empty || HasMesh(loader))
            {
                long column = ChunkArchive.Key(coordinate.x, coordinate.z);
                if (liveRanges.TryGetValue(column, out var range))
                    liveRanges[column] = (Mathf.Min(range.Low, coordinate.y), Mathf.Max(range.High, coordinate.y));
                else
                    liveRanges[column] = (coordinate.y, coordinate.y);
            }
            var low = new Vector3(chunk.wx, chunk.wy, chunk.wz);
            var high = low + new Vector3(32f, 32f, 32f);
            if (!liveBoundsValid)
            {
                liveMin = low;
                liveMax = high;
                liveBoundsValid = true;
            }
            else
            {
                liveMin = Vector3.Min(liveMin, low);
                liveMax = Vector3.Max(liveMax, high);
            }
            if (world == null && chunk.world != null)
            {
                world = chunk.world;
                sample = loader;
            }
        }
        if (world == null)
        {
            if (boundWorld != null)
                Unbind("Horizonte: mundo fechado.");
            return;
        }
        if (ReferenceEquals(world, boundWorld))
            return;
        Unbind(null);
        BindWorld(world, sample);
    }

    private void BindWorld(object world, ChunkLoader sample)
    {
        boundWorld = world;
        terrainLayer = sample != null ? sample.gameObject.layer : 0;
        worldGenerator = FindGenerator(world);
        object persistence = world.GetType().GetProperty("persistence", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(world);
        string folder = null;
        string seed = null;
        if (persistence != null)
        {
            if (persistence.GetType().GetField("directory", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(persistence) is DirectoryInfo directory && directory.Exists)
                folder = directory.FullName;
            seed = persistence.GetType().GetProperty("seed", BindingFlags.Instance | BindingFlags.Public)?.GetValue(persistence) as string;
        }
        archive.Open(folder);
        string cacheRoot = folder != null ? Path.Combine(Path.Combine(Paths.CachePath, "horizonte"), WorldId(folder, seed)) : null;
        System.Guid gameVersion = typeof(Chunk).Assembly.ManifestModule.ModuleVersionId;
        cache = cacheRoot != null ? new HorizonCache(cacheRoot, gameVersion) : null;
        bands = HorizonBand.For(worldGenerator);
        bandCaches = new HorizonCache[bands.Count];
        for (int i = 0; i < bands.Count; i++)
            bandCaches[i] = cacheRoot == null ? null
                : bands[i].Surface ? cache
                : new HorizonCache(Path.Combine(cacheRoot, "camada-v2-" + bands[i].Name), gameVersion);
        visibleBands.Clear();
        shownBands = "";
        if (worldGenerator == null)
        {
            report?.Invoke("Horizonte: gerador do mundo nao encontrado em " + world.GetType().Name + ".");
            return;
        }
        StartWorkers();
        if (folder != null)
        {
            // Catalogo de estruturas, para validar o horizonte fora do jogo.
            string catalog = Path.Combine(Path.Combine(Path.Combine(Paths.CachePath, "horizonte"), WorldId(folder, seed)), "estruturas.bin");
            try
            {
                if (!File.Exists(catalog))
                    report?.Invoke("Horizonte: " + HorizonStructures.Export(worldGenerator, catalog) + ".");
            }
            catch (System.Exception error)
            {
                report?.Invoke("Horizonte: falha ao exportar estruturas: " + error.Message);
            }
        }
        report?.Invoke("Horizonte ligado ao mundo " + (folder != null ? Path.GetFileName(folder) : "sem pasta") +
                       " com " + worldGenerator.GetType().Name + ", " + workerCount + " threads" +
                       (cache != null ? ", cache em disco." : ", sem cache."));
    }

    private void Unbind(string message)
    {
        token++;
        lock (queueGate)
        {
            queue.Clear();
            Monitor.PulseAll(queueGate);
        }
        while (results.TryDequeue(out _))
        {
        }
        foreach (var section in sections.Values)
            section.Destroy();
        sections.Clear();
        meshBytes = 0;
        pressure = 0;
        if (farAccel != null)
            farAccel.ClearInstances();
        farCount = 0;
        farDirty = true;
        farStale = true;
        farBuilt = false;
        wantedList.Clear();
        selection.Clear();
        archive.Close();
        cache = null;
        waterMaterial = null;
        bandCaches = new HorizonCache[0];
        bands = new List<HorizonBand>();
        visibleBands.Clear();
        shownBands = "";
        boundWorld = null;
        worldGenerator = null;
        workerCount = 0;
        selectedAt = new Vector3(float.MaxValue, 0f, 0f);
        if (root != null)
            root.SetActive(false);
        Shader.SetGlobalVector(HoleMinId, Vector4.zero);
        Shader.SetGlobalVector(MaskOriginId, Vector4.zero);
        liveRanges.Clear();
        maskDirty = true;
        if (message != null)
            report?.Invoke(message);
    }

    private static IChunkGenerator FindGenerator(object world)
    {
        for (System.Type type = world.GetType(); type != null; type = type.BaseType)
        {
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (typeof(IChunkGenerator).IsAssignableFrom(field.FieldType) && field.GetValue(world) is IChunkGenerator generator)
                    return generator;
            }
        }
        return null;
    }

    private static string WorldId(string folder, string seed)
    {
        string name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        foreach (char invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');
        unchecked
        {
            uint hash = 2166136261;
            foreach (char c in folder.ToLowerInvariant() + "|" + seed)
                hash = (hash ^ c) * 16777619;
            return name + "-" + hash.ToString("x8");
        }
    }

    // ---------------------------------------------------------------- quadtree

    private static int SpanOf(int level) => Span0 << level;

    private void Select(Vector3 place)
    {
        selection.Clear();
        float limit = BlockReach;
        int top = 0;
        while (top < MaxLevel && SpanOf(top) < limit)
            top++;
        int span = SpanOf(top);
        int minX = Mathf.FloorToInt((place.x - limit) / span), maxX = Mathf.FloorToInt((place.x + limit) / span);
        int minZ = Mathf.FloorToInt((place.z - limit) / span), maxZ = Mathf.FloorToInt((place.z + limit) / span);
        float split = quality != null ? quality.Value : 2f;
        UpdatePressure();
        foreach (int band in visibleBands)
        {
            // Camadas abaixo da do jogador: um nivel mais grosso (4x menos secoes).
            float bandSplit = band == ownBand ? split : Mathf.Max(1f, split - 1f);
            bandSplit = Mathf.Max(1f, bandSplit - 0.25f * pressure);
            float bandLimit = limit / (1f + (band == ownBand ? 0.15f : 0.5f) * pressure);
            for (int sx = minX; sx <= maxX; sx++)
            for (int sz = minZ; sz <= maxZ; sz++)
                Visit(top, sx, sz, band, place, bandLimit, bandSplit);
        }

        wantedList.Clear();
        foreach (var key in selection)
        {
            if (!sections.TryGetValue(key, out var section))
            {
                section = new Section(key);
                sections[key] = section;
            }
            wantedList.Add(section);
        }
        foreach (var section in sections.Values)
            section.Wanted = selection.Contains(section.Key);
        foreach (var section in wantedList)
        {
            if (!section.Ready && section.Pending == 0)
                Enqueue(section, false);
        }
        retireDirty = true;
    }

    private void Visit(int level, int sx, int sz, int band, Vector3 place, float limit, float split)
    {
        var key = new SectionKey(level, sx, sz, band);
        float d = Distance(key, place);
        if (d > limit)
            return;
        if (level > 0 && d < SpanOf(level) * split)
        {
            for (int a = 0; a < 2; a++)
            for (int b = 0; b < 2; b++)
                Visit(level - 1, sx * 2 + a, sz * 2 + b, band, place, limit, split);
            return;
        }
        selection.Add(key);
    }

    // Distancia horizontal ate a secao, somada a distancia vertical ate a camada
    // (a terra vista do ceu esta centenas de blocos abaixo: detalhe de longe).
    private float Distance(SectionKey key, Vector3 place)
    {
        float span = SpanOf(key.Level);
        float x0 = key.X * span, z0 = key.Z * span;
        float dx = Mathf.Max(0f, Mathf.Max(x0 - place.x, place.x - (x0 + span)));
        float dz = Mathf.Max(0f, Mathf.Max(z0 - place.z, place.z - (z0 + span)));
        float dy = 0f;
        var all = bands;
        if (key.Band < all.Count)
        {
            HorizonBand band = all[key.Band];
            if (place.y < band.Low || place.y >= band.High)
                dy = Mathf.Abs(place.y - band.Reference);
        }
        return Mathf.Sqrt(dx * dx + dz * dz + dy * dy);
    }

    // Camadas desenhadas: a do jogador e as de baixo (ver HorizonBand). Verdadeiro
    // quando o conjunto mudou.
    private readonly HashSet<int> bandScratch = new HashSet<int>();
    private int ownBand = -1;

    private bool UpdateVisibleBands(float y)
    {
        ownBand = HorizonBand.Visible(bands, y, bandScratch);
        bool changed = !bandScratch.SetEquals(visibleBands);
        if (changed)
        {
            visibleBands.Clear();
            visibleBands.UnionWith(bandScratch);
        }
        if (changed)
        {
            var names = new List<string>();
            foreach (var band in bands)
            {
                if (visibleBands.Contains(band.Index))
                    names.Add(band.Name);
            }
            string text = string.Join(", ", names);
            if (text != shownBands && bands.Count > 1)
                report?.Invoke("Horizonte: camadas " + (text.Length > 0 ? text : "nenhuma") + ".");
            shownBands = text;
        }
        return changed;
    }

    private long BudgetBytes => (long)(memoryLimit != null ? memoryLimit.Value : 1536) * 1024L * 1024L;

    private void UpdatePressure()
    {
        int before = pressure;
        long budget = BudgetBytes;
        if (meshBytes > budget)
            pressure = Mathf.Min(pressure + 1, 8);
        else if (meshBytes < budget * 6 / 10 && pressure > 0 && QueueEmpty())
            pressure--;
        if (pressure != before)
            report?.Invoke("Horizonte: malhas em " + (meshBytes >> 20) + " MB (teto " + (budget >> 20) + " MB), reducao de detalhe " + pressure + "/8.");
    }

    // Uma secao fora da selecao continua visivel ate que todas as secoes novas
    // que cobrem a mesma area estejam prontas; assim a troca de nivel nao abre buraco.
    private void Retire()
    {
        scratch.Clear();
        foreach (var section in sections.Values)
        {
            if (!section.Wanted)
                scratch.Add(section);
        }
        foreach (var section in scratch)
        {
            if (section.Ready && !CoveredByReady(section))
                continue;
            FarRemove(section);
            meshBytes -= section.Bytes;
            section.Destroy();
            sections.Remove(section.Key);
        }
    }

    private bool CoveredByReady(Section old)
    {
        // Camada que saiu de vista: some ja.
        if (!visibleBands.Contains(old.Key.Band))
            return true;
        long span = SpanOf(old.Key.Level);
        long x0 = old.Key.X * span, z0 = old.Key.Z * span;
        foreach (var section in wantedList)
        {
            if (section.Ready || section.Key.Band != old.Key.Band)
                continue;
            long s = SpanOf(section.Key.Level);
            long sx0 = section.Key.X * s, sz0 = section.Key.Z * s;
            if (sx0 < x0 + span && x0 < sx0 + s && sz0 < z0 + span && z0 < sz0 + s)
                return false;
        }
        return true;
    }

    // Arquivos .chunk regravados pelo jogo: refaz so as secoes cujas amostras caem
    // na coluna alterada. A malha antiga fica na tela ate a nova chegar.
    private void Invalidate()
    {
        archive.DrainChanges(changedColumns);
        if (changedColumns.Count == 0)
            return;
        foreach (long column in changedColumns)
        {
            int cx = (int)(column >> 32), cz = (int)column;
            foreach (var section in sections.Values)
            {
                if (!section.Wanted || !Samples(section.Key, cx, cz))
                    continue;
                section.Version++;
                Enqueue(section, true);
            }
        }
    }

    private static bool Samples(SectionKey key, int cx, int cz)
    {
        return SamplesAxis(key.Level, key.X, cx) && SamplesAxis(key.Level, key.Z, cz);
    }

    private static bool SamplesAxis(int level, int section, int chunk)
    {
        // Amostras em first + n*cell, n de 0 a 65 (colunas -1 a 64, com o apron).
        // Ha amostra na coluna de chunk se a primeira amostra >= from cair antes de to.
        long cell = 1L << level;
        long first = (long)section * Span0 * cell - cell + cell / 2;
        long from = (long)chunk << 5, to = from + 32;
        long n = from <= first ? 0 : (from - first + cell - 1) / cell;
        return n <= Span0 + 1 && first + n * cell < to;
    }

    // ---------------------------------------------------------------- threads

    private void StartWorkers()
    {
        int count = threads != null && threads.Value > 0
            ? threads.Value
            : Mathf.Clamp(System.Environment.ProcessorCount / 4, 1, 3);
        var clones = new List<IChunkGenerator>();
        for (int i = 0; i < count; i++)
        {
            IChunkGenerator clone;
            try
            {
                clone = worldGenerator.CloneForParallel();
            }
            catch (System.Exception error)
            {
                report?.Invoke("Horizonte: o gerador nao aceita copia paralela (" + error.Message + ").");
                break;
            }
            if (clone == null || ReferenceEquals(clone, worldGenerator))
            {
                report?.Invoke("Horizonte: o gerador " + worldGenerator.GetType().Name + " nao tem copia paralela; nada sera gerado para nao disputar com o jogo.");
                break;
            }
            clones.Add(clone);
        }
        workerCount = clones.Count;
        int current = token;
        ChunkArchive edits = archive;
        HorizonCache[] stores = bandCaches;
        List<HorizonBand> layers = bands;
        bool described = false;
        foreach (var clone in clones)
        {
            var sampler = new HorizonSampler(clone, edits);
            var layered = new HorizonBandSampler[layers.Count];
            int valid = 0, built = 0;
            for (int b = 0; b < layers.Count; b++)
            {
                if (layers[b].Surface)
                    continue;
                layered[b] = new HorizonBandSampler(clone, layers[b], edits);
                if (layered[b].Valid)
                {
                    valid++;
                    if (layered[b].HasStructures)
                        built++;
                }
                else
                    layered[b] = null;
            }
            if (!described)
            {
                described = true;
                report?.Invoke("Horizonte: modo " + (sampler.Fast ? "V3 direto" : sampler.Layered ? "V2 litosfera" : "generico") +
                               ", estruturas " + (sampler.HasStructures ? "ligadas" : "indisponiveis") +
                               ", grade de arvores " + (sampler.HasTrees ? "sim" : "nao") +
                               ", camadas extras " + valid + " (" + built + " com estruturas).");
            }
            var set = new WorkSet { Surface = sampler, Layers = layered, Stores = stores };
            var thread = new Thread(() => Work(current, set))
            {
                IsBackground = true,
                Name = "Horizonte",
                Priority = System.Threading.ThreadPriority.BelowNormal
            };
            thread.Start();
        }
    }

    private bool QueueEmpty()
    {
        lock (queueGate)
            return queue.Count == 0;
    }

    private void Enqueue(Section section, bool urgent)
    {
        section.Pending++;
        lock (queueGate)
        {
            queue.Add(new Job { Section = section, Version = section.Version, Urgent = urgent });
            Monitor.Pulse(queueGate);
        }
    }

    private sealed class WorkSet
    {
        public HorizonSampler Surface;
        public HorizonBandSampler[] Layers;
        public HorizonCache[] Stores;
    }

    private void Work(int current, WorkSet set)
    {
        var mesher = new HorizonMesher();
        var grid = new HorizonColumn[HorizonMesher.Apron * HorizonMesher.Apron];
        while (current == token)
        {
            Job job;
            lock (queueGate)
            {
                if (paused || queue.Count == 0)
                {
                    Monitor.Wait(queueGate, 250);
                    continue;
                }
                int best = 0;
                float bestScore = float.MaxValue;
                var place = new Vector3(cameraX, cameraY, cameraZ);
                for (int i = 0; i < queue.Count; i++)
                {
                    float score = Score(queue[i], place);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = i;
                    }
                }
                job = queue[best];
                queue[best] = queue[queue.Count - 1];
                queue.RemoveAt(queue.Count - 1);
            }
            var result = new Result { Section = job.Section, Version = job.Version, Token = current };
            if (!job.Section.Wanted)
            {
                result.Dropped = true;
                results.Enqueue(result);
                continue;
            }
            try
            {
                if (Fill(job.Section.Key, set, grid, current))
                    result.Mesh = mesher.Build(grid, job.Section.Key.Level);
                else
                    result.Dropped = true;
            }
            catch (System.Exception error)
            {
                result.Failed = true;
                workerLog.Enqueue("Horizonte: falha na secao " + job.Section.Key + ": " + error.GetType().Name + " " + error.Message);
            }
            results.Enqueue(result);
        }
    }

    // Mais perto primeiro, mas niveis grossos sobem na fila: o horizonte inteiro
    // aparece cedo em baixa resolucao e depois ganha detalhe, como no DH.
    private float Score(Job job, Vector3 place)
    {
        float score = Distance(job.Section.Key, place) / (1f + job.Section.Key.Level);
        return job.Urgent ? score * 0.25f : score;
    }

    private bool Fill(SectionKey key, WorkSet set, HorizonColumn[] grid, int current)
    {
        HorizonCache store = key.Band < set.Stores.Length ? set.Stores[key.Band] : null;
        HorizonBandSampler layer = key.Band < set.Layers.Length ? set.Layers[key.Band] : null;
        HorizonSampler sampler = set.Surface;
        if (layer == null && key.Band != 0)
        {
            // Camada sem gerador acessivel: secao vazia.
            System.Array.Clear(grid, 0, grid.Length);
            return true;
        }
        int level = key.Level;
        int cell = 1 << level;
        long originX = (long)key.X * Span0 * cell;
        long originZ = (long)key.Z * Span0 * cell;
        long stamp = EditStamp(level, originX, originZ);
        bool cached = useCache != null && useCache.Value && store != null;
        if (cached && store.TryLoad(level, key.X, key.Z, stamp, grid))
            return true;
        sampler.ForgetEdits();
        layer?.ForgetEdits();
        int half = cell / 2;
        for (int k = -1; k <= Span0; k++)
        {
            if (current != token)
                return false;
            int z = (int)(originZ + (long)k * cell + half);
            for (int i = -1; i <= Span0; i++)
            {
                int x = (int)(originX + (long)i * cell + half);
                try
                {
                    grid[HorizonMesher.Index(i, k)] = layer != null ? layer.Sample(x, z, level) : sampler.Sample(x, z, level);
                }
                catch (System.Exception error)
                {
                    grid[HorizonMesher.Index(i, k)] = default;
                    if (Interlocked.Increment(ref sampleErrors) <= 3)
                        workerLog.Enqueue("Horizonte: coluna " + x + "," + z + " falhou: " + error.GetType().Name + " " + error.Message);
                }
            }
        }
        if (cached)
            store.Save(level, key.X, key.Z, stamp, grid);
        return true;
    }

    // Carimbo das edicoes que a secao enxerga. Em niveis finos e a area inteira;
    // em niveis com celula de 32+ blocos, so as colunas de chunk amostradas.
    private long EditStamp(int level, long originX, long originZ)
    {
        int cell = 1 << level;
        if (cell < 32)
        {
            int minCx = (int)((originX - cell) >> 5), minCz = (int)((originZ - cell) >> 5);
            int maxCx = (int)((originX + (Span0 + 1L) * cell) >> 5), maxCz = (int)((originZ + (Span0 + 1L) * cell) >> 5);
            return archive.Stamp(minCx, minCz, maxCx, maxCz);
        }
        long hash = 0;
        int half = cell / 2;
        for (int k = -1; k <= Span0; k++)
        {
            int cz = (int)((originZ + (long)k * cell + half) >> 5);
            for (int i = -1; i <= Span0; i++)
            {
                int cx = (int)((originX + (long)i * cell + half) >> 5);
                if (archive.HasColumn(cx, cz))
                    hash ^= archive.Stamp(cx, cz, cx, cz) * 31 + ChunkArchive.Key(cx, cz);
            }
        }
        return hash;
    }

    private void FlushWorkerLog()
    {
        while (workerLog.TryDequeue(out string message))
            report?.Invoke(message);
    }

    // ---------------------------------------------------------------- malhas

    private void Upload()
    {
        float deadline = Time.realtimeSinceStartup + 0.004f;
        int uploads = 0;
        while (results.TryPeek(out _) && (uploads == 0 || Time.realtimeSinceStartup < deadline))
        {
            if (!results.TryDequeue(out Result result))
                break;
            if (result.Token != token)
                continue;
            Section section = result.Section;
            section.Pending = Mathf.Max(0, section.Pending - 1);
            if (!sections.TryGetValue(section.Key, out var current) || !ReferenceEquals(current, section))
                continue;
            if (result.Version != section.Version || result.Dropped)
                continue;
            // Muito acima do teto: camadas de baixo esperam (sem malha) ate a
            // pressao reduzir a selecao. A do jogador sempre entra.
            if (!result.Failed && result.Mesh != null && section.Key.Band != ownBand && meshBytes > BudgetBytes * 2)
            {
                result.Mesh = null;
            }
            if (result.Failed)
            {
                section.Ready = true;
                FarRemove(section);
                meshBytes -= section.Bytes;
                section.Show(null, root.transform, material, terrainLayer);
                meshBytes += section.Bytes;
                // (FarRemove antes do Show: mesma razao abaixo.)
            }
            else
            {
                // Tira da estrutura de raios ANTES de trocar a malha: o Show destroi a
                // antiga, e a estrutura montada ainda apontaria para ela na GPU.
                FarRemove(section);
                meshBytes -= section.Bytes;
                section.Show(result.Mesh, root.transform, material, terrainLayer);
                meshBytes += section.Bytes;
                if (result.Mesh != null)
                    FarAdd(section);
                section.Ready = true;
                uploadedSections++;
                uploads++;
            }
            retireDirty = true;
        }
    }

    private bool EnsureRoot()
    {
        if (material == null)
        {
            sourceMaterial = TerrainMaterial();
            if (sourceMaterial == null)
                return false;
            material = new Material(sourceMaterial) { name = "Horizonte" };
            if (horizonShader != null)
                material.shader = horizonShader;
            else
                report?.Invoke("Horizonte: Horizon.shader ausente no bundle; usando o shader do terreno.");
            BindAtlases();
        }
        if (root == null)
        {
            root = new GameObject("Block Story horizonte");
            ownerRoot = root.transform;
            Object.DontDestroyOnLoad(root);
            root.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            root.SetActive(false);
        }
        return true;
    }

    private Material waterMaterial;
    private static readonly int WaterHueId = Shader.PropertyToID("_Hue");
    private static readonly int WaterHorizonId = Shader.PropertyToID("_horizonColor");
    private static readonly int HorizonWaterHueId = Shader.PropertyToID("_BSWaterHue");
    private static readonly int HorizonWaterSkyId = Shader.PropertyToID("_BSWaterHorizon");

    private void UpdateMaterial(Camera camera)
    {
        float now = Time.unscaledTime;
        if (now < nextMaterialSync)
            return;
        nextMaterialSync = now + 0.25f;
        if (sourceMaterial == null)
            sourceMaterial = TerrainMaterial();
        if (sourceMaterial != null && sourceMaterial.HasProperty(SunLightId) && material.HasProperty(SunLightId))
            material.SetColor(SunLightId, sourceMaterial.GetColor(SunLightId));
        // Agua do horizonte com a mesma cor e o mesmo ceu refletido da agua perto.
        if (waterMaterial == null)
        {
            Material[] chunkMaterials = ChunkMaterials();
            waterMaterial = chunkMaterials != null && chunkMaterials.Length > 1 ? chunkMaterials[1] : null;
        }
        if (waterMaterial != null)
        {
            if (waterMaterial.HasProperty(WaterHueId))
                material.SetColor(HorizonWaterHueId, waterMaterial.GetColor(WaterHueId));
            if (waterMaterial.HasProperty(WaterHorizonId))
                material.SetColor(HorizonWaterSkyId, waterMaterial.GetColor(WaterHorizonId));
        }
        Color fog = RenderSettings.fog ? RenderSettings.fogColor : camera.backgroundColor;
        Shader.SetGlobalColor(HazeColorId, fog);
    }

    // Mascara do terreno real: uma textura com uma celula por coluna de chunk em
    // volta da camera, com a faixa vertical dos chunks que o jogo ja desenha. O
    // shader descarta o horizonte exatamente ali, sem faixa de sobreposicao com o
    // terreno real (era o que piscava) e sem a caixa quadrada que pulava quando os
    // chunks da borda carregavam.
    private const int MaskSize = 64;
    private static readonly int MaskId = Shader.PropertyToID("_BSHorizonMask");
    private static readonly int MaskOriginId = Shader.PropertyToID("_BSHorizonMaskOrigin");
    private readonly Dictionary<long, (int Low, int High)> liveRanges = new Dictionary<long, (int Low, int High)>();
    private Texture2D liveMask;
    private readonly Color32[] maskPixels = new Color32[MaskSize * MaskSize];
    private bool maskDirty = true;
    private int maskOriginX = int.MinValue, maskOriginZ = int.MinValue;

    private static bool HasMesh(ChunkLoader loader)
    {
        var filter = loader.GetComponent<MeshFilter>();
        Mesh mesh = filter != null ? filter.sharedMesh : null;
        return mesh != null && mesh.vertexCount > 0;
    }

    private void UpdateHole(Vector3 place)
    {
        int ccx = Mathf.FloorToInt(place.x / 32f), ccz = Mathf.FloorToInt(place.z / 32f);
        if (liveMask == null)
        {
            // Linear: os valores sao dados (faixa de chunks), nao cor.
            liveMask = new Texture2D(MaskSize, MaskSize, TextureFormat.RGBA32, false, true)
            {
                name = "Horizonte mascara",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };
        }
        int originX = ccx - MaskSize / 2, originZ = ccz - MaskSize / 2;
        if (maskDirty || originX != maskOriginX || originZ != maskOriginZ)
            RefreshMask(originX, originZ);

        // Neblina comeca no fim do anel de colunas carregadas.
        int radius = -1;
        for (int r = 0; r <= 32; r++)
        {
            if (!RingLoaded(ccx, ccz, r))
                break;
            radius = r;
        }
        float start = radius < 0 ? 0f : radius * 32f;
        holeStart = start;
        float strength = haze != null ? haze.Value : 0.55f;
        Shader.SetGlobalVector(HazeId, new Vector4(start, Mathf.Max(start + 64f, BlockReach), strength, 0f));
    }

    private void RefreshMask(int originX, int originZ)
    {
        maskDirty = false;
        maskOriginX = originX;
        maskOriginZ = originZ;
        System.Array.Clear(maskPixels, 0, maskPixels.Length);
        foreach (var entry in liveRanges)
        {
            int x = (int)(entry.Key >> 32) - originX, z = (int)entry.Key - originZ;
            if ((uint)x >= MaskSize || (uint)z >= MaskSize)
                continue;
            maskPixels[x + z * MaskSize] = new Color32(255,
                (byte)Mathf.Clamp(entry.Value.Low + 128, 0, 255),
                (byte)Mathf.Clamp(entry.Value.High + 128, 0, 255), 255);
        }
        liveMask.SetPixels32(maskPixels);
        liveMask.Apply(false, false);
        Shader.SetGlobalTexture(MaskId, liveMask);
        Shader.SetGlobalVector(MaskOriginId, new Vector4(originX, originZ, MaskSize, 1f));
        Shader.SetGlobalVector(HoleMinId, Vector4.zero);
    }

    private bool RingLoaded(int ccx, int ccz, int r)
    {
        if (r == 0)
            return liveColumns.Contains(ChunkArchive.Key(ccx, ccz));
        for (int d = -r; d <= r; d++)
        {
            if (!liveColumns.Contains(ChunkArchive.Key(ccx + d, ccz - r)) ||
                !liveColumns.Contains(ChunkArchive.Key(ccx + d, ccz + r)) ||
                !liveColumns.Contains(ChunkArchive.Key(ccx - r, ccz + d)) ||
                !liveColumns.Contains(ChunkArchive.Key(ccx + r, ccz + d)))
                return false;
        }
        return true;
    }

    private static Material TerrainMaterial()
    {
        foreach (var loader in Object.FindObjectsByType<ChunkLoader>())
        {
            var chunkRenderer = loader.GetComponent<Renderer>();
            if (chunkRenderer == null)
                continue;
            foreach (var candidate in chunkRenderer.sharedMaterials)
            {
                if (candidate != null && candidate.shader != null &&
                    candidate.shader.name == "BlockStoryMod/OpaqueTerrain" && candidate.mainTexture != null)
                    return candidate;
            }
        }
        foreach (var candidate in Resources.FindObjectsOfTypeAll<Material>())
        {
            if (candidate != null && candidate.shader != null &&
                candidate.shader.name == "BlockStoryMod/OpaqueTerrain" && candidate.mainTexture != null)
                return candidate;
        }
        return null;
    }

    // O far clip da camera fica como o jogo deixou: DLSS, bloom, agua e sombras
    // dependem dele e da precisao da profundidade. O horizonte cabe nele pelo
    // shader, que comprime a distancia ao longo do raio de visao (a posicao na
    // tela nao muda). So o culling usa um far estendido, pela cullingMatrix.
    private void FitDepth(Camera camera, Vector3 place)
    {
        if (farCamera != camera)
        {
            RestoreFarClip();
            farCamera = camera;
        }
        // Inicio da compressao: alem do terreno real mais distante (caixa dos
        // chunks carregados), para o horizonte nunca passar na frente dele.
        float start = 64f;
        if (liveBoundsValid)
        {
            for (int corner = 0; corner < 8; corner++)
            {
                var point = new Vector3(
                    (corner & 1) == 0 ? liveMin.x : liveMax.x,
                    (corner & 2) == 0 ? liveMin.y : liveMax.y,
                    (corner & 4) == 0 ? liveMin.z : liveMax.z);
                start = Mathf.Max(start, Vector3.Distance(point, place));
            }
        }
        start += 16f;
        // O bloom trata como ceu o que passa de 93% do far: o horizonte fica antes.
        float end = Mathf.Max(camera.farClipPlane * 0.9f, start + 32f);
        cullFar = BlockReach * 1.5f + 2048f;
        Shader.SetGlobalVector(SqueezeId, new Vector4(start, end, cullFar, 1f));
        if (!clipHooked)
        {
            Camera.onPreCull += ExtendCulling;
            clipHooked = true;
        }
    }

    private void ExtendCulling(Camera camera)
    {
        if (camera == null || camera != farCamera || reach <= 0f || paused)
            return;
        camera.cullingMatrix = Matrix4x4.Perspective(camera.fieldOfView, camera.aspect,
            camera.nearClipPlane, Mathf.Max(cullFar, camera.farClipPlane)) * camera.worldToCameraMatrix;
    }

    private void RestoreFarClip()
    {
        if (farCamera != null)
            farCamera.ResetCullingMatrix();
        farCamera = null;
        Shader.SetGlobalVector(SqueezeId, Vector4.zero);
    }

    // ---------------------------------------------------------------- horizonte nos raios

    // Estrutura de raios so com as secoes do horizonte: sombras e luz indireta que
    // escapam da cena proxima continuam nela (montanhas distantes fazem sombra), e o
    // proprio horizonte recebe sombra do sol por raio.
    private UnityEngine.Rendering.RayTracingAccelerationStructure farAccel;
    private bool farDirty;
    private bool farBuilt;
    private float nextFarBuild;
    private int farCount;
    private float holeStart;
    private static readonly int FarAccelId = Shader.PropertyToID("_BSFarAccel");
    private static readonly int FarParamsId = Shader.PropertyToID("_BSFarParams");
    private static readonly UnityEngine.Rendering.RayTracingSubMeshFlags[] FarFlags =
    {
        UnityEngine.Rendering.RayTracingSubMeshFlags.Enabled | UnityEngine.Rendering.RayTracingSubMeshFlags.ClosestHitOnly
    };

    public bool RaysWanted { get; set; }
    // So exposta montada e sem remocao pendente: uma estrutura com instancia
    // removida (malha destruida) e ainda nao reconstruida derruba a GPU.
    public UnityEngine.Rendering.RayTracingAccelerationStructure FarAccel =>
        RaysWanted && farAccel != null && farCount > 0 && farBuilt && !farStale ? farAccel : null;
    private bool farStale;
    public Vector4 FarParams { get; private set; }

    private void FarAdd(Section section)
    {
        if (farAccel == null)
            return;
        FarRemove(section);
        MeshRenderer renderer = section.Visible;
        // Niveis finos ficam quase todos sob o terreno real; so os grossos entram.
        if (renderer == null || section.Key.Level < 1)
            return;
        try
        {
            farAccel.AddInstance(renderer, FarFlags, false, false, 0xFF, 0u);
            section.InFar = true;
            farCount++;
            farDirty = true;
        }
        catch (System.Exception error)
        {
            report?.Invoke("Horizonte: secao fora dos raios (" + error.Message + ").");
        }
    }

    private void FarRemove(Section section)
    {
        if (farAccel == null || !section.InFar)
            return;
        MeshRenderer renderer = section.Any;
        if (renderer != null)
            farAccel.RemoveInstance(renderer);
        section.InFar = false;
        farCount = Mathf.Max(0, farCount - 1);
        farDirty = true;
        farStale = true;
    }

    private void UpdateFar()
    {
        if (!RaysWanted || !SystemInfo.supportsRayTracing)
        {
            FarParams = Vector4.zero;
            return;
        }
        if (farAccel == null)
        {
            farAccel = new UnityEngine.Rendering.RayTracingAccelerationStructure(
                new UnityEngine.Rendering.RayTracingAccelerationStructure.Settings(
                    UnityEngine.Rendering.RayTracingAccelerationStructure.ManagementMode.Manual,
                    UnityEngine.Rendering.RayTracingAccelerationStructure.RayTracingModeMask.Everything, -1));
            foreach (var section in sections.Values)
            {
                if (section.Ready)
                    FarAdd(section);
            }
            report?.Invoke("Horizonte nos raios: " + farCount + " secoes.");
        }
        // Reconstruir e caro: so acrescimos esperam ate 4 s; com remocao pendente a
        // estrutura sai de uso ja e e refeita em ate 0,5 s.
        float wait = farStale ? 0.5f : 4f;
        if (farDirty && farCount > 0 && Time.unscaledTime >= nextFarBuild - 4f + wait)
        {
            farAccel.Build();
            farDirty = false;
            farStale = false;
            farBuilt = true;
            nextFarBuild = Time.unscaledTime + 4f;
        }
        if (FarAccel == null)
        {
            FarParams = Vector4.zero;
            return;
        }
        // Raios comecam alem da area carregada: dentro dela o horizonte fica debaixo
        // do terreno real.
        float start = Mathf.Max(48f, holeStart * 0.9f);
        FarParams = new Vector4(farCount > 0 ? 1f : 0f, start, Mathf.Min(BlockReach * 1.2f + 512f, 8000f), 0f);
        if (farCount > 0)
        {
            Shader.SetGlobalRayTracingAccelerationStructure(FarAccelId, farAccel);
            Shader.SetGlobalVector(FarParamsId, FarParams);
        }
    }

    private static Transform ownerRoot;

    // Renderers do horizonte, para os sistemas que varrem a cena (raios, rebote).
    public static bool Owns(Renderer renderer)
    {
        return ownerRoot != null && renderer != null && renderer.transform.IsChildOf(ownerRoot);
    }

    private const int AtlasCount = 5;
    private static readonly int AtlasSTId = Shader.PropertyToID("_BSAtlasST");
    private static readonly int AtlasGridId = Shader.PropertyToID("_BSAtlasGrid");

    // Cada submesh do chunk (opaco, liquido, transparente, modelo, folhas) tem o seu
    // material e o seu atlas. O horizonte recebe os cinco e o shader escolhe pela face.
    private void BindAtlases()
    {
        Material[] slots = ChunkMaterials();
        var st = new Vector4[AtlasCount];
        var grid = new Vector4[AtlasCount];
        var sources = new Material[AtlasCount];
        for (int i = 0; i < AtlasCount; i++)
        {
            Material slot = slots != null && i < slots.Length ? slots[i] : null;
            if (slot == null || slot.mainTexture == null || !slot.HasProperty("_MainTex"))
                slot = sourceMaterial;
            sources[i] = slot;
            st[i] = new Vector4(slot.mainTextureScale.x, slot.mainTextureScale.y, slot.mainTextureOffset.x, slot.mainTextureOffset.y);
            if (i > 0)
                material.SetTexture("_BSAtlas" + i, slot.mainTexture);
        }
        material.SetVectorArray(AtlasSTId, st);
        try
        {
            BuildTileAverages(sources, grid);
        }
        catch (System.Exception error)
        {
            report?.Invoke("Horizonte: medias do atlas indisponiveis (" + error.Message + ").");
        }
        material.SetVectorArray(AtlasGridId, grid);
    }

    private static Material[] ChunkMaterials()
    {
        // O renderer do chunk recebe so os materiais que aquele chunk usa,
        // compactados; a lista completa, na ordem dos submeshes, e normalMaterials.
        var field = typeof(ChunkLoader).GetField("normalMaterials", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        foreach (var loader in Object.FindObjectsByType<ChunkLoader>())
        {
            if (loader == null)
                continue;
            if (field?.GetValue(loader) is Material[] full && full.Length >= AtlasCount && full[0] != null)
                return full;
        }
        foreach (var loader in Object.FindObjectsByType<ChunkLoader>())
        {
            var chunkRenderer = loader != null ? loader.GetComponent<Renderer>() : null;
            if (chunkRenderer == null)
                continue;
            Material[] materials = chunkRenderer.sharedMaterials;
            if (materials.Length >= AtlasCount && materials[0] != null && materials[0].shader != null &&
                materials[0].shader.name == "BlockStoryMod/OpaqueTerrain")
                return materials;
        }
        return null;
    }

    // Media de cada tile ponderada pelo alfa, para todos os atlas numa textura so
    // (um bloco de linhas por atlas). A media do mip mais grosso mistura os pixels
    // transparentes (folhas, vidro) e deixa tudo cinza de longe.
    private void BuildTileAverages(Material[] sources, Vector4[] grid)
    {
        var blocks = new Color32[AtlasCount][];
        var sizes = new Vector2Int[AtlasCount];
        int width = 1, height = 0;
        var done = new Dictionary<Texture, int>();
        for (int i = 0; i < AtlasCount; i++)
        {
            Texture atlas = sources[i].mainTexture;
            if (done.TryGetValue(atlas, out int same))
            {
                grid[i] = grid[same];
                continue;
            }
            blocks[i] = Averages(atlas, sources[i].mainTextureScale, sources[i].mainTextureOffset, out int cols, out int rows);
            if (blocks[i] == null)
                continue;
            done[atlas] = i;
            sizes[i] = new Vector2Int(cols, rows);
            grid[i] = new Vector4(cols, rows, height, 1f);
            width = Mathf.Max(width, cols);
            height += rows;
        }
        if (height == 0)
            return;
        var pixels = new Color32[width * height];
        for (int i = 0; i < AtlasCount; i++)
        {
            if (blocks[i] == null)
                continue;
            int offset = (int)grid[i].z;
            for (int r = 0; r < sizes[i].y; r++)
            for (int c = 0; c < sizes[i].x; c++)
                pixels[c + (offset + r) * width] = blocks[i][c + r * sizes[i].x];
        }
        if (tileAverages != null)
            Object.Destroy(tileAverages);
        tileAverages = new Texture2D(width, height, TextureFormat.RGBA32, false)
        {
            name = "Horizonte medias dos atlas",
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
        tileAverages.SetPixels32(pixels);
        tileAverages.Apply(false, true);
        material.SetTexture(TileAverageId, tileAverages);
        material.SetVector(TileGridId, new Vector4(width, height, 1f, 0f));
        report?.Invoke("Horizonte: cores medias de " + done.Count + " atlas (" + height + " linhas de tiles).");
    }

    private static Color32[] Averages(Texture atlas, Vector2 scale, Vector2 offset, out int cols, out int rows)
    {
        cols = rows = 0;
        if (atlas == null || scale.x <= 0f || scale.y <= 0f)
            return null;
        int width = atlas.width, height = atlas.height;
        cols = Mathf.Max(1, Mathf.RoundToInt(1f / scale.x));
        rows = Mathf.Max(1, Mathf.RoundToInt(1f / scale.y));
        var target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
        var previous = RenderTexture.active;
        Graphics.Blit(atlas, target);
        RenderTexture.active = target;
        var read = new Texture2D(width, height, TextureFormat.RGBA32, false);
        read.ReadPixels(new Rect(0, 0, width, height), 0, 0);
        read.Apply(false);
        RenderTexture.active = previous;
        RenderTexture.ReleaseTemporary(target);
        Color32[] pixels = read.GetPixels32();
        Object.Destroy(read);

        var averages = new Color32[cols * rows];
        int tileW = Mathf.Max(1, Mathf.RoundToInt(scale.x * width));
        int tileH = Mathf.Max(1, Mathf.RoundToInt(scale.y * height));
        for (int c = 0; c < cols; c++)
        for (int r = 0; r < rows; r++)
        {
            int x0 = Mathf.RoundToInt((c * scale.x + offset.x) * width);
            int y0 = Mathf.RoundToInt((r * scale.y + offset.y) * height);
            double sr = 0, sg = 0, sb = 0, sa = 0, pr = 0, pg = 0, pb = 0;
            int count = 0;
            for (int y = y0; y < y0 + tileH && y < height; y++)
            for (int x = x0; x < x0 + tileW && x < width; x++)
            {
                if (x < 0 || y < 0)
                    continue;
                Color32 p = pixels[x + y * width];
                double a = p.a / 255.0;
                sr += p.r * a;
                sg += p.g * a;
                sb += p.b * a;
                sa += a;
                pr += p.r;
                pg += p.g;
                pb += p.b;
                count++;
            }
            if (count == 0)
                continue;
            averages[c + r * cols] = sa > 0.01
                ? new Color32((byte)(sr / sa), (byte)(sg / sa), (byte)(sb / sa), (byte)(255 * sa / count))
                : new Color32((byte)(pr / count), (byte)(pg / count), (byte)(pb / count), 0);
        }
        return averages;
    }

    // ---------------------------------------------------------------- menu do jogo

    public void InstallMenu(GameObject receiver)
    {
        if (receiver == null || Time.unscaledTime < nextMenuScan)
            return;
        nextMenuScan = Time.unscaledTime + 0.75f;
        RemoveOldChoices();
        Transform page = InGameGraphics();
        if (page == null || AlreadyInstalled(page))
            return;
        InstallSlider(page, Anchor(page), receiver);
    }

    private static Transform InGameGraphics()
    {
        var inventoryType = System.Type.GetType("Inventory, Assembly-CSharp");
        if (inventoryType == null)
            return null;
        var cameraField = inventoryType.GetField("settingsCamera",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (cameraField == null)
            return null;
        var world = DayTimeManager.instance;
        if (world == null)
            return null;
        foreach (var inventory in Resources.FindObjectsOfTypeAll(inventoryType))
        {
            if (!(inventory is Component host) || host.gameObject.scene != world.gameObject.scene)
                continue;
            if (cameraField.GetValue(inventory) is Camera camera && camera != null)
            {
                foreach (var transform in camera.GetComponentsInChildren<Transform>(true))
                {
                    if (transform.name == "Slider - Terrain Quality" || transform.name == "Slider Terrain Quality" ||
                        transform.name == "Slider - Sky Quality" || transform.name == "Slider Sky Quality")
                        return transform.parent;
                }
            }
        }
        return null;
    }

    private static Transform Anchor(Transform content)
    {
        Transform fallback = content.childCount > 0 ? content.GetChild(0) : content;
        float lowest = float.MaxValue;
        foreach (Transform child in content)
        {
            if (child.localPosition.y < lowest)
            {
                lowest = child.localPosition.y;
                fallback = child;
            }
        }
        return fallback;
    }

    private bool InstallSlider(Transform content, Transform dlss, GameObject receiver)
    {
        FloatPreference template = null;
        foreach (var preference in Resources.FindObjectsOfTypeAll<FloatPreference>())
        {
            if (preference == null || preference.slider == null || !preference.gameObject.scene.IsValid())
                continue;
            if (preference.gameObject.name.IndexOf("Terrain", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                template = preference;
                break;
            }
            if (template == null)
                template = preference;
        }
        if (template == null)
            return false;
        float gap = 48f;
        foreach (Transform child in content)
        {
            if (child.name == "DLSS titulo")
                gap = Mathf.Max(24f, child.localPosition.y - dlss.localPosition.y);
        }
        var cloneObject = Object.Instantiate(template.gameObject, content);
        cloneObject.name = "Horizonte";
        cloneObject.transform.localPosition = dlss.localPosition + new Vector3(0f, -gap * 2f, 0f);
        var panel = content.GetComponentInParent<UIPanel>();
        if (panel != null)
        {
            Vector4 clip = panel.clipRange;
            clip.y -= gap;
            clip.w += gap * 2f;
            panel.clipRange = clip;
        }
        var preferenceClone = cloneObject.GetComponent<FloatPreference>();
        var slider = cloneObject.GetComponent<UISlider>();
        preferenceClone.min = 0f;
        preferenceClone.max = MaxReach;
        preferenceClone.DefaultValue = reach;
        preferenceClone.Key = "BSHorizonDistance";
        preferenceClone.functionName = "HorizonDistance";
        preferenceClone.eventReceiver = receiver;
        preferenceClone.translate = false;
        preferenceClone.sliderlabel = "Horizonte";
        var format = typeof(FloatPreference).GetField("translatedLabel",
            BindingFlags.Instance | BindingFlags.NonPublic);
        if (format != null)
            format.SetValue(preferenceClone, "Horizonte: {0:0}");
        if (slider != null)
        {
            slider.numberOfSteps = 0;
            slider.functionName = string.Empty;
            slider.sliderValue = Mathf.Clamp01(reach / MaxReach);
        }
        if (preferenceClone.label != null)
            preferenceClone.label.text = "Horizonte: " + reach.ToString("0") + " chunks";
        cloneObject.SetActive(true);
        var scroll = content.GetComponentInParent<UIDraggablePanel>();
        if (scroll != null)
            scroll.UpdateScrollbars(true);
        report?.Invoke("Horizonte entrou nos gráficos dentro do jogo, distância até 10000.");
        return true;
    }

    private static void RemoveOldChoices()
    {
        var doomed = new List<GameObject>();
        Transform inGame = InGameGraphics();
        foreach (var preference in Resources.FindObjectsOfTypeAll<FloatPreference>())
        {
            if (preference == null || preference.gameObject.name != "Horizonte")
                continue;
            if (inGame == null || preference.transform.parent != inGame)
                doomed.Add(preference.gameObject);
        }
        foreach (var radios in Resources.FindObjectsOfTypeAll<UIRadios>())
        {
            if (radios != null && radios.gameObject.name == "Horizonte")
                doomed.Add(radios.gameObject);
        }
        foreach (var label in Resources.FindObjectsOfTypeAll<UILabel>())
        {
            if (label != null && label.gameObject.name == "Horizonte titulo")
                doomed.Add(label.gameObject);
        }
        for (int i = 0; i < doomed.Count; i++)
        {
            if (doomed[i] != null)
                Object.DestroyImmediate(doomed[i]);
        }
    }

    private static bool AlreadyInstalled(Transform content)
    {
        for (int i = 0; i < content.childCount; i++)
        {
            var preference = content.GetChild(i).GetComponent<FloatPreference>();
            if (content.GetChild(i).name == "Horizonte" && preference != null && preference.functionName == "HorizonDistance")
                return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- tipos

    private readonly struct SectionKey : System.IEquatable<SectionKey>
    {
        public readonly int Level, X, Z, Band;

        public SectionKey(int level, int x, int z, int band)
        {
            Level = level;
            X = x;
            Z = z;
            Band = band;
        }

        public bool Equals(SectionKey other) => Level == other.Level && X == other.X && Z == other.Z && Band == other.Band;
        public override bool Equals(object obj) => obj is SectionKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                return (X * 73856093) ^ (Z * 19349663) ^ (Level * 83492791) ^ (Band * 2654435761u).GetHashCode();
            }
        }

        public override string ToString() => "C" + Band + " L" + Level + " " + X + "," + Z;
    }

    private sealed class Section
    {
        public readonly SectionKey Key;
        public volatile bool Wanted = true;
        public bool Ready;
        public int Pending;
        public int Version;
        public long Bytes;   // memoria da malha mostrada
        private GameObject view;
        private Mesh mesh;

        public Section(SectionKey key)
        {
            Key = key;
        }

        public void Show(HorizonMeshData data, Transform parent, Material material, int layer)
        {
            if (data == null)
            {
                if (view != null)
                    view.SetActive(false);
                if (mesh != null)
                    Object.Destroy(mesh);
                mesh = null;
                Bytes = 0;
                return;
            }
            if (view == null)
            {
                int cell = 1 << Key.Level;
                view = new GameObject("Horizonte " + Key);
                view.layer = layer;
                view.transform.SetParent(parent, false);
                view.transform.localPosition = new Vector3((float)((long)Key.X * Span0 * cell), 0f, (float)((long)Key.Z * Span0 * cell));
                view.AddComponent<MeshFilter>();
                var renderer = view.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = material;
                // On: so para entrar na profundidade da camera (nuvens). O passe de
                // sombra do Horizon.shader se descarta nos mapas de sombra do sol.
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                renderer.receiveShadows = false;
                renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                renderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
                renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
                // Entra so na estrutura propria do horizonte (o MeshAccel o exclui).
                renderer.rayTracingMode = UnityEngine.Experimental.Rendering.RayTracingMode.Static;
            }
            // Malha nova a cada troca: a anterior foi enviada sem copia na CPU e
            // nao aceita escrita.
            if (mesh != null)
                Object.Destroy(mesh);
            mesh = new Mesh { name = "Horizonte " + Key };
            mesh.indexFormat = data.Vertices.Length > 65535
                ? UnityEngine.Rendering.IndexFormat.UInt32
                : UnityEngine.Rendering.IndexFormat.UInt16;
            mesh.SetVertices(data.Vertices);
            mesh.SetUVs(0, data.Tiles);
            mesh.SetColors(data.Colors);
            mesh.SetIndices(data.Indices, MeshTopology.Triangles, 0, false);
            float width = Span0 << Key.Level;
            mesh.bounds = new Bounds(
                new Vector3(width * 0.5f, (data.MinY + data.MaxY) * 0.5f, width * 0.5f),
                new Vector3(width, Mathf.Max(1f, data.MaxY - data.MinY), width));
            // So a GPU guarda a malha: com ~500 secoes isso poupa centenas de MB.
            mesh.UploadMeshData(true);
            Bytes = (long)data.Vertices.Length * 24 + (long)data.Indices.Length * (data.Vertices.Length > 65535 ? 4 : 2);
            view.GetComponent<MeshFilter>().sharedMesh = mesh;
            view.SetActive(true);
        }

        public bool InFar;

        // Renderer visivel (com malha) para a estrutura de raios do horizonte.
        public MeshRenderer Visible => view != null && view.activeSelf && mesh != null ? view.GetComponent<MeshRenderer>() : null;
        public MeshRenderer Any => view != null ? view.GetComponent<MeshRenderer>() : null;

        public void Destroy()
        {
            Wanted = false;
            Bytes = 0;
            if (mesh != null)
                Object.Destroy(mesh);
            if (view != null)
                Object.Destroy(view);
            mesh = null;
            view = null;
        }
    }

    private struct Job
    {
        public Section Section;
        public int Version;
        public bool Urgent;
    }

    private struct Result
    {
        public Section Section;
        public int Version;
        public int Token;
        public bool Dropped;
        public bool Failed;
        public HorizonMeshData Mesh;
    }
}

