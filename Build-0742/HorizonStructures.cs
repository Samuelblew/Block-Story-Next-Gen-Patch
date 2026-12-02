using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Blocksters.MathLib;
using Blocksters.Terrain;
using Blocksters.Terrain.chunk;
using Blocksters.Terrain.generator;
using UnityEngine;

// Estruturas do gerador. O get() usado pelo horizonte nao as inclui: o jogo so as
// coloca dentro do generate(), num array 32x32x32, antes do terreno.
//  - V3: ruinas, casas soltas e a vila (muralha, caminhos, predios).
//  - V2: tudo isso e tambem as ARVORES, que no V2 sao estruturas do catalogo.
// Perto (TryTop) as funcoes do proprio jogo rodam em fatias de 32 blocos e o
// resultado e exato. Longe (TryPointTop, so V2) a decisao do jogo e refeita para
// o ponto, sem montar o chunk, e a estrutura escolhida entra pelo seu perfil:
// altura media do topo e o bloco mais comum no topo (copa, telhado).
// Uma instancia por thread de trabalho.
internal sealed class HorizonStructures
{
    private const int MaxCached = 2048;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private enum Flavor { None, V3, V2 }

    private readonly Flavor flavor;
    private readonly IStructureIndex index;
    private readonly Prng prng;
    private readonly Block[,,] slab = new Block[32, 32, 32];
    private readonly Dictionary<long, Top[]> columns = new Dictionary<long, Top[]>();
    private readonly Dictionary<CompressedStructure, Profile> profiles = new Dictionary<CompressedStructure, Profile>();
    private readonly Dictionary<long, Decision> decisions = new Dictionary<long, Decision>();
    private readonly System.Func<Block, bool> counts;

    // V3
    private readonly HeightMap heightMap;
    private readonly SimpleHeightMapV3 columnCache;
    private readonly V3StructurePlacer.SampleGroundBlock sampleGround;

    // V2
    private readonly IMapGenerator surfaceMap;
    private readonly IGroundGenerator surfaceGround;
    private readonly System.Action<int, int, int, Block[,,]> placeV2;
    // Camada fixada nos campos do gerador antes de cada PlaceStructures (as
    // estruturas de todas as camadas da thread usam a mesma copia do gerador).
    private readonly object owner;
    private readonly FieldInfo mapField, groundField, shiftField;
    private readonly int yadj;
    private readonly int minSlabV2 = -6, maxSlabV2 = 5;
    private readonly bool exosphere;
    private readonly bool layerBand;

    public bool Available => flavor != Flavor.None;
    public bool PointQueries => flavor == Flavor.V2;
    public HeightMap HeightMap => heightMap;
    public IMapGenerator SurfaceMap => surfaceMap;
    public IGroundGenerator SurfaceGround => surfaceGround;

    public HorizonStructures(IChunkGenerator generator, System.Func<Block, bool> counts, HorizonBand band = null)
    {
        this.counts = counts;
        owner = generator;
        var type = generator.GetType();
        foreach (var field in type.GetFields(Any))
        {
            object value = field.GetValue(generator);
            if (index == null && value is IStructureIndex structureIndex)
                index = structureIndex;
            else if (heightMap == null && value is HeightMap map)
                heightMap = map;
            else if (prng == null && value is Prng random)
                prng = random;
        }
        if (band != null && !band.Surface)
        {
            // Camada de cima/baixo (ceu, espaco, exosfera, hades): o gerador e o mapa dela.
            layerBand = true;
            surfaceMap = Pick(generator, band.MapField, band.Slot) as IMapGenerator;
            surfaceGround = Pick(generator, band.GroundField, band.Slot) as IGroundGenerator;
            yadj = band.Yadj;
            minSlabV2 = band.Low >> 5;
            maxSlabV2 = (band.High - 1) >> 5;
            exosphere = band.GroundField == "exosphereGenerator";
        }
        else
        {
            surfaceMap = type.GetField("litosphereMapGenerator", Any)?.GetValue(generator) as IMapGenerator;
            surfaceGround = type.GetField("litosphereGenerator", Any)?.GetValue(generator) as IGroundGenerator;
        }

        if (heightMap != null && !layerBand)
        {
            columnCache = heightMap as SimpleHeightMapV3;
            MethodInfo ground = type.GetMethod("SampleStructureGround", Any);
            if (ground != null)
                sampleGround = TryDelegate<V3StructurePlacer.SampleGroundBlock>(generator, ground);
            if (index != null && prng != null && sampleGround != null)
                flavor = Flavor.V3;
        }
        else if (surfaceMap != null && surfaceGround != null)
        {
            // O PlaceStructures do V2 le a camada atual de campos que o generate()
            // ajusta. Esta copia do gerador nunca roda generate(): fixa na superficie.
            mapField = type.GetField("mapGenerator", Any);
            groundField = type.GetField("groundGenerator", Any);
            shiftField = type.GetField("yadj", Any);
            MethodInfo place = type.GetMethod("PlaceStructures", Any, null,
                new[] { typeof(int), typeof(int), typeof(int), typeof(Block[,,]) }, null);
            if (mapField != null && groundField != null && shiftField != null && place != null && index != null && prng != null)
            {
                Pin();
                placeV2 = TryDelegate<System.Action<int, int, int, Block[,,]>>(generator, place);
                if (placeV2 != null)
                    flavor = Flavor.V2;
            }
        }
    }

