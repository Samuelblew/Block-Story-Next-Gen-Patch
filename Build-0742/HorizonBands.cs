using System.Collections.Generic;
using System.Reflection;
using Blocksters.Terrain;
using Blocksters.Terrain.chunk;
using Blocksters.Terrain.generator;
using UnityEngine;

// Camadas do mundo V2 (ChunkGeneratorV2.CalculateLayer), cada uma com o seu gerador:
//   hades (manto)   y < -192, fatias de 128
//   terra (litosfera) -192 a 191
//   ceu (estratosfera) 192 a 319 e 320 a 415
//   exosfera 416 a 511 (sem terreno, so naves)
//   espaco 512 a 1023, 4 fatias de 128
// O horizonte de uma camada so aparece para quem esta nela ou acima dela: da
// terra nao se ve o ceu (taparia o sol), do ceu se ve a terra, do espaco-1 se ve
// o ceu. Descendo, para na primeira camada "chao" (terra, espaco, hades), que
// tapa o resto: do espaco-4 so ate o espaco-3; o hades nunca aparece da terra.
internal sealed class HorizonBand
{
    public readonly int Index;
    public readonly string Name;
    public readonly int Low, High;     // faixa de y do mundo [Low, High)
    public readonly int Yadj;          // y local do gerador = y - Yadj
    public readonly int Reference;     // altura tipica da superficie (distancia vertical do LOD)
    public readonly bool Surface;      // litosfera: amostrador completo (HorizonSampler)
    public readonly bool Mantle;
    public readonly string MapField, GroundField;
    public readonly int Slot;

    private HorizonBand(int index, string name, int low, int high, int yadj, int reference, bool surface, bool mantle,
        string mapField, string groundField, int slot)
    {
        Index = index;
        Name = name;
        Low = low;
        High = high;
        Yadj = yadj;
        Reference = reference;
        Surface = surface;
        Mantle = mantle;
        MapField = mapField;
        GroundField = groundField;
        Slot = slot;
    }

    // Camada "chao": cobre quase toda coluna (terra, fatias do espaco, hades) e
    // esconde o que esta embaixo. Ceu e exosfera sao esparsos (ilhas, naves).
    public bool Floor => Surface || Mantle || GroundField == "spaceGenerator";

    // Camadas desenhadas para quem esta em y: a propria e as de baixo ate a
    // primeira camada chao abaixo dela (o resto fica tapado por ela). Desenhar
    // todas estourou a memoria de video (8 camadas no espaco-4, ~9 GB).
    public static int Visible(List<HorizonBand> bands, float y, HashSet<int> into)
    {
        into.Clear();
        // Propria: a que contem y; fora de todas (acima do espaco, abaixo do
        // hades), a mais alta que fica abaixo de y.
        HorizonBand own = null;
        foreach (var band in bands)
        {
            if (band.Low <= y && (own == null || band.Low > own.Low))
                own = band;
        }
        if (own == null)
            return -1;
        int ownIndex = own.Index;
        into.Add(own.Index);
        while (true)
        {
            HorizonBand next = null;
            foreach (var band in bands)
            {
                if (band.Low < own.Low && (next == null || band.Low > next.Low))
                    next = band;
            }
            // O hades fica debaixo da terra: so aparece para quem esta nele.
            if (next == null || (next.Mantle && !bands[ownIndex].Mantle))
                break;
            into.Add(next.Index);
            if (next.Floor)
                break;
            own = next;
        }
        return ownIndex;
    }

    // Luz do ceu (0..15) do ar aberto na camada de y, como o gerador V2 a grava:
    // espaco-1/2 ar da lua (4), hades sem ceu (0), resto 15.
    public static int OpenSkyAt(List<HorizonBand> bands, float y)
    {
        if (bands == null || bands.Count <= 1)
            return 15;
        if (y < -192f)
            return 0;
        if (y >= 512f && y < 768f)
            return 4;
        return 15;
    }

