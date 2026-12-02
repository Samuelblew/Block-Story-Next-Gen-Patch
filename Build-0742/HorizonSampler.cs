using Blocksters.Terrain;
using Blocksters.Terrain.chunk;
using Blocksters.Terrain.generator;
using UnityEngine;

// Uma coluna do horizonte tem ate dois trechos solidos, como as faixas verticais
// do Distant Horizons: o chao (ate Ground) e, separado por ar, um trecho de cima
// [Bottom, Top] (copa de arvore, telhado, saliencia). Sem vao (Gap), e um trecho
// so ate Top. Assim uma copa nao vira um cilindro macico ate o chao.
internal struct HorizonColumn
{
    public const byte Present = 1;
    public const byte Water = 2;       // topo de agua (sem vao)
    public const byte Canopy = 4;
    public const byte Structure = 8;
    public const byte Gap = 16;        // ha trecho de cima separado do chao
    public const byte GroundWater = 32; // com vao: o chao e agua
    public const byte Floating = 64;   // chao com fundo (ilha das camadas de cima): solido em [Floor, GroundTop]

    public short Top;
    public short Floor;
    public short Bottom;
    public short Ground;
    public short Texture;
    public short SideTexture;
    public short GroundTexture;
    public short GroundSide;
    public byte Hue;
    public byte SideHue;
    public byte GroundHue;
    public byte GroundSideHue;
    // Lado da parede do chao abaixo do primeiro bloco: um paredao de pedra com grama
    // no topo mostra pedra, nao o lado da grama na altura toda.
    public short UnderSide;
    public byte UnderSideHue;
    public byte Flags;
    // Luz do ar acima da coluna, como o terreno real recebe do bloco em frente a
    // face: R, G, B e ceu (S), 4 bits cada (R << 12 | G << 8 | B << 4 | S). O ar
    // de cada camada tem a sua: terra ceu 15, espaco-1/2 ceu 4 (lua), hades sem
    // ceu e luz vermelha, espaco-3/4 colorida.
    public ushort Light;
    // Agua no topo (sem vao): profundidade ate o fundo (1..MaxWaterDepth, 0 =
    // desconhecida) e o bloco do fundo, para o shader fazer a mesma refracao da
    // agua perto (fundo atenuado pela espessura), como o DH translucido do Bliss.
    public byte WaterDepth;
    public short SeabedTexture;
    public byte SeabedHue;

    public const int MaxWaterDepth = 40;
    public const ushort OpenSky = 15;
    public bool WaterTop => (Flags & Water) != 0 && (Flags & Gap) == 0;

    public static ushort PackLight(BlockLight light) =>
        (ushort)(((light.R & 15) << 12) | ((light.G & 15) << 8) | ((light.B & 15) << 4) | (light.S & 15));

    public bool Has => (Flags & Present) != 0;
    public bool Split => (Flags & Gap) != 0;
    public bool Floats => (Flags & Floating) != 0;
    // Topo do trecho de baixo (o proprio topo quando nao ha vao).
    public int GroundTop => Split ? Ground : Top;
}

// Uma instancia por thread de trabalho. Amostra a superficie de uma coluna como
// o generate() do jogo a faria: terreno do gerador, estruturas por cima e as
// edicoes salvas do jogador por cima de tudo.
internal sealed class HorizonSampler
{
    private const byte KindUnknown = 0;
    private const byte KindEmpty = 1;
    private const byte KindGround = 2;
    private const byte KindLiquid = 3;
    private const byte KindTrunk = 4;
    private const byte KindLeaves = 5;
    // Planta submersa: a busca atravessa, mas ela nunca vira o topo.
    private const byte KindSubmerged = 6;

    // A partir deste nivel (celula de 8+ blocos) a coluna amostrada no centro da
    // celula raramente acerta uma arvore; a copa vem da grade de arvores.
    private const int TreeAsCanopyLevel = 3;
    // Estruturas comuns somem dentro de celulas maiores que 16 blocos; a vila
    // continua visivel ate bem longe.
    private const int StructureLevel = 4;
    private const int TownLevel = 7;
    // V2: montar as estruturas de cada coluna de chunk so compensa ate celulas de
    // 4 blocos; alem disso cada amostra cai num chunk diferente.
    private const int LayeredExactLevel = 2;
    private const int FineHeadroom = 6;
    private const int ClimbLimit = 640;
    private const int DescentLimit = 320;