    private static object Pick(object generator, string field, int slot)
    {
        object value = field == null ? null : generator.GetType().GetField(field, Any)?.GetValue(generator);
        if (value is System.Array array)
            return slot < array.Length ? array.GetValue(slot) : null;
        return value;
    }

    private void Pin()
    {
        mapField.SetValue(owner, surfaceMap);
        groundField.SetValue(owner, surfaceGround);
        shiftField.SetValue(owner, yadj);
    }

    private static T TryDelegate<T>(object target, MethodInfo method) where T : class
    {
        try
        {
            return System.Delegate.CreateDelegate(typeof(T), target, method) as T;
        }
        catch (System.Exception)
        {
            return null;
        }
    }

    public void Forget()
    {
        columns.Clear();
        decisions.Clear();
    }

    // A vila do V3 e grande o bastante para aparecer de longe.
    public bool NearTown(int x, int z)
    {
        return flavor == Flavor.V3 && V3SingletonHumanTown.GeometryReady &&
               V3SingletonHumanTown.ChunkIntersectsTown(x & ~31, z & ~31, 32);
    }

    // ------------------------------------------------------------ exato (perto)

    public bool TryTop(int x, int z, out int y, out Block block)
    {
        return TryTop(x, z, out y, out _, out block);
    }

    // Topo da estrutura e o fim de baixo do trecho continuo que desce dele.
    public bool TryTop(int x, int z, out int y, out int bottom, out Block block)
    {
        y = int.MinValue;
        bottom = int.MinValue;
        block = default;
        if (flavor == Flavor.None)
            return false;
        long key = ChunkArchive.Key(x >> 5, z >> 5);
        if (!columns.TryGetValue(key, out Top[] tops))
        {
            if (columns.Count >= MaxCached)
                columns.Clear();
            tops = Build(x & ~31, z & ~31);
            columns[key] = tops;
        }
        if (tops == null)
            return false;
        Top top = tops[(x & 31) + ((z & 31) << 5)];
        if (top.Y == int.MinValue)
            return false;
        y = top.Y;
        bottom = top.Bottom;
        block = top.Block;
        return true;
    }

    private Top[] Build(int x1, int z1)
    {
        float low = float.MaxValue, high = float.MinValue;
        for (int a = 0; a <= 2; a++)
        for (int b = 0; b <= 2; b++)
        {
            float h = Surface(x1 + a * 16, z1 + b * 16);
            low = Mathf.Min(low, h);
            high = Mathf.Max(high, h);
        }
        // V3: estruturas entre -96 e 160. V2: as fatias da camada (litosfera -192 a 191).
        int minSlab = flavor == Flavor.V3 ? -3 : minSlabV2;
        int maxSlab = flavor == Flavor.V3 ? 4 : maxSlabV2;
        int first = Mathf.Max(minSlab, Mathf.FloorToInt((low + yadj - 48f) / 32f));
        int last = Mathf.Min(maxSlab, Mathf.FloorToInt((high + yadj + (exosphere ? 96f : 64f)) / 32f));
        Top[] tops = null;
        if (flavor == Flavor.V3)
            columnCache?.BeginColumnCache(x1, z1, 32, 32, 40);
        try
        {
            for (int cy = last; cy >= first; cy--)
            {
                int y1 = cy << 5;
                System.Array.Clear(slab, 0, slab.Length);
                if (flavor == Flavor.V3)
                {
                    V3StructurePlacer.PlaceWildStructures(x1, y1, z1, slab, index, heightMap, prng, sampleGround);
                    V3HumanTownProcedural.ApplyTownGeometryToChunk(x1, y1, z1, slab, heightMap, prng);
                    V3StructurePlacer.PlaceSingletonHumanTownStructures(x1, y1, z1, slab, index, heightMap, prng, sampleGround);
                }
                else
                {
                    Pin();
                    placeV2(x1, y1, z1, slab);
                }
                Collect(slab, y1, ref tops);
            }
        }
        finally
        {
            if (flavor == Flavor.V3)
                columnCache?.EndColumnCache();
        }
        return tops;
    }