    public static List<HorizonBand> For(IChunkGenerator generator)
    {
        var list = new List<HorizonBand>();
        if (generator == null || generator.GetType().Name != "ChunkGeneratorV2")
        {
            // V3 e outros: so a superficie, sempre visivel.
            list.Add(new HorizonBand(0, "superficie", int.MinValue / 2, int.MaxValue / 2, 0, 64, true, false, null, null, 0));
            return list;
        }
        int n = 0;
        list.Add(new HorizonBand(n++, "terra", -192, 192, 0, 64, true, false, null, null, 0));
        // Manto: slot = ((y + 320) >> 7) & 3, yadj = -256 + ((y + 320) & -128).
        list.Add(new HorizonBand(n++, "hades-1", -320, -192, -256, -256, false, true, "mantleMapGenerator", "mantleGenerator", 0));
        list.Add(new HorizonBand(n++, "hades-2", -448, -320, -384, -384, false, true, "mantleMapGenerator", "mantleGenerator", 3));
        list.Add(new HorizonBand(n++, "hades-3", -576, -448, -512, -512, false, true, "mantleMapGenerator", "mantleGenerator", 2));
        // A camada vale por chunk (CalculateLayer(y1) com y1 multiplo de 32): as
        // faixas reais vao de chunk em chunk (o chunk 384-415 e todo do ceu-2).
        list.Add(new HorizonBand(n++, "ceu-1", 192, 320, 252, 252, false, false, "stratosphereMapGenerator", "stratosphereGenerator", 0));
        list.Add(new HorizonBand(n++, "ceu-2", 320, 416, 380, 380, false, false, "stratosphereMapGenerator", "stratosphereGenerator", 1));
        // Exosfera: sem terreno, so as naves (estruturas 20 blocos acima da "altura").
        list.Add(new HorizonBand(n++, "exosfera", 416, 512, 430, 450, false, false, "exosphereMapGenerator", "exosphereGenerator", 0));
        for (int i = 0; i < 4; i++)
            list.Add(new HorizonBand(n++, "espaco-" + (i + 1), 512 + 128 * i, 640 + 128 * i, 564 + 128 * i, 564 + 128 * i,
                false, false, "spaceMapGenerator", "spaceGenerator", i));
        return list;
    }
}

// Amostra uma coluna de uma camada de ilhas (ceu, espaco, hades): o solido mais
// alto da faixa e o fundo da ilha. Terreno do gerador da camada, estruturas da
// camada (arvores, vilas do ceu, naves da exosfera) e as edicoes salvas por cima.
internal sealed class HorizonBandSampler
{
    private readonly HorizonBand band;
    private readonly ChunkArchive archive;
    private readonly IMapGenerator map;
    private readonly IGroundGenerator ground;
    private readonly HorizonStructures structures;
    // Como no amostrador da terra: perto, estruturas exatas; longe, pelo perfil.
    private const int ExactLevel = 2;
    private long cachedColumn = long.MinValue;
    private ColumnEdits cachedEdits;
    private static readonly Block Air = new Block(BlockTypes.None);

    public bool Valid => map != null && ground != null;

    public HorizonBandSampler(IChunkGenerator generator, HorizonBand band, ChunkArchive archive)
    {
        this.band = band;
        this.archive = archive;
        map = Pick(generator, band.MapField, band.Slot) as IMapGenerator;
        ground = Pick(generator, band.GroundField, band.Slot) as IGroundGenerator;
        if (map != null && ground != null)
        {
            try
            {
                structures = new HorizonStructures(generator, HorizonSampler.StructureCounts, band);
                if (!structures.Available)
                    structures = null;
            }
            catch (System.Exception)
            {
                structures = null;
            }
        }
    }

    public bool HasStructures => structures != null;

