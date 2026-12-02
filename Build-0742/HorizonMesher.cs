using System.Collections.Generic;
using UnityEngine;

internal sealed class HorizonMeshData
{
    public Vector3[] Vertices;
    public Vector2[] Tiles;
    public Color32[] Colors;
    public int[] Indices;
    public float MinY;
    public float MaxY;
}

// Gera a malha de uma secao: 64x64 colunas de 2^nivel blocos, mais uma borda de
// uma coluna (apron) amostrada no mesmo nivel para fechar as paredes.
// Cada coluna tem ate dois trechos solidos (chao e, separado por ar, o trecho de
// cima). Faces horizontais sao mescladas em retangulos; paredes sao o trecho da
// coluna menos o que a vizinha ocupa, mescladas ao longo da borda.
// Roda nas threads de trabalho; nao toca a API da Unity alem de structs.
internal sealed class HorizonMesher
{
    public const int Size = 64;
    public const int Apron = Size + 2;
    private const int Below = int.MinValue / 4;

    private static readonly int[] RgbEnc =
    {
        4095, 2735, 1375, 15, 4090, 3019, 1163, 90, 4085, 3044,
        1220, 165, 4080, 2800, 1520, 240, 4010, 3196, 2110, 1295,
        4023, 3225, 1644, 827, 4035, 3299, 915, 372, 4048, 3008,
        1200, 160, 3925, 3640, 3100, 2575, 3939, 3910, 2313, 1819,
        3969, 3168, 1603, 820, 4000, 2944, 1120, 80, 3840, 3845,
        3850, 3855, 3872, 3619, 3079, 2570, 3920, 3137, 2083, 1285,
        3968, 2640, 1328, 0
    };

    // Luz embutida por direcao, como o sombreamento das faces dos blocos.
    private static readonly Color32 TopLight = Pack(Vector3.up, 0.92f, false);
    private static readonly Color32 WaterLight = Pack(Vector3.up, 0.92f, true);
    private static readonly Color32 UnderLight = Pack(Vector3.down, 0.55f, false);
    private static readonly Color32 EastLight = Pack(Vector3.right, 0.70f, false);
    private static readonly Color32 WestLight = Pack(Vector3.left, 0.70f, false);
    private static readonly Color32 NorthLight = Pack(Vector3.forward, 0.80f, false);
    private static readonly Color32 SouthLight = Pack(Vector3.back, 0.80f, false);

    private readonly List<Vector3> vertices = new List<Vector3>(16384);
    private readonly List<Vector2> tiles = new List<Vector2>(16384);
    private readonly List<Color32> colors = new List<Color32>(16384);
    private readonly List<int> indices = new List<int>(24576);
    private readonly bool[] merged = new bool[Size * Size];
    private float minY, maxY;

    public static int Index(int i, int k) => (i + 1) + (k + 1) * Apron;

    public HorizonMeshData Build(HorizonColumn[] grid, int level)
    {
        vertices.Clear();
        tiles.Clear();
        colors.Clear();
        indices.Clear();
        minY = float.MaxValue;
        maxY = float.MinValue;
        int cell = 1 << level;
        RemoveSpikes(grid, cell);
        Faces(grid, cell, Face.Top);
        Faces(grid, cell, Face.GroundTop);
        Faces(grid, cell, Face.Underside);
        Faces(grid, cell, Face.GroundUnder);
        Walls(grid, cell, 1, 0);
        Walls(grid, cell, -1, 0);
        Walls(grid, cell, 0, 1);
        Walls(grid, cell, 0, -1);
        if (vertices.Count == 0)
            return null;
        return new HorizonMeshData
        {
            Vertices = vertices.ToArray(),
            Tiles = tiles.ToArray(),
            Colors = colors.ToArray(),
            Indices = indices.ToArray(),
            MinY = minY,
            MaxY = maxY
        };
    }