    private void Collect(Block[,,] blocks, int y1, ref Top[] tops)
    {
        for (int lx = 0; lx < 32; lx++)
        for (int lz = 0; lz < 32; lz++)
        {
            int i = lx + (lz << 5);
            if (tops != null && tops[i].Y != int.MinValue)
            {
                // Topo ja veio de uma fatia de cima; se o trecho chegou ao fundo
                // dela, continua descendo nesta.
                if (tops[i].Bottom != y1 + 32)
                    continue;
                for (int ly = 31; ly >= 0 && Counts(blocks[lx, ly, lz]); ly--)
                    tops[i].Bottom = y1 + ly;
                continue;
            }
            for (int ly = 31; ly >= 0; ly--)
            {
                Block placed = blocks[lx, ly, lz];
                if (!Counts(placed))
                    continue;
                if (tops == null)
                {
                    tops = new Top[1024];
                    for (int n = 0; n < tops.Length; n++)
                        tops[n].Y = int.MinValue;
                }
                int bottom = ly;
                while (bottom > 0 && Counts(blocks[lx, bottom - 1, lz]))
                    bottom--;
                tops[i] = new Top { Y = y1 + ly, Bottom = y1 + bottom, Block = placed };
                break;
            }
        }
    }

    private bool Counts(Block block)
    {
        return block.id != BlockTypes.Unknown.id && counts(block);
    }

    private float Surface(int x, int z)
    {
        if (flavor == Flavor.V3)
            return heightMap.GetHeight(x, z).height;
        SurfaceProperties area = surfaceMap.GetArea(x, z);
        return Mathf.Max(area.height, area.waterHeight);
    }

    // ------------------------------------------------------------ aproximado (longe, V2)

    // Estrutura que cobre o ponto, pelas 4 camadas do PlaceStructures do V2. Cada
    // estrutura cai inteira dentro da sua celula da grade (o jogo limita o
    // deslocamento), entao so a celula que contem o ponto importa em cada camada.
    public bool TryPointTop(int x, int z, out int y, out Block block)
    {
        return TryPointTop(x, z, out y, out _, out block);
    }

    public bool TryPointTop(int x, int z, out int y, out int bottom, out Block block)
    {
        y = int.MinValue;
        bottom = int.MinValue;
        block = default;
        if (flavor != Flavor.V2)
            return false;
        for (int layer = 3; layer >= 0; layer--)
        {
            int shift = layer >= 2 ? 4 : 5;
            int size = 1 << shift;
            // Grades do PlaceStructures para x1 multiplo de 32: camada 3 com dx=-24
            // (8 mod 16), camada 2 com dx=-16 (0 mod 16), camada 1 com dx=-48
            // (16 mod 32), camada 0 com dx=-32 (0 mod 32).
            int offset = layer == 3 ? 8 : layer == 1 ? 16 : 0;
            int ox = FloorTo(x - offset, size) + offset;
            int oz = FloorTo(z - offset, size) + offset;
            Decision decision = Decide(ox, oz, shift, layer);
            if (decision.Structure == null)
                continue;
            if (x < decision.MinX || x > decision.MaxX || z < decision.MinZ || z > decision.MaxZ)
                continue;
            Profile profile = ProfileOf(decision.Structure);
            if (profile.Tops == null)
                continue;
            // Ponto do mundo -> espaco da estrutura girada -> coluna do perfil.
            Vector3i local = decision.Structure.ChunkSpace2StructSpace(decision.Rotation, false, false,
                decision.Center, new Vector3i(x, decision.BaseY, z));
            Vector3i cell = decision.Structure.StructSpace2ChunkSpace(0, false, false, profile.Center, local);
            if ((uint)cell.X >= 32u || (uint)cell.Z >= 32u)
                continue;
            int index = cell.X + (cell.Z << 5);
            if (profile.Tops[index] == short.MinValue)
                continue;
            int top = decision.BaseY + profile.Tops[index];
            if (top > y)
            {
                y = top;
                bottom = decision.BaseY + profile.Bottoms[index];
                block = profile.Blocks[index];
            }
        }
        return y != int.MinValue;
    }