    private static object Pick(object generator, string field, int slot)
    {
        if (generator == null || field == null)
            return null;
        object value = generator.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(generator);
        if (value is System.Array array)
            return slot < array.Length ? array.GetValue(slot) : null;
        return value;
    }

    public void ForgetEdits()
    {
        cachedColumn = long.MinValue;
        cachedEdits = null;
        structures?.Forget();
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

    private Block At(ColumnEdits edits, int x, int y, int z, int lx, int lz, SurfaceProperties area)
    {
        if (edits != null && edits.TryGet(lx, y, lz, out Block edited))
            return AirBlock.IsSavedDarkAir(edited) ? Air : edited;
        return ground.GenerateBlock(x, y - band.Yadj, z, ref area);
    }

    public HorizonColumn Sample(int x, int z, int level)
    {
        HorizonColumn column = Terrain(x, z);
        if (column.Has)
            currentLight = column.Light;
        else if (structures != null)
        {
            // Coluna sem ilha (nave solta): o ar na altura da camada.
            SurfaceProperties area = map.GetArea(x, z);
            int y = Mathf.Clamp(band.Yadj + Mathf.Max(area.height, area.waterHeight), band.Low, band.High - 2);
            currentLight = AirLight(x, z, area, y);
        }
        if (structures != null)
        {
            if (level <= ExactLevel)
                ExactStructure(x, z, ref column);
            else
                DistantStructures(x, z, level, ref column);
        }
        return column;
    }

    private void ExactStructure(int x, int z, ref HorizonColumn column)
    {
        if (!structures.TryTop(x, z, out int y, out int under, out Block block))
            return;
        if (column.Has && y <= column.Top)
            return;
        ColumnEdits edits = EditsAt(x, z);
        if (edits != null && edits.TryGet(x & 31, y, z & 31, out _))
            return;
        Apply(ref column, y, under, block);
    }

    // Longe: amostras na celula; se metade ou mais cai numa estrutura, a celula
    // sobe ao topo medio delas (igual ao DistantStructures da terra).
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
            if (y < band.Low || y >= band.High)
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
        if (column.Has && height <= column.Top)
            return;
        Apply(ref column, height, (int)(sumBottom / hits), top);
    }

    private ushort currentLight = HorizonColumn.OpenSky;

    // Luz do ar logo acima de y, pelo gerador da camada (sem as edicoes: ar
    // escavado salvo vira ar escuro). O terreno real recebe a luz desse ar.
    private ushort AirLight(int x, int z, SurfaceProperties area, int y)
    {
        for (int up = 1; up <= 6 && y + up < band.High; up++)
        {
            SurfaceProperties copy = area;
            Block air = ground.GenerateBlock(x, y + up - band.Yadj, z, ref copy);
            BlockType type = air.type;
            if (type != null && type.air)
                return HorizonColumn.PackLight(type.getLight(air.data));
        }
        return HorizonColumn.OpenSky;
    }

    // Estrutura sobre a ilha (ou solta no ar, como as naves).
    private void Apply(ref HorizonColumn column, int top, int bottom, Block block)
    {
        byte flags = (byte)(HorizonColumn.Structure | (HorizonSampler.IsLeaves(block) ? HorizonColumn.Canopy : 0));
        if (!column.Has)
        {
            var fresh = new HorizonColumn
            {
                Top = (short)top,
                Floor = (short)Mathf.Min(bottom, top),
                Flags = (byte)(HorizonColumn.Present | HorizonColumn.Floating | flags),
                Light = currentLight
            };
            HorizonSampler.PaintColumn(block, ref fresh);
            if (fresh.Texture < 0)
                return;
            fresh.UnderSide = fresh.SideTexture;
            fresh.UnderSideHue = fresh.SideHue;
            column = fresh;
            return;
        }
        HorizonSampler.Raise(ref column, top, bottom, block, flags);
    }