    // Pilares ate o ceu: uma coluna isolada muito acima de todas as vizinhas (amostra
    // que pegou a camada do ceu ou um bloco solto la em cima). Copa/telhado alto
    // demais: some o trecho de cima. Chao alto demais: desce ao das vizinhas.
    private static void RemoveSpikes(HorizonColumn[] grid, int cell)
    {
        int limit = 40;
        var tops = new short[grid.Length];
        for (int i = 0; i < grid.Length; i++)
            tops[i] = grid[i].Has ? grid[i].Top : short.MinValue;
        for (int k = 0; k < Size; k++)
        for (int i = 0; i < Size; i++)
        {
            int index = Index(i, k);
            HorizonColumn c = grid[index];
            // Ilhas das camadas de cima variam de altura de verdade: ficam como sao.
            if (!c.Has || c.Floats)
                continue;
            int highest = int.MinValue;
            int count = 0;
            int a = tops[Index(i - 1, k)], b = tops[Index(i + 1, k)], d = tops[Index(i, k - 1)], e = tops[Index(i, k + 1)];
            foreach (int n in new[] { a, b, d, e })
            {
                if (n == short.MinValue)
                    continue;
                count++;
                highest = Mathf.Max(highest, n);
            }
            if (count < 3 || c.Top <= highest + limit)
                continue;
            if (c.Split)
            {
                // Fica so o chao, com as texturas do chao.
                bool groundWater = (c.Flags & HorizonColumn.GroundWater) != 0;
                c.Flags = (byte)(c.Flags & ~(HorizonColumn.Gap | HorizonColumn.GroundWater | HorizonColumn.Canopy | HorizonColumn.Structure));
                if (groundWater)
                    c.Flags |= HorizonColumn.Water;
                c.Top = c.Ground;
                c.Texture = c.GroundTexture;
                c.Hue = c.GroundHue;
                c.SideTexture = c.GroundSide;
                c.SideHue = c.GroundSideHue;
            }
            else
                c.Top = (short)highest;
            grid[index] = c;
        }
    }

    // ------------------------------------------------------------ faces horizontais

    private enum Face { Top, GroundTop, Underside, GroundUnder }

    // Altura da face, textura, matiz e agua da coluna para o tipo de face; false se
    // a coluna nao tem essa face.
    private static bool FaceOf(HorizonColumn c, Face face, out int y, out short texture, out byte hue, out bool water)
    {
        return FaceOf(c, face, out y, out texture, out hue, out water, out _, out _);
    }

    // Profundidade da agua em degraus: exata no raso, larga no fundo (a agua funda
    // e opaca e as faces se juntam em retangulos grandes, como antes).
    private static int DepthStep(int depth)
    {
        if (depth <= 0) return 0;
        if (depth <= 12) return depth;
        if (depth <= 16) return 14;
        if (depth <= 22) return 19;
        return HorizonColumn.MaxWaterDepth;
    }

    private static bool FaceOf(HorizonColumn c, Face face, out int y, out short texture, out byte hue, out bool water, out ushort light, out int depth)
    {
        light = c.Light;
        depth = 0;
        y = 0;
        texture = 0;
        hue = 0;
        water = false;
        if (!c.Has)
            return false;
        switch (face)
        {
            case Face.Top:
                y = c.Top + 1;
                texture = c.Texture;
                hue = c.Hue;
                water = !c.Split && (c.Flags & HorizonColumn.Water) != 0;
                if (water)
                {
                    // A face da agua leva o bloco do fundo (a cor da agua o shader
                    // calcula) e a profundidade. Agua funda: sem fundo visivel.
                    depth = DepthStep(c.WaterDepth);
                    if (depth > 0 && depth < HorizonColumn.MaxWaterDepth && c.SeabedTexture >= 0)
                    {
                        texture = c.SeabedTexture;
                        hue = c.SeabedHue;
                    }
                    else if (depth > 0)
                        depth = HorizonColumn.MaxWaterDepth;
                }
                return true;
            case Face.GroundTop:
                if (!c.Split)
                    return false;
                y = c.Ground + 1;
                texture = c.GroundTexture;
                hue = c.GroundHue;
                water = (c.Flags & HorizonColumn.GroundWater) != 0;
                return true;
            case Face.GroundUnder:
                // Fundo da ilha flutuante.
                if (!c.Floats)
                    return false;
                y = c.Floor;
                texture = c.UnderSide;
                hue = c.UnderSideHue;
                return true;
            default:
                if (!c.Split)
                    return false;
                y = c.Bottom;
                texture = c.Texture;
                hue = c.Hue;
                return true;
        }
    }