    private static int FloorTo(int value, int size)
    {
        return (value >= 0 ? value / size : (value - size + 1) / size) * size;
    }

    // Copia da decisao do ChunkGeneratorV2.PlaceStructure ate o centro da
    // estrutura, sem o Place.
    private Decision Decide(int ox, int oz, int shift, int layer)
    {
        long key = (ChunkArchive.Key(ox, oz) * 4) ^ layer;
        if (decisions.TryGetValue(key, out Decision cached))
            return cached;
        if (decisions.Count > 65536)
            decisions.Clear();
        var result = new Decision();
        decisions[key] = result;
        int size = 1 << shift;
        int centerX = ox + (size >> 1);
        int centerZ = oz + (size >> 1);
        int cellX = (ox >> shift) + layer * 131;
        int cellZ = (oz >> shift) + layer * 131;
        SurfaceProperties area = surfaceMap.GetArea(centerX, centerZ);
        byte rnd = prng.Hash2dByte(cellX, cellZ);
        if (area.volcanoOrCloud > 0)
            return result;
        Biome biome = area.biome;
        CompressedStructure structure = index.Pick(ref biome, layer, rnd);
        if (structure == null)
            return result;
        byte rotation = prng.Hash2dByte(cellX ^ 0x89, cellZ ^ 0x89);
        Vector3i a = structure.Transform((sbyte)rotation, false, false, structure.min);
        Vector3i b = structure.Transform((sbyte)rotation, false, false, structure.max);
        Vector3i low = Vector3i.MinAxis(a, b);
        Vector3i high = Vector3i.MaxAxis(a, b);
        int left = (size >> 1) + low.X;
        int back = (size >> 1) + low.Z;
        int right = (size >> 1) - high.X;
        int front = (size >> 1) - high.Z;
        int shiftX = prng.Hash2dByte(cellX ^ 0x43, cellZ ^ 0x43);
        int shiftZ = prng.Hash2dByte(cellX ^ 0x61, cellZ ^ 0x61);
        shiftX = ((right + left) * shiftX >> 8) - left;
        shiftZ = ((front + back) * shiftZ >> 8) - back;
        int px = centerX + shiftX;
        int pz = centerZ + shiftZ;
        area = surfaceMap.GetArea(px, pz);
        int baseY = area.height;
        switch (biome)
        {
            case Biome.Cave:
                return result; // subterraneo
            case Biome.Exosphere:
            case Biome.ExosphereSpaceShips:
            {
                // Naves: o jogo as poe 20 blocos acima (y1 -= 20 no PlaceStructure).
                SurfaceProperties probe = area;
                Block below = surfaceGround.GenerateBlock(px, baseY - 1, pz, ref probe);
                if (below.data != 5 && below.type != BlockTypes.None)
                    return result;
                baseY += 20;
                break;
            }
            case Biome.WaterSurface:
            case Biome.LavaSea:
            case Biome.SpaceSwampSeaSurface:
            case Biome.WaterTown:
            case Biome.IceWaterTown:
            case Biome.IceWaterSurface:
            case Biome.SpaceSwampSeaTown:
                if (area.waterHeight < area.height)
                    return result;
                baseY = area.waterHeight;
                break;
            case Biome.ShallowSea:
            case Biome.SkyTown:
            case Biome.SpaceVisitorsTown:
            case Biome.IceShallowSea:
                if (area.biome != biome)
                    return result;
                break;
            default:
                SurfaceProperties ground = area;
                if (!surfaceGround.GenerateBlock(px, baseY - 1, pz, ref ground).IsSolid)
                    return result;
                break;
        }
        baseY += yadj;
        var center = new Vector3i(px, baseY, pz);
        Vector3i c0 = structure.StructSpace2ChunkSpace((sbyte)rotation, false, false, center, structure.min);
        Vector3i c1 = structure.StructSpace2ChunkSpace((sbyte)rotation, false, false, center, structure.max - new Vector3i(1, 0, 1));
        result.Structure = structure;
        result.BaseY = baseY;
        result.Rotation = (sbyte)rotation;
        result.Center = center;
        result.MinX = Mathf.Min(c0.X, c1.X);
        result.MaxX = Mathf.Max(c0.X, c1.X);
        result.MinZ = Mathf.Min(c0.Z, c1.Z);
        result.MaxZ = Mathf.Max(c0.Z, c1.Z);
        decisions[key] = result;
        return result;
    }