    private static readonly byte[] Kinds = new byte[65536];
    private static readonly Block Air = new Block(BlockTypes.None);

    private readonly IChunkGenerator generator;
    private readonly ChunkArchive archive;
    private readonly HorizonStructures structures;
    private readonly HeightMap trees;
    private long cachedColumn = long.MinValue;
    private ColumnEdits cachedEdits;

    private delegate Block GetBlockFn(int x, int y, int z, SurfaceArea area, TreeProperties tree, TreeProperties secondTree);
    private readonly GetBlockFn getBlock;
    private readonly bool fast;
    private int contextX = int.MinValue, contextZ = int.MinValue;
    private SurfaceArea area;
    private TreeProperties tree, secondTree;
    private readonly TreeProperties[,] treeGrid = new TreeProperties[3, 3];
    private readonly TreeProperties[,] secondGrid = new TreeProperties[3, 3];
    private readonly System.Collections.Generic.Dictionary<long, TreeProperties> firstLayer = new System.Collections.Generic.Dictionary<long, TreeProperties>();
    private readonly System.Collections.Generic.Dictionary<long, TreeProperties> secondLayer = new System.Collections.Generic.Dictionary<long, TreeProperties>();

    public HorizonSampler(IChunkGenerator generator, ChunkArchive archive)
    {
        this.generator = generator;
        this.archive = archive;
        structures = new HorizonStructures(generator, block => Solid(Kind(block), false));
        trees = structures.HeightMap;
        var method = generator.GetType().GetMethod("GetBlock",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
            null, new[] { typeof(int), typeof(int), typeof(int), typeof(SurfaceArea), typeof(TreeProperties), typeof(TreeProperties) }, null);
        if (method != null && trees != null && method.ReturnType == typeof(Block))
        {
            try
            {
                getBlock = (GetBlockFn)System.Delegate.CreateDelegate(typeof(GetBlockFn), generator, method);
            }
            catch (System.Exception)
            {
                getBlock = null;
            }
        }
        fast = getBlock != null;
        // V2: superficie = litosfera. As camadas de cima (estratosfera, espaco) e as
        // ilhas flutuantes da litosfera (h + 20 a 190) ficam para depois.
        surfaceMap = structures.SurfaceMap;
        surfaceGround = structures.SurfaceGround;
        layered = !fast && surfaceMap != null && surfaceGround != null;
    }

    private readonly IMapGenerator surfaceMap;
    private readonly IGroundGenerator surfaceGround;
    private readonly bool layered;
    private SurfaceProperties surface;

    public bool Layered => layered;

    public bool HasStructures => structures.Available;
    public bool HasTrees => trees != null;
    public bool Fast => fast;

    public void ForgetEdits()
    {
        cachedColumn = long.MinValue;
        cachedEdits = null;
        contextX = contextZ = int.MinValue;
        firstLayer.Clear();
        secondLayer.Clear();
    }

    private ColumnEdits EditsAt(int x, int z)
    {
        long key = ChunkArchive.Key(x >> 5, z >> 5);
        if (key != cachedColumn)
        {
            cachedColumn = key;
            cachedEdits = archive.Column(x >> 5, z >> 5);
        }
        return cachedEdits;
    }