    private void Faces(HorizonColumn[] grid, int cell, Face face)
    {
        System.Array.Clear(merged, 0, merged.Length);
        for (int k = 0; k < Size; k++)
        {
            for (int i = 0; i < Size; i++)
            {
                if (merged[i + k * Size])
                    continue;
                if (!FaceOf(grid[Index(i, k)], face, out int y, out short texture, out byte hue, out bool water, out ushort light, out int waterDepth))
                    continue;
                int width = 1;
                while (i + width < Size && !merged[i + width + k * Size] &&
                       Same(grid[Index(i + width, k)], face, y, texture, hue, water, light, waterDepth))
                    width++;
                int depth = 1;
                while (k + depth < Size && RowMatches(grid, face, i, width, k + depth, y, texture, hue, water, light, waterDepth))
                    depth++;
                for (int dk = 0; dk < depth; dk++)
                for (int di = 0; di < width; di++)
                    merged[i + di + (k + dk) * Size] = true;
                float x0 = i * cell, x1 = (i + width) * cell;
                float z0 = k * cell, z1 = (k + depth) * cell;
                Vector2 tile = Tile(texture, hue, light);
                if (face == Face.Underside || face == Face.GroundUnder)
                    Quad(new Vector3(x0, y, z0), new Vector3(x1, y, z0), new Vector3(x1, y, z1), new Vector3(x0, y, z1),
                        tile, Lit(UnderLight, light, false));
                else
                    Quad(new Vector3(x0, y, z0), new Vector3(x0, y, z1), new Vector3(x1, y, z1), new Vector3(x1, y, z0),
                        tile, WithDepth(Lit(water ? WaterLight : TopLight, light, water), waterDepth));
            }
        }
    }

    private static bool Same(HorizonColumn c, Face face, int y, short texture, byte hue, bool water, ushort light, int depth)
    {
        return FaceOf(c, face, out int cy, out short ct, out byte ch, out bool cw, out ushort cl, out int cd) &&
               cy == y && ct == texture && ch == hue && cw == water && cl == light && cd == depth;
    }

    private bool RowMatches(HorizonColumn[] grid, Face face, int i, int width, int k, int y, short texture, byte hue, bool water, ushort light, int depth)
    {
        for (int di = 0; di < width; di++)
        {
            if (merged[i + di + k * Size] || !Same(grid[Index(i + di, k)], face, y, texture, hue, water, light, depth))
                return false;
        }
        return true;
    }

    // ------------------------------------------------------------ paredes

    // Pedacos de parede de uma coluna para um lado: ate 6 intervalos [Y0, Y1) com
    // textura propria.
    private struct Wall
    {
        public const int Capacity = 6;
        public int Count;
        public ushort Light;
        private int y00, y01, y10, y11, y20, y21, y30, y31, y40, y41, y50, y51;
        private short t0, t1, t2, t3, t4, t5;
        private byte h0, h1, h2, h3, h4, h5;

        public void Add(int y0, int y1, short texture, byte hue)
        {
            if (y0 >= y1 || Count >= Capacity)
                return;
            Set(Count, y0, y1, texture, hue);
            Count++;
        }

        public void Set(int n, int y0, int y1, short texture, byte hue)
        {
            switch (n)
            {
                case 0: y00 = y0; y01 = y1; t0 = texture; h0 = hue; break;
                case 1: y10 = y0; y11 = y1; t1 = texture; h1 = hue; break;
                case 2: y20 = y0; y21 = y1; t2 = texture; h2 = hue; break;
                case 3: y30 = y0; y31 = y1; t3 = texture; h3 = hue; break;
                case 4: y40 = y0; y41 = y1; t4 = texture; h4 = hue; break;
                default: y50 = y0; y51 = y1; t5 = texture; h5 = hue; break;
            }
        }

