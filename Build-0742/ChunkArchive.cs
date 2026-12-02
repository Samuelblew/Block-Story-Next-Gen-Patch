using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using Blocksters.Terrain.chunk;

// Indice dos chunks salvos do mundo. O arquivo .chunk guarda so a diferenca em
// relacao ao gerador: blocos Unknown significam "use o terreno gerado" e None com
// data 0 e ar escavado pelo jogador. O horizonte aplica essas edicoes por cima da
// amostra do gerador, coluna a coluna, sem descomprimir 32x32x32 blocos.
internal sealed class ChunkArchive
{
    private static readonly Regex ChunkName = new Regex(@"^(-?\d+)_(-?\d+)_(-?\d+)$", RegexOptions.Compiled);
    private const int MaxLoadedColumns = 6144;

    private readonly object gate = new object();
    // Coluna de chunks (cx, cz) -> fatias salvas em varias alturas.
    private readonly Dictionary<long, List<Slice>> catalog = new Dictionary<long, List<Slice>>();
    // Regiao 16x16 de colunas -> colunas com arquivo, para carimbos rapidos.
    private readonly Dictionary<long, List<long>> regions = new Dictionary<long, List<long>>();
    private readonly Dictionary<long, ColumnEdits> loaded = new Dictionary<long, ColumnEdits>();
    private readonly Queue<string> changedPaths = new Queue<string>();
    private FileSystemWatcher watcher;
    private Thread scanner;
    private volatile bool scanning;
    private volatile int generation;

    public string Folder { get; private set; }
    public bool Ready => !scanning && Folder != null;

    public int SavedChunks
    {
        get
        {
            lock (gate)
            {
                int count = 0;
                foreach (var list in catalog.Values)
                    count += list.Count;
                return count;
            }
        }
    }

    public void Open(string folder)
    {
        if (folder == Folder)
            return;
        Close();
        Folder = folder;
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            return;
        int token = ++generation;
        scanning = true;
        scanner = new Thread(() => Scan(folder, token))
        {
            IsBackground = true,
            Name = "Horizonte catalogo",
            Priority = ThreadPriority.BelowNormal
        };
        scanner.Start();
        try
        {
            watcher = new FileSystemWatcher(folder, "*.chunk")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Changed += (_, e) => Enqueue(e.FullPath);
            watcher.Created += (_, e) => Enqueue(e.FullPath);
            watcher.Renamed += (_, e) => Enqueue(e.FullPath);
            watcher.EnableRaisingEvents = true;
        }
        catch (System.Exception)
        {
            // Sem watcher o horizonte so ve edicoes ao reabrir o mundo.
            watcher = null;
        }
    }