    public HorizonColumn Sample(int x, int z, int level)
    {
        bool canopyMode = level >= TreeAsCanopyLevel;
        if (!Probe(x, z, canopyMode, level, out int y, out Block block))
            return default;

        var column = new HorizonColumn { Top = Clamp(y), Flags = HorizonColumn.Present, Light = HorizonColumn.OpenSky };
        byte kind = Kind(block);
        if (kind == KindLeaves && !canopyMode &&
            Underside(x, z, y, out int under, out int groundY, out Block groundBlock))
        {
            // Copa com ar embaixo: chao primeiro, copa como trecho de cima.
            column.Top = Clamp(groundY);
            if (IsWater(groundBlock))
                column.Flags |= HorizonColumn.Water;
            Paint(groundBlock, ref column);
            column.Light = WithGlow(column.Light, groundBlock);
            Subsurface(x, z, groundY, ref column);
            Raise(ref column, y, under, block, HorizonColumn.Canopy);
        }
        else
        {
            // So a agua comum usa o modelo de agua; lava, acido e pantano sao
            // blocos do material transparente, com textura propria (e brilho).
            bool water = IsWater(block);
            if (water)
                column.Flags |= HorizonColumn.Water;
            else if (kind == KindLeaves)
                column.Flags |= HorizonColumn.Canopy;
            Paint(block, ref column);
            column.Light = WithGlow(column.Light, block);
            Subsurface(x, z, y, ref column);
            if (water)
                Seabed(x, z, y, ref column);
        }

        if (layered)
        {
            // V2: arvores e construcoes sao estruturas. Perto, exatas; longe, pela
            // decisao do jogo e o perfil de cada estrutura.
            if (level <= LayeredExactLevel)
                PlaceStructure(x, z, ref column);
            else
                DistantStructures(x, z, level, ref column);
        }
        else
        {
            if (canopyMode)
                Forest(x, z, level, ref column);
            if (level <= StructureLevel || (level <= TownLevel && structures.NearTown(x, z)))
                PlaceStructure(x, z, ref column);
        }

        if (column.Texture < 0)
            return default;
        return column;
    }

    // Topo da coluna com as edicoes: o y solido mais alto, com ar logo acima.
    // O terreno do jogo e uma densidade: (h - y) * 0.05 limitado a +-0.7, mais um
    // ruido 3D pesado pela rugosidade. Onde o ruido nao vence o limite, nada fica
    // mais que ~14 blocos acima de h; em terreno rugoso ha planaltos e saliencias
    // ate a camada do ceu (h + 300). A busca desce de um teto calculado assim.
    private bool Probe(int x, int z, bool canopyMode, int level, out int y, out Block block)
    {
        ColumnEdits edits = EditsAt(x, z);
        int lx = x & 31, lz = z & 31;
        bool fine = level < TreeAsCanopyLevel;
        Prepare(x, z, !canopyMode);
        float h;
        int ceiling, floor, step, sky;
        if (layered)
        {
            // V2: relevo exato por heightmap. Abaixo de height e chao, em height a
            // decoracao, ate waterHeight agua. Acima de height + 20 so ilhas do ceu.
            h = surface.height;
            ceiling = Mathf.Max(surface.height, surface.waterHeight) + 1;
            floor = surface.height - 96;
            step = 1;
            sky = surface.height + 19;
        }
        else
        {
            h = fast ? area.height : generator.GetTerrainHeight(x, z);
            ceiling = Ceiling(h, canopyMode);
            floor = Mathf.FloorToInt(h) - DescentLimit;
            step = fine ? 2 : level < 5 ? 4 : 8;
            // Acima de h + 300 comeca a camada do ceu; so edicoes do jogador passam dali.
            sky = Mathf.FloorToInt(h + 300f);
        }
        y = ceiling;
        if (edits != null)
        {
            // V2: so as edicoes da propria litosfera (construcao no ceu e outra camada).
            int placed = layered ? edits.HighestPlaced(lx, lz, int.MinValue, LitosphereTop) : edits.HighestPlaced(lx, lz);
            if (placed > y)
                y = placed;
        }
        block = At(edits, x, y, z, lx, lz);
        if (Solid(Kind(block), canopyMode))
        {
            // Ja solido no teto: edicao alta ou terreno fora do previsto.
            Climb(edits, x, z, lx, lz, canopyMode, Mathf.Max(sky, y), ref y, ref block);
        }
        else
        {
            bool found = false;
            while (y > floor)
            {
                y -= step;
                block = At(edits, x, y, z, lx, lz);
                if (Solid(Kind(block), canopyMode))
                {
                    found = true;
                    break;
                }
            }
            if (!found)
                return false;
            // O topo esta entre y e y + step - 1.
            for (int k = 1; k < step; k++)
            {
                Block above = At(edits, x, y + 1, z, lx, lz);
                if (!Solid(Kind(above), canopyMode))
                    break;
                block = above;
                y++;
            }
        }
        // Planta submersa exposta no topo (praia, agua escavada): ela nao e
        // superficie. Desce por ela e, se houver ar embaixo, continua a descida.
        for (int guard = 0; guard < 4 && Kind(block) == KindSubmerged; guard++)
        {
            for (int down = 0; down < 48 && Kind(block) == KindSubmerged; down++)
            {
                y--;
                block = At(edits, x, y, z, lx, lz);
            }
            if (!Solid(Kind(block), canopyMode) && !Descend(edits, x, z, lx, lz, canopyMode, fine, ref y, ref block))
                return false;
        }
        return Solid(Kind(block), canopyMode) && Kind(block) != KindSubmerged;
    }