        public void Get(int n, out int y0, out int y1, out short texture, out byte hue)
        {
            switch (n)
            {
                case 0: y0 = y00; y1 = y01; texture = t0; hue = h0; return;
                case 1: y0 = y10; y1 = y11; texture = t1; hue = h1; return;
                case 2: y0 = y20; y1 = y21; texture = t2; hue = h2; return;
                case 3: y0 = y30; y1 = y31; texture = t3; hue = h3; return;
                case 4: y0 = y40; y1 = y41; texture = t4; hue = h4; return;
                default: y0 = y50; y1 = y51; texture = t5; hue = h5; return;
            }
        }

        public bool SameAs(Wall other)
        {
            if (Count != other.Count || Light != other.Light)
                return false;
            for (int n = 0; n < Count; n++)
            {
                Get(n, out int a0, out int a1, out short at, out byte ah);
                other.Get(n, out int b0, out int b1, out short bt, out byte bh);
                if (a0 != b0 || a1 != b1 || at != bt || ah != bh)
                    return false;
            }
            return true;
        }
    }

    // Trecho [y0, y1) menos o que a vizinha ocupa: ate 2 pedacos. Cada pedaco e
    // dividido em split: acima usa top, abaixo usa under.
    private static void Subtract(ref Wall wall, int y0, int y1, HorizonColumn n,
        short top, byte topHue, int split, short under, byte underHue)
    {
        if (!n.Has)
        {
            Piece(ref wall, y0, y1, top, topHue, split, under, underHue);
            return;
        }
        // O que a vizinha ocupa: o chao [fundo, g) (sem fundo, desce ao infinito) e o
        // trecho de cima [b, t).
        int gLow = n.Floats ? n.Floor : int.MinValue;
        int g = n.GroundTop + 1;
        int b = n.Split ? n.Bottom : int.MaxValue;
        int t = n.Split ? n.Top + 1 : int.MaxValue;
        int cur = y0;
        Occupied(ref wall, ref cur, y1, gLow, g, top, topHue, split, under, underHue);
        Occupied(ref wall, ref cur, y1, b, t, top, topHue, split, under, underHue);
        if (cur < y1)
            Piece(ref wall, cur, y1, top, topHue, split, under, underHue);
    }

    // Emite o pedaco livre antes do intervalo ocupado [s, e) e avanca cur para depois dele.
    private static void Occupied(ref Wall wall, ref int cur, int y1, int s, int e,
        short top, byte topHue, int split, short under, byte underHue)
    {
        if (cur >= y1 || e <= cur || s >= e)
            return;
        if (s > cur)
            Piece(ref wall, cur, Mathf.Min(s, y1), top, topHue, split, under, underHue);
        cur = Mathf.Max(cur, e);
    }

    private static void Piece(ref Wall wall, int y0, int y1, short top, byte topHue, int split, short under, byte underHue)
    {
        if (y0 >= y1)
            return;
        if (split <= y0 || (under == top && underHue == topHue))
        {
            wall.Add(y0, y1, top, topHue);
            return;
        }
        if (split >= y1)
        {
            wall.Add(y0, y1, under, underHue);
            return;
        }
        wall.Add(y0, split, under, underHue);
        wall.Add(split, y1, top, topHue);
    }