    public void Close()
    {
        generation++;
        if (watcher != null)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch (System.Exception)
            {
            }
            watcher = null;
        }
        lock (gate)
        {
            catalog.Clear();
            regions.Clear();
            loaded.Clear();
            changedPaths.Clear();
        }
        Folder = null;
        scanning = false;
    }

    private void Enqueue(string path)
    {
        lock (gate)
            changedPaths.Enqueue(path);
    }

    private void Scan(string folder, int token)
    {
        try
        {
            foreach (string path in Directory.EnumerateFiles(folder, "*.chunk", SearchOption.AllDirectories))
            {
                if (token != generation)
                    return;
                if (!Parse(path, out int cx, out int cy, out int cz))
                    continue;
                long stamp = SafeStamp(path);
                lock (gate)
                    Store(cx, cy, cz, path, stamp);
            }
        }
        catch (System.Exception)
        {
        }
        finally
        {
            if (token == generation)
                scanning = false;
        }
    }

    private static bool Parse(string path, out int cx, out int cy, out int cz)
    {
        cx = cy = cz = 0;
        Match match = ChunkName.Match(Path.GetFileNameWithoutExtension(path));
        if (!match.Success)
            return false;
        return int.TryParse(match.Groups[1].Value, out cx) &&
               int.TryParse(match.Groups[2].Value, out cy) &&
               int.TryParse(match.Groups[3].Value, out cz);
    }

    private static long SafeStamp(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path).Ticks;
        }
        catch (System.Exception)
        {
            return 0;
        }
    }

    // Chamar com gate travado.
    private void Store(int cx, int cy, int cz, string path, long stamp)
    {
        long key = Key(cx, cz);
        if (!catalog.TryGetValue(key, out var slices))
        {
            slices = new List<Slice>(2);
            catalog[key] = slices;
            long region = Key(cx >> 4, cz >> 4);
            if (!regions.TryGetValue(region, out var columns))
            {
                columns = new List<long>();
                regions[region] = columns;
            }
            columns.Add(key);
        }
        for (int i = 0; i < slices.Count; i++)
        {
            if (slices[i].Cy == cy)
            {
                slices[i] = new Slice { Cy = cy, Path = path, Stamp = stamp };
                return;
            }
        }
        slices.Add(new Slice { Cy = cy, Path = path, Stamp = stamp });
    }

    // Thread principal: processa arquivos regravados pelo jogo e devolve as
    // colunas de chunk (cx, cz) que mudaram.
    public void DrainChanges(List<long> changedColumns)
    {
        changedColumns.Clear();
        lock (gate)
        {
            while (changedPaths.Count > 0)
            {
                string path = changedPaths.Dequeue();
                if (!Parse(path, out int cx, out int cy, out int cz))
                    continue;
                Store(cx, cy, cz, path, SafeStamp(path));
                long key = Key(cx, cz);
                loaded.Remove(key);
                if (!changedColumns.Contains(key))
                    changedColumns.Add(key);
            }
        }
    }

    public bool HasColumn(int cx, int cz)
    {
        lock (gate)
            return catalog.ContainsKey(Key(cx, cz));
    }

    // Carimbo das edicoes dentro de um retangulo de colunas de chunk (inclusive).
    // Muda quando qualquer arquivo dentro da area e regravado.
    public long Stamp(int minCx, int minCz, int maxCx, int maxCz)
    {
        long hash = 0;
        lock (gate)
        {
            int minRx = minCx >> 4, minRz = minCz >> 4, maxRx = maxCx >> 4, maxRz = maxCz >> 4;
            long area = (long)(maxRx - minRx + 1) * (maxRz - minRz + 1);
            if (area <= regions.Count)
            {
                for (int rx = minRx; rx <= maxRx; rx++)
                for (int rz = minRz; rz <= maxRz; rz++)
                {
                    if (regions.TryGetValue(Key(rx, rz), out var columns))
                        hash ^= StampColumns(columns, minCx, minCz, maxCx, maxCz);
                }
            }
            else
            {
                foreach (var entry in regions)
                {
                    int rx = (int)(entry.Key >> 32), rz = (int)entry.Key;
                    if (rx < minRx || rx > maxRx || rz < minRz || rz > maxRz)
                        continue;
                    hash ^= StampColumns(entry.Value, minCx, minCz, maxCx, maxCz);
                }
            }
        }
        return hash;
    }

    private long StampColumns(List<long> columns, int minCx, int minCz, int maxCx, int maxCz)
    {
        long hash = 0;
        for (int i = 0; i < columns.Count; i++)
        {
            long key = columns[i];
            int cx = (int)(key >> 32), cz = (int)key;
            if (cx < minCx || cx > maxCx || cz < minCz || cz > maxCz)
                continue;
            var slices = catalog[key];
            for (int s = 0; s < slices.Count; s++)
                hash ^= Mix(key * 31 + slices[s].Cy, slices[s].Stamp);
        }
        return hash;
    }

    private static long Mix(long a, long b)
    {
        unchecked
        {
            ulong x = (ulong)a * 0x9E3779B97F4A7C15UL ^ (ulong)b;
            x ^= x >> 31;
            x *= 0xBF58476D1CE4E5B9UL;
            x ^= x >> 29;
            return (long)x;
        }
    }

    // Threads de trabalho: edicoes de uma coluna de chunks, lidas sob demanda.
    public ColumnEdits Column(int cx, int cz)
    {
        long key = Key(cx, cz);
        Slice[] slices;
        lock (gate)
        {
            if (loaded.TryGetValue(key, out var cached))
                return cached;
            if (!catalog.TryGetValue(key, out var list))
                return null;
            slices = list.ToArray();
        }
        var edits = new ColumnEdits();
        var parts = new List<ColumnEdits.Part>(slices.Length);
        for (int i = 0; i < slices.Length; i++)
        {
            if (Read(slices[i].Path, out var part))
            {
                part.Y0 = slices[i].Cy << 5;
                parts.Add(part);
            }
        }
        parts.Sort((a, b) => a.Y0.CompareTo(b.Y0));
        edits.Parts = parts.ToArray();
        lock (gate)
        {
            if (loaded.Count >= MaxLoadedColumns)
                loaded.Clear();
            loaded[key] = edits;
        }
        return edits;
    }

    private static bool Read(string path, out ColumnEdits.Part part)
    {
        part = null;
        try
        {
            ChunkPersistence data;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new BinaryReader(stream))
                data = ChunkPersistence.Deserialize(reader);
            if (data == null || data.IsEmpty())
                return false;
            // Reagrupa em corridas: a ordem do iterador e y + z*32 + x*1024.
            var iterator = data.iterator();
            var blocks = new List<Block>(64);
            var ends = new List<ushort>(64);
            Block current = iterator.next();
            for (int index = 1; index < 32768; index++)
            {
                Block next = iterator.next();
                if (next.id == current.id && next.data == current.data && next.paint == current.paint)
                    continue;
                blocks.Add(current);
                ends.Add((ushort)index);
                current = next;
            }
            blocks.Add(current);
            ends.Add(32768);
            part = new ColumnEdits.Part { Blocks = blocks.ToArray(), Ends = ends.ToArray() };
            return true;
        }
        catch (System.Exception)
        {
            return false;
        }
    }

    public static long Key(int x, int z)
    {
        return ((long)x << 32) | (uint)z;
    }

    private struct Slice
    {
        public int Cy;
        public string Path;
        public long Stamp;
    }
}