    // Altura maxima onde a densidade ainda pode dar solido. Copas de arvore ficam
    // ate ~40 blocos acima do chao.
    private int Ceiling(float h, bool canopyMode)
    {
        int trees = canopyMode ? 0 : 44;
        if (!fast)
            return Mathf.FloorToInt(h) + (canopyMode ? 16 : 24) + trees;
        float noise = area.roughness * 0.4f + 0.6f + 0.1f * (area.roughness * 0.5f + 0.5f);
        noise *= 1.08f;
        if (noise < 0.7f)
            return Mathf.CeilToInt(h + noise * 20f) + 2 + trees;
        // Abaixo da camada do ceu (y > h + 300), que fica para depois.
        return Mathf.FloorToInt(h) + 299;
    }

    // Contexto da coluna para chamar o GetBlock do gerador direto: o get() refaz o
    // relevo e 18 consultas de arvore a cada bloco. As arvores seguem o
    // GetBestTree que o generate() usa.
    private void Prepare(int x, int z, bool withTrees)
    {
        contextX = x;
        contextZ = z;
        if (layered)
        {
            surface = surfaceMap.GetArea(x, z);
            return;
        }
        if (!fast)
            return;
        area = trees.GetHeight(x, z);
        tree = default;
        secondTree = default;
        if (!withTrees)
            return;
        int tx = x >> 3, tz = z >> 3;
        for (int a = 0; a < 3; a++)
        for (int b = 0; b < 3; b++)
        {
            treeGrid[a, b] = Tree(firstLayer, tx + a - 1, tz + b - 1, false);
            secondGrid[a, b] = Tree(secondLayer, tx + a - 1, tz + b - 1, true);
        }
        int bx = (tx - 1) << 3, bz = (tz - 1) << 3;
        tree = ChunkGeneratorV3.GetBestTree(treeGrid, bx, bz, x, z);
        secondTree = ChunkGeneratorV3.GetBestTree(secondGrid, bx, bz, x, z);
    }

    private TreeProperties Tree(System.Collections.Generic.Dictionary<long, TreeProperties> cache, int tx, int tz, bool second)
    {
        long key = ChunkArchive.Key(tx, tz);
        if (cache.TryGetValue(key, out TreeProperties found))
            return found;
        if (cache.Count > 65536)
            cache.Clear();
        found = second ? trees.GetSecondLayerTree(tx, tz) : trees.GetTree(tx, tz);
        cache[key] = found;
        return found;
    }

    // Niveis grossos: consulta a grade de arvores do jogo (uma por celula de 8x8)
    // dentro da celula do horizonte. Se metade ou mais das amostras tem arvore, a
    // celula vira copa na altura real das arvores, medida no tronco.
    private void Forest(int x, int z, int level, ref HorizonColumn column)
    {
        if (trees == null || (column.Flags & HorizonColumn.Water) != 0)
            return;
        int cell = 1 << level;
        int x0 = x - cell / 2, z0 = z - cell / 2;
        int grid = Mathf.Max(1, cell >> 3);
        int per = grid == 1 ? 1 : 2;
        int total = 0, found = 0, probed = 0;
        long sum = 0, trunkSum = 0;
        Block leaf = default;
        for (int a = 0; a < per; a++)
        for (int b = 0; b < per; b++)
        {
            int tx = (x0 >> 3) + (grid * (2 * a + 1)) / (2 * per);
            int tz = (z0 >> 3) + (grid * (2 * b + 1)) / (2 * per);
            TreeProperties tree = trees.GetTree(tx, tz);
            total++;
            if (!Grows(tree.tree))
                continue;
            found++;
            if (probed >= 2)
                continue;
            if (!Probe(tree.treex, tree.treez, false, 0, out int top, out Block crown))
                continue;
            byte kind = Kind(crown);
            if (kind != KindLeaves && kind != KindTrunk)
                continue;
            sum += top;
            trunkSum += TrunkTop(tree.treex, tree.treez, top);
            probed++;
            if (probed == 1 || kind == KindLeaves)
                leaf = crown;
        }
        if (probed == 0 || found * 2 < total)
            return;
        int canopy = (int)(sum / probed);
        if (canopy <= column.Top)
            return;
        // Base da copa: o tronco vai do chao ate perto do meio da copa; as folhas
        // pendem um pouco abaixo do topo do tronco.
        int trunkTop = (int)(trunkSum / probed);
        int bottom = trunkTop - Mathf.Max(1, (canopy - trunkTop) / 2);
        Raise(ref column, canopy, bottom, leaf, HorizonColumn.Canopy);
    }