    private static Wall WallOf(HorizonColumn c, HorizonColumn n, bool border, int cell)
    {
        var wall = new Wall { Light = c.Light };
        if (!c.Has)
            return wall;
        // Trecho de baixo: sem fundo. Vizinha vazia: desce duas celulas. Na borda
        // da secao desce pelo menos uma celula (saia contra frestas entre niveis).
        // O primeiro bloco usa o lado do topo (grama); o resto, o bloco de baixo.
        int groundTop = c.GroundTop + 1;
        // Agua: as paredes da coluna tambem sao agua (cor propria no shader).
        bool water = c.Split ? (c.Flags & HorizonColumn.GroundWater) != 0 : (c.Flags & HorizonColumn.Water) != 0;
        byte waterBit = water ? WaterFlag : (byte)0;
        short groundSide = c.Split ? c.GroundSide : c.SideTexture;
        byte groundHue = (byte)((c.Split ? c.GroundSideHue : c.SideHue) | waterBit);
        byte underHue = (byte)(c.UnderSideHue | waterBit);
        // Em celulas de 16+ blocos a faixa de 1 bloco no alto nao aparece; a parede
        // toda usa o bloco de baixo e mescla melhor.
        int split = cell >= 16 ? groundTop : groundTop - 1;
        int floor = c.Floats ? c.Floor : n.Has ? int.MinValue / 4 : groundTop - cell * 2;
        Subtract(ref wall, floor, groundTop, n, groundSide, groundHue, split, c.UnderSide, underHue);
        if (border && n.Has && !c.Floats)
        {
            // Saia: com a textura e a luz da face de cima (marcada no bit alto do
            // matiz), para que, vista por uma fresta entre secoes, se misture ao chao
            // em vez de desenhar uma linha escura.
            short topTexture = c.Split ? c.GroundTexture : c.Texture;
            byte topHue = (byte)((c.Split ? c.GroundHue : c.Hue) | SkirtFlag | waterBit);
            int skirt = groundTop - cell;
            int lowest = groundTop;
            if (wall.Count > 0)
            {
                wall.Get(0, out int y0, out _, out _, out _);
                lowest = y0;
            }
            if (lowest > skirt)
                wall.Add(skirt, lowest, topTexture, topHue);
        }
        if (c.Split)
            Subtract(ref wall, c.Bottom, c.Top + 1, n, c.SideTexture, c.SideHue, int.MinValue, c.SideTexture, c.SideHue);
        return wall;
    }
    private void Walls(HorizonColumn[] grid, int cell, int dx, int dz)
    {
        Color32 light = dx > 0 ? EastLight : dx < 0 ? WestLight : dz > 0 ? NorthLight : SouthLight;
        bool alongZ = dx != 0;
        for (int row = 0; row < Size; row++)
        {
            int run = 0;
            Wall current = default;
            int start = 0;
            for (int n = 0; n <= Size; n++)
            {
                Wall wall = default;
                if (n < Size)
                {
                    int i = alongZ ? row : n, k = alongZ ? n : row;
                    bool border = dx > 0 ? i == Size - 1 : dx < 0 ? i == 0 : dz > 0 ? k == Size - 1 : k == 0;
                    wall = WallOf(grid[Index(i, k)], grid[Index(i + dx, k + dz)], border, cell);
                }
                if (run > 0 && n < Size && wall.SameAs(current))
                {
                    run++;
                    continue;
                }
                if (run > 0)
                    EmitWall(current, row, start, run, cell, dx, dz, light);
                current = wall;
                start = n;
                run = wall.Count > 0 ? 1 : 0;
            }
        }
    }

    private void EmitWall(Wall wall, int row, int start, int run, int cell, int dx, int dz, Color32 light)
    {
        Color32 wallLight = light;
        for (int p = 0; p < wall.Count; p++)
        {
            wall.Get(p, out int y0, out int y1, out short texture, out byte hue);
            bool water = (hue & WaterFlag) != 0;
            if ((hue & SkirtFlag) != 0)
                light = water ? WaterLight : TopLight;
            else
                light = water ? WaterSide(dx, dz) : wallLight;
            Vector2 tile = Tile(texture, hue & 63, wall.Light);
            light = Lit(light, wall.Light, water);
            if (dx != 0)
            {
                float x = (dx > 0 ? row + 1 : row) * cell;
                float z0 = start * cell, z1 = (start + run) * cell;
                if (dx > 0)
                    Quad(new Vector3(x, y0, z0), new Vector3(x, y1, z0), new Vector3(x, y1, z1), new Vector3(x, y0, z1), tile, light);
                else
                    Quad(new Vector3(x, y0, z1), new Vector3(x, y1, z1), new Vector3(x, y1, z0), new Vector3(x, y0, z0), tile, light);
            }
            else
            {
                float z = (dz > 0 ? row + 1 : row) * cell;
                float x0 = start * cell, x1 = (start + run) * cell;
                if (dz > 0)
                    Quad(new Vector3(x1, y0, z), new Vector3(x1, y1, z), new Vector3(x0, y1, z), new Vector3(x0, y0, z), tile, light);
                else
                    Quad(new Vector3(x0, y0, z), new Vector3(x0, y1, z), new Vector3(x1, y1, z), new Vector3(x1, y0, z), tile, light);
            }
        }
    }