    private HorizonColumn Terrain(int x, int z)
    {
        ColumnEdits edits = EditsAt(x, z);
        SurfaceProperties area = map.GetArea(x, z);
        int lx = x & 31, lz = z & 31;
        int placed = edits != null ? edits.HighestPlaced(lx, lz, band.Low, band.High) : int.MinValue;
        bool island = area.depth < area.height;
        // Sem ilha, sem agua acima do chao e sem edicao: coluna vazia (o caso comum).
        if (placed == int.MinValue && !island && area.waterHeight <= area.height)
            return default;

        // Hades: pontas de obsidiana ate 12 blocos acima do lago de lava.
        int top = band.Yadj + Mathf.Max(area.height, area.waterHeight) + 1 + (band.Mantle ? 12 : 0);
        if (placed > top)
            top = placed;
        top = Mathf.Clamp(top, band.Low, band.High - 1);
        int lowest = band.Low;
        if (placed == int.MinValue)
        {
            // O topo fica perto do previsto pelo mapa: nao varre a faixa inteira.
            int expected = island ? Mathf.Min(area.depth, area.height) : area.waterHeight - 24;
            lowest = Mathf.Max(band.Low, band.Yadj + expected - 2);
        }

        Block block = default;
        bool found = false;
        int y = top;
        for (; y >= lowest; y--)
        {
            block = At(edits, x, y, z, lx, lz, area);
            if (HorizonSampler.SolidTop(block))
            {
                found = true;
                break;
            }
        }
        if (!found)
            return default;
        top = y;

        // Fundo: pelo mapa (a ilha e solida de depth ate height) ou descendo.
        int bottom;
        if (edits == null && island && top - band.Yadj >= area.depth)
        {
            bottom = Mathf.Max(band.Low, band.Yadj + area.depth);
        }
        else
        {
            bottom = top;
            for (int down = 0; down < 160 && bottom - 1 >= band.Low; down++)
            {
                if (!HorizonSampler.SolidTop(At(edits, x, bottom - 1, z, lx, lz, area)))
                    break;
                bottom--;
            }
        }

        var column = new HorizonColumn
        {
            Top = (short)top,
            Floor = (short)Mathf.Min(bottom, top),
            Flags = (byte)(HorizonColumn.Present | HorizonColumn.Floating),
            Light = AirLight(x, z, area, top)
        };
        if (HorizonSampler.IsWater(block))
        {
            column.Flags |= HorizonColumn.Water;
            // Fundo debaixo da agua (refracao no shader).
            column.WaterDepth = (byte)HorizonColumn.MaxWaterDepth;
            column.SeabedTexture = -1;
            for (int d = 1; d <= HorizonColumn.MaxWaterDepth && top - d >= band.Low; d++)
            {
                Block below = At(edits, x, top - d, z, lx, lz, area);
                if (HorizonSampler.IsLiquid(below) || !HorizonSampler.SolidTop(below))
                    continue;
                var seabed = new HorizonColumn();
                HorizonSampler.PaintColumn(below, ref seabed);
                column.WaterDepth = (byte)d;
                column.SeabedTexture = seabed.Texture;
                column.SeabedHue = seabed.Hue;
                break;
            }
        }
        HorizonSampler.PaintColumn(block, ref column);
        if (column.Texture < 0)
            return default;
        column.Light = HorizonSampler.WithGlow(column.Light, block);
        column.UnderSide = column.SideTexture;
        column.UnderSideHue = column.SideHue;
        if ((column.Flags & HorizonColumn.Water) == 0 && top - 4 >= column.Floor)
        {
            Block below = At(edits, x, top - 4, z, lx, lz, area);
            if (HorizonSampler.IsGround(below))
            {
                var probe = new HorizonColumn();
                HorizonSampler.PaintColumn(below, ref probe);
                if (probe.SideTexture >= 0)
                {
                    column.UnderSide = probe.SideTexture;
                    column.UnderSideHue = probe.SideHue;
                }
            }
        }
        return column;
    }
}