    // Bloco do corpo da parede: alguns blocos abaixo do topo (terra, pedra). Sem
    // solido ali (saliencia fina, agua), a parede usa o lado do proprio topo.
    private const int SubsurfaceDepth = 4;

    // Fundo debaixo da agua do topo: desce pela agua (e plantas submersas) ate o
    // primeiro solido. Alem de MaxWaterDepth a agua e opaca de qualquer jeito.
    private void Seabed(int x, int z, int top, ref HorizonColumn column)
    {
        ColumnEdits edits = EditsAt(x, z);
        if (x != contextX || z != contextZ)
            Prepare(x, z, false);
        column.WaterDepth = (byte)HorizonColumn.MaxWaterDepth;
        column.SeabedTexture = -1;
        for (int d = 1; d <= HorizonColumn.MaxWaterDepth; d++)
        {
            Block below = At(edits, x, top - d, z, x & 31, z & 31);
            byte kind = Kind(below);
            if (kind == KindLiquid || kind == KindSubmerged || kind == KindEmpty)
                continue;
            var probe = new HorizonColumn();
            Paint(below, ref probe);
            column.WaterDepth = (byte)d;
            column.SeabedTexture = probe.Texture;
            column.SeabedHue = probe.Hue;
            return;
        }
    }

    private void Subsurface(int x, int z, int top, ref HorizonColumn column)
    {
        column.UnderSide = column.SideTexture;
        column.UnderSideHue = column.SideHue;
        if ((column.Flags & HorizonColumn.Water) != 0)
            return;
        ColumnEdits edits = EditsAt(x, z);
        if (x != contextX || z != contextZ)
            Prepare(x, z, false);
        Block below = At(edits, x, top - SubsurfaceDepth, z, x & 31, z & 31);
        byte kind = Kind(below);
        if (kind != KindGround)
            return;
        var probe = new HorizonColumn();
        Paint(below, ref probe);
        if (probe.SideTexture < 0)
            return;
        column.UnderSide = probe.SideTexture;
        column.UnderSideHue = probe.SideHue;
    }

    // Coloca um trecho [bottom, top] sobre o chao da coluna. Se ha ar entre os
    // dois, vira trecho de cima; senao, o topo da coluna simplesmente sobe.
    internal static void Raise(ref HorizonColumn column, int top, int bottom, Block block, byte flags)
    {
        int ground = column.GroundTop;
        if (top <= column.Top)
            return;
        if (bottom > ground + 1)
        {
            if (!column.Split)
            {
                column.Ground = column.Top;
                column.GroundTexture = column.Texture;
                column.GroundHue = column.Hue;
                column.GroundSide = column.SideTexture;
                column.GroundSideHue = column.SideHue;
                if ((column.Flags & HorizonColumn.Water) != 0)
                    column.Flags |= HorizonColumn.GroundWater;
            }
            column.Bottom = Clamp(bottom);
            column.Flags |= HorizonColumn.Gap;
        }
        else
        {
            column.Flags &= unchecked((byte)~(HorizonColumn.Gap | HorizonColumn.GroundWater));
        }
        column.Top = Clamp(top);
        column.Flags = (byte)((column.Flags & ~(HorizonColumn.Water | HorizonColumn.Canopy | HorizonColumn.Structure)) | flags);
        Paint(block, ref column);
        if (!column.Split)
        {
            // Estrutura apoiada no chao: a parede inteira e da estrutura (casa,
            // tronco), nao da pedra embaixo.
            column.UnderSide = column.SideTexture;
            column.UnderSideHue = column.SideHue;
        }
    }