    private const byte SkirtFlag = 0x80;

    // Bit do matiz que marca parede de agua (o matiz usa so os bits 0-5).
    private const byte WaterFlag = 0x40;

    private static readonly Color32 WaterEast = Pack(Vector3.right, 0.70f, true);
    private static readonly Color32 WaterWest = Pack(Vector3.left, 0.70f, true);
    private static readonly Color32 WaterNorth = Pack(Vector3.forward, 0.80f, true);
    private static readonly Color32 WaterSouth = Pack(Vector3.back, 0.80f, true);

    private static Color32 WaterSide(int dx, int dz)
    {
        return dx > 0 ? WaterEast : dx < 0 ? WaterWest : dz > 0 ? WaterNorth : WaterSouth;
    }

    // ------------------------------------------------------------ vertices

    private void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector2 tile, Color32 light)
    {
        int start = vertices.Count;
        vertices.Add(a);
        vertices.Add(b);
        vertices.Add(c);
        vertices.Add(d);
        for (int n = 0; n < 4; n++)
        {
            tiles.Add(tile);
            colors.Add(light);
        }
        indices.Add(start);
        indices.Add(start + 1);
        indices.Add(start + 2);
        indices.Add(start);
        indices.Add(start + 2);
        indices.Add(start + 3);
        minY = Mathf.Min(minY, Mathf.Min(a.y, Mathf.Min(b.y, Mathf.Min(c.y, d.y))));
        maxY = Mathf.Max(maxY, Mathf.Max(a.y, Mathf.Max(b.y, Mathf.Max(c.y, d.y))));
    }

    // uv.y = tile empacotado como no terreno + atlas * 1024 (o shader separa).
    // uv.x = matiz (fracao, 12 bits, como no terreno) + luz RGB do ar na parte
    // inteira (3 bits por canal: R << 6 | G << 3 | B). Cabe exato no float.
    private static Vector2 Tile(int texture, int hue, ushort light)
    {
        int atlas = texture >> HorizonSampler.AtlasShift;
        texture &= (1 << HorizonSampler.AtlasShift) - 1;
        int packed = ((texture & 7) << 5) | (texture >> 3);
        int r = (light >> 13) & 7, g = (light >> 9) & 7, b = (light >> 5) & 7;
        return new Vector2((r << 6 | g << 3 | b) + RgbEnc[hue & 63] * (1f / 4096f), packed + atlas * 1024);
    }

    // Face de cima da agua (normal x = 0): a fracao do canal vermelho leva a
    // profundidade (0 = desconhecida, 1..63). O FaceNormal so usa a parte inteira.
    private static Color32 WithDepth(Color32 face, int depth)
    {
        if (depth <= 0)
            return face;
        face.r = Byte((1f + Mathf.Min(depth, 63) / 64f) / 4f);
        return face;
    }

    // Alfa da cor: bit 7 agua, bits 3-6 luz do ceu do ar (0..15).
    private static Color32 Lit(Color32 face, ushort light, bool water)
    {
        face.a = (byte)((water ? 128 : 0) | ((light & 15) << 3));
        return face;
    }

    // Mesmo empacotamento do terreno: normal inteira + luz embutida na fracao.
    // Alfa marca agua para o shader do horizonte.
    private static Color32 Pack(Vector3 normal, float light, bool water)
    {
        return new Color32(
            Byte((normal.x + 1f + light) / 4f),
            Byte((normal.y + 1f + light) / 4f),
            Byte((normal.z + 1f + light) / 4f),
            water ? (byte)255 : Byte(0.9f / 4f));
    }

    private static byte Byte(float value) => (byte)Mathf.Clamp(Mathf.RoundToInt(value * 255f), 0, 255);
}