    // Perfil da estrutura: para cada coluna, o topo e o fim de baixo do trecho que
    // desce dele (relativos a base) e o bloco do topo. A estrutura e montada uma vez
    // sem rotacao num array 32x32x32, com o topo no y 31.
    private Profile ProfileOf(CompressedStructure structure)
    {
        if (profiles.TryGetValue(structure, out Profile profile))
            return profile;
        profile = new Profile();
        System.Array.Clear(slab, 0, slab.Length);
        int centerY = 31 - (structure.max.Y - 1);
        int centerX = 16 - (structure.min.X + structure.max.X) / 2;
        int centerZ = 16 - (structure.min.Z + structure.max.Z) / 2;
        profile.Center = new Vector3i(centerX, centerY, centerZ);
        structure.Place(slab, 0, false, false, profile.Center);
        var tops = new short[1024];
        var bottoms = new short[1024];
        var blocks = new Block[1024];
        bool any = false;
        for (int lx = 0; lx < 32; lx++)
        for (int lz = 0; lz < 32; lz++)
        {
            int index = lx + (lz << 5);
            tops[index] = short.MinValue;
            for (int ly = 31; ly >= 0; ly--)
            {
                Block placed = slab[lx, ly, lz];
                if (!Counts(placed))
                    continue;
                int run = ly;
                while (run > 0 && Counts(slab[lx, run - 1, lz]))
                    run--;
                tops[index] = (short)(ly - centerY);
                bottoms[index] = (short)(run - centerY);
                blocks[index] = placed;
                any = true;
                break;
            }
        }
        if (any)
        {
            profile.Tops = tops;
            profile.Bottoms = bottoms;
            profile.Blocks = blocks;
        }
        profiles[structure] = profile;
        return profile;
    }
    // ------------------------------------------------------------ catalogo

    // Exporta o catalogo de estruturas do mundo (para testes fora do jogo).
    public static string Export(IChunkGenerator generator, string path)
    {
        object found = null;
        foreach (var field in generator.GetType().GetFields(Any))
        {
            if (field.GetValue(generator) is StructureIndex structureIndex)
            {
                found = structureIndex;
                break;
            }
        }
        if (!(found is StructureIndex catalog))
            return "sem catalogo de estruturas";
        if (!(typeof(StructureIndex).GetField("structures", Any)?.GetValue(catalog) is List<CompressedStructure>[,] lists))
            return "catalogo em formato desconhecido";
        var ids = new Dictionary<CompressedStructure, int>();
        var order = new List<CompressedStructure>();
        foreach (var list in lists)
        {
            foreach (var structure in list)
            {
                if (structure != null && !ids.ContainsKey(structure))
                {
                    ids[structure] = order.Count;
                    order.Add(structure);
                }
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        using (var writer = new BinaryWriter(File.Create(path)))
        {
            writer.Write(order.Count);
            foreach (var structure in order)
            {
                using (var buffer = new MemoryStream())
                {
                    using (var inner = new BinaryWriter(buffer, System.Text.Encoding.UTF8, true))
                        structure.Serialize(inner);
                    writer.Write((int)buffer.Length);
                    writer.Write(buffer.ToArray());
                }
            }
            writer.Write(lists.GetLength(0));
            writer.Write(lists.GetLength(1));
            for (int b = 0; b < lists.GetLength(0); b++)
            for (int l = 0; l < lists.GetLength(1); l++)
            {
                var list = lists[b, l];
                writer.Write(list.Count);
                foreach (var structure in list)
                    writer.Write(structure != null ? ids[structure] : -1);
            }
        }
        return order.Count + " estruturas exportadas";
    }

    private struct Top
    {
        public int Y;
        public int Bottom;
        public Block Block;
    }

    private sealed class Profile
    {
        public Vector3i Center;
        public short[] Tops;
        public short[] Bottoms;
        public Block[] Blocks;
    }

    private sealed class Decision
    {
        public CompressedStructure Structure;
        public int BaseY;
        public sbyte Rotation;
        public Vector3i Center;
        public int MinX, MaxX, MinZ, MaxZ;
    }
}