    // Abaixo de uma copa: desce pelas folhas ate o fim do trecho e depois pelo ar
    // ate o chao. Verdadeiro quando ha vao entre os dois.
    private bool Underside(int x, int z, int top, out int bottom, out int ground, out Block groundBlock)
    {
        ColumnEdits edits = EditsAt(x, z);
        int lx = x & 31, lz = z & 31;
        bottom = top;
        ground = top;
        groundBlock = default;
        for (int down = 0; down < 48; down++)
        {
            Block below = At(edits, x, bottom - 1, z, lx, lz);
            if (!Solid(Kind(below), false))
                break;
            bottom--;
        }
        int y = bottom - 1;
        for (int down = 0; down < 64; down++, y--)
        {
            Block below = At(edits, x, y, z, lx, lz);
            if (Solid(Kind(below), false) && Kind(below) != KindSubmerged)
            {
                ground = y;
                groundBlock = below;
                return bottom > ground + 1;
            }
        }
        return false;
    }

    // No tronco, abaixo das folhas do topo: primeiro bloco que nao e folha.
    private int TrunkTop(int x, int z, int top)
    {
        ColumnEdits edits = EditsAt(x, z);
        int y = top;
        for (int down = 0; down < 48; down++)
        {
            if (Kind(At(edits, x, y - 1, z, x & 31, z & 31)) != KindLeaves)
                return y - 1;
            y--;
        }
        return y;
    }

    private static bool Grows(TreeProperties.TreeType type)
    {
        switch (type)
        {
            case TreeProperties.TreeType.None:
            case TreeProperties.TreeType.Seaweed:
            case TreeProperties.TreeType.YellowCoral:
            case TreeProperties.TreeType.AtlantisRuins:
            // Camada do ceu: fica para depois.
            case TreeProperties.TreeType.Clouds:
            case TreeProperties.TreeType.ForgottenTree:
            case TreeProperties.TreeType.ForgottenBush:
            case TreeProperties.TreeType.AngleTree:
                return false;
            default:
                return true;
        }
    }

    // V2 longe: amostras na celula; se metade ou mais cai dentro de uma estrutura
    // (arvore, casa), a celula sobe ao topo medio delas com o bloco do topo.
    private void DistantStructures(int x, int z, int level, ref HorizonColumn column)
    {
        int cell = 1 << level;
        int per = cell >= 16 ? 2 : 1;
        int hits = 0;
        long sum = 0, sumBottom = 0;
        Block top = default;
        int best = int.MinValue;
        for (int a = 0; a < per; a++)
        for (int b = 0; b < per; b++)
        {
            int px = per == 1 ? x : x - cell / 2 + cell * (2 * a + 1) / 4;
            int pz = per == 1 ? z : z - cell / 2 + cell * (2 * b + 1) / 4;
            if (!structures.TryPointTop(px, pz, out int y, out int under, out Block block))
                continue;
            hits++;
            sum += y;
            sumBottom += under;
            if (y > best)
            {
                best = y;
                top = block;
            }
        }
        if (hits == 0 || hits * 2 < per * per)
            return;
        int height = (int)(sum / hits);
        int bottom = (int)(sumBottom / hits);
        Raise(ref column, height, bottom, top,
            (byte)(HorizonColumn.Structure | (Kind(top) == KindLeaves ? HorizonColumn.Canopy : 0)));
    }

    // Estrutura acima do terreno ganha a coluna, a menos que o jogador tenha
    // editado aquele bloco.
    private void PlaceStructure(int x, int z, ref HorizonColumn column)
    {
        if (!structures.TryTop(x, z, out int y, out int under, out Block block) || y <= column.Top)
            return;
        ColumnEdits edits = EditsAt(x, z);
        if (edits != null && edits.TryGet(x & 31, y, z & 31, out _))
            return;
        Raise(ref column, y, under, block,
            (byte)(HorizonColumn.Structure | (Kind(block) == KindLeaves ? HorizonColumn.Canopy : 0)));
    }

    private static short Clamp(int y) => (short)Mathf.Clamp(y, short.MinValue + 1, short.MaxValue - 1);