internal sealed class ColumnEdits
{
    internal sealed class Part
    {
        public int Y0;
        public Block[] Blocks;
        // Fim exclusivo de cada corrida; a ultima termina em 32768.
        public ushort[] Ends;

        public Block At(int index)
        {
            int lo = 0, hi = Ends.Length - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (index < Ends[mid])
                    hi = mid;
                else
                    lo = mid + 1;
            }
            return Blocks[lo];
        }
    }

    public Part[] Parts;

    // Bloco editado em (lx, y, lz) da coluna, ou false se o jogo usa o gerado.
    public bool TryGet(int lx, int y, int lz, out Block block)
    {
        block = default;
        var parts = Parts;
        for (int i = 0; i < parts.Length; i++)
        {
            int ly = y - parts[i].Y0;
            if ((uint)ly >= 32u)
                continue;
            block = parts[i].At(ly + (lz << 5) + (lx << 10));
            return block.id != BlockTypes.Unknown.id;
        }
        return false;
    }

    // Maior y editado com um bloco que nao e ar, ou int.MinValue.
    // Mais alto bloco colocado com y em [low, high).
    public int HighestPlaced(int lx, int lz, int low, int high)
    {
        var parts = Parts;
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            int y0 = parts[i].Y0;
            if (y0 >= high || y0 + 32 <= low)
                continue;
            for (int ly = 31; ly >= 0; ly--)
            {
                int y = y0 + ly;
                if (y >= high || y < low)
                    continue;
                Block block = parts[i].At(ly + (lz << 5) + (lx << 10));
                if (block.id == BlockTypes.Unknown.id)
                    continue;
                BlockType type = block.type;
                if (type != null && !type.air && type.visible)
                    return y;
            }
        }
        return int.MinValue;
    }

    public int HighestPlaced(int lx, int lz)
    {
        var parts = Parts;
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            for (int ly = 31; ly >= 0; ly--)
            {
                Block block = parts[i].At(ly + (lz << 5) + (lx << 10));
                if (block.id == BlockTypes.Unknown.id)
                    continue;
                BlockType type = block.type;
                if (type != null && !type.air && type.visible)
                    return parts[i].Y0 + ly;
            }
        }
        return int.MinValue;
    }
}