    // Busca galopante: passos de 1, 2, 4... e volta a 1 quando erra. Termina
    // sempre num y solido com ar logo acima. Subindo, atravessa agua funda e
    // bolsoes dentro da rocha; descendo, o passo fica curto para nao furar o teto
    // de uma caverna.
    private void Climb(ColumnEdits edits, int x, int z, int lx, int lz, bool canopyMode, int limit, ref int y, ref Block block)
    {
        int step = 1;
        for (int travelled = 0; travelled < ClimbLimit;)
        {
            if (y + step > limit)
            {
                if (step == 1)
                    return;
                step = 1;
                continue;
            }
            Block above = At(edits, x, y + step, z, lx, lz);
            if (!Solid(Kind(above), canopyMode))
            {
                if (step == 1)
                    return;
                step = 1;
                continue;
            }
            block = above;
            y += step;
            travelled += step;
            step = Mathf.Min(step * 2, 16);
        }
    }

    private bool Descend(ColumnEdits edits, int x, int z, int lx, int lz, bool canopyMode, bool fine, ref int y, ref Block block)
    {
        int step = 1;
        for (int travelled = 0; travelled < DescentLimit;)
        {
            Block below = At(edits, x, y - step, z, lx, lz);
            if (Solid(Kind(below), canopyMode))
            {
                if (step == 1)
                {
                    block = below;
                    y--;
                    return true;
                }
                step = 1;
                continue;
            }
            y -= step;
            travelled += step;
            step = Mathf.Min(step * 2, fine && travelled < FineHeadroom * 2 ? 1 : 4);
        }
        return false;
    }

    private Block At(ColumnEdits edits, int x, int y, int z, int lx, int lz)
    {
        if (edits != null && edits.TryGet(lx, y, lz, out Block edited))
            return AirBlock.IsSavedDarkAir(edited) ? Air : edited;
        if (x == contextX && z == contextZ)
        {
            if (fast)
                return getBlock(x, y, z, area, tree, secondTree);
            if (layered)
            {
                // GenerateBlock pode marcar o bioma da copia; o contexto fica intacto.
                SurfaceProperties copy = surface;
                return surfaceGround.GenerateBlock(x, y, z, ref copy);
            }
        }
        return generator.get(x, y, z);
    }

    // A textura guarda tambem o atlas (bits 12+): o jogo desenha cada face num
    // submesh pelo Surface.Material (0 opaco, 1 liquido, 2 transparente, 3 modelo,
    // 4 folhas), e cada submesh tem o seu atlas. O mesmo numero de textura e
    // outra coisa em outro atlas (folha da selva 34 x pedra 34).
    public const int AtlasShift = 12;

    private static void Paint(Block block, ref HorizonColumn column)
    {
        BlockType type = block.type;
        Surface top = type.GetSurface(0, block);
        Surface side = type.GetSurface(3, block);
        short texture = top.Texture >= 0 ? top.Texture : type.MainTexture;
        Surface topSource = top;
        if (texture < 0)
        {
            texture = side.Texture;
            topSource = side;
        }
        short sideTexture = side.Texture >= 0 ? side.Texture : texture;
        Surface sideSource = side.Texture >= 0 ? side : topSource;
        column.Texture = WithAtlas(texture, Submesh(topSource, type));
        column.Hue = (byte)(top.Hue & 63);
        column.SideTexture = WithAtlas(sideTexture, Submesh(sideSource, type));
        column.SideHue = (byte)(side.Hue & 63);
    }

    private static short WithAtlas(short texture, int atlas)
    {
        return texture < 0 ? texture : (short)(texture | (atlas << AtlasShift));
    }

    private static bool[] leafSubmesh;

    // Copia do MeshBuilder.SubmeshFor do jogo.
    private static int Submesh(Surface surface, BlockType type)
    {
        int material = surface.Material;
        // O material da agua (1) nao usa o atlas de tiles: a agua tem tile no
        // atlas opaco, que e o que o horizonte usa.
        if (material < 0 || material > 3 || material == 1)
            material = 0;
        if (material != 2)
            return material;
        bool[] leaves = leafSubmesh ?? (leafSubmesh = LeafTable());
        return type.id < leaves.Length && leaves[type.id] ? 4 : 2;
    }

    private static bool[] LeafTable()
    {
        var field = typeof(Blocksters.Terrain.renderer.MeshBuilder).GetField("leafBlocks",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        if (field?.GetValue(null) is bool[] table)
            return table;
        // Sem a tabela do jogo: folhas pelo nome.
        var fallback = new bool[BlockTypes.blocks.Length];
        for (int i = 0; i < fallback.Length; i++)
        {
            string name = BlockTypes.blocks[i]?.name ?? string.Empty;
            fallback[i] = Has(name, "leaves") || Has(name, "leafs");
        }
        return fallback;
    }

    public const int LitosphereTop = 192;

    // Para o amostrador das outras camadas (HorizonBands).
    internal static bool SolidTop(Block block)
    {
        byte kind = Kind(block);
        return Solid(kind, false) && kind != KindSubmerged;
    }

    internal static bool IsLiquid(Block block) => Kind(block) == KindLiquid;

    // Agua comum: a unica desenhada pelo shader de agua (submesh 1). Lava, acido e
    // pantano vao no material transparente com a propria textura.
    internal static bool IsWater(Block block)
    {
        BlockType type = block.type;
        return type != null && type.liquid && (type is WaterBlock || block.id == BlockTypes.Water.id);
    }

    // Bloco que emite luz no topo (lava vermelha, acido verde): o ar em volta recebe
    // a luz dele menos 1, como o jogo espalha. Soma ao RGB da luz do ar.
    internal static ushort WithGlow(ushort air, Block top)
    {
        BlockType type = top.type;
        if (type == null)
            return air;
        BlockLight glow = type.getLight(top.data);
        int r = System.Math.Max((air >> 12) & 15, glow.R - 1);
        int g = System.Math.Max((air >> 8) & 15, glow.G - 1);
        int b = System.Math.Max((air >> 4) & 15, glow.B - 1);
        return (ushort)((r << 12) | (g << 8) | (b << 4) | (air & 15));
    }
    internal static bool IsGround(Block block) => Kind(block) == KindGround;
    internal static bool IsLeaves(Block block) => Kind(block) == KindLeaves;
    internal static bool StructureCounts(Block block) => Solid(Kind(block), false);
    internal static void PaintColumn(Block block, ref HorizonColumn column) => Paint(block, ref column);

    private static bool Solid(byte kind, bool canopyMode)
    {
        if (kind == KindGround || kind == KindLiquid || kind == KindSubmerged)
            return true;
        return !canopyMode && (kind == KindTrunk || kind == KindLeaves);
    }

    private static byte Kind(Block block)
    {
        byte kind = Kinds[block.id];
        if (kind != KindUnknown)
            return kind;
        kind = Classify(block.type);
        Kinds[block.id] = kind;
        return kind;
    }

    private static byte Classify(BlockType type)
    {
        if (type == null || type.air || !type.visible || type == BlockTypes.Unknown)
            return KindEmpty;
        // Plantas e enfeites submersos ficam dentro da agua: a subida passa por
        // eles para nao parar no fundo do mar.
        if (type.underwaterBlock && !type.liquid &&
            (!type.solid || type.shape == BlockType.Shape.Cross || type.shape == BlockType.Shape.Model))
            return KindSubmerged;
        // Plantas em cruz (grama, flores) cobririam o chao inteiro: ficam de fora.
        // Modelos, cercas e blocos nao solidos contam como solidos com a propria
        // cor, como no Distant Horizons.
        if (type.shape == BlockType.Shape.Cross)
            return KindEmpty;
        // Modelo sem textura no atlas (graveto, objetos): nao tem cor para o horizonte.
        if (type.MainTexture < 0 && type.GetSurface(0, (ushort)0).Texture < 0 && type.GetSurface(3, (ushort)0).Texture < 0)
            return KindEmpty;
        string name = type.name ?? string.Empty;
        if (Has(name, "cloud"))
            return KindEmpty;
        if (type.liquid)
            return KindLiquid;
        if (Has(name, "leaves") || Has(name, "leafs"))
            return KindLeaves;
        if (Has(name, "bark") || Has(name, "trunk") || Has(name, "cactus"))
            return KindTrunk;
        return KindGround;
    }

    private static bool Has(string text, string part)
    {
        return text.IndexOf(part, System.StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
