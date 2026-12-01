using System;
using System.Collections.Generic;
using System.Reflection;
using Blocksters.MathLib;
using Blocksters.Terrain.chunk;
using Blocksters.Terrain.renderer;
using HarmonyLib;
using UnityEngine;

// Desenho da agua/lava rasa (liquido finito com nivel < 8).
// A malha do jogo junta faces iguais de blocos vizinhos e so sabe desenhar cubos
// inteiros. Entao:
//  1. Na montagem da malha, as faces dos blocos rasos sao trocadas por "nada"
//     (GetSurfaceLight marca a celula, o SurfaceRun.Add seguinte recebe NONE).
//  2. Antes do MeshBuilder.Build, acrescentamos as faces dos blocos rasos com a
//     altura certa, pelo AddSolidFaceFloat do proprio jogo (mesmo formato de
//     vertice dos cubos, mesmo material). Tambem desenhamos o "degrau" entre um
//     bloco mais alto e um mais baixo, que o jogo esconderia (liquido com liquido).
internal static class FiniteWaterMesh
{
    [ThreadStatic] private static bool hideNext;

    private static readonly HashSet<long> chunksWithPartial = new HashSet<long>();
    private static readonly object setLock = new object();

    private static AccessTools.FieldRef<MeshBuilder, Chunk> builderChunk;
    private static readonly FieldInfo SurfacesField = typeof(BlockType).GetField("surfaces",
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    public static void Install(Harmony h, BepInEx.Logging.ManualLogSource log)
    {
        try
        {
            builderChunk = AccessTools.FieldRefAccess<MeshBuilder, Chunk>("chunk");
            var renderer = typeof(ChunkRendererRLE3);
            var run = AccessTools.TypeByName("Blocksters.Terrain.renderer.SurfaceRun");
            h.Patch(AccessTools.Method(renderer, "GetSurfaceLight"),
                postfix: new HarmonyMethod(typeof(FiniteWaterMesh), nameof(MarkCell)));
            h.Patch(AccessTools.Method(run, "Add"),
                prefix: new HarmonyMethod(typeof(FiniteWaterMesh), nameof(HideFace)));
            h.Patch(AccessTools.Method(typeof(MeshBuilder), "Build"),
                prefix: new HarmonyMethod(typeof(FiniteWaterMesh), nameof(AddPartialFaces)));
        }
        catch (Exception e)
        {
            log.LogWarning("Agua rasa (desenho) desligada: " + e.Message);
        }
    }

    // Corrente rasa (nao caindo, nivel < 8). Fonte e queda sao cubo cheio (o jogo desenha).
    public static int PartialLevel(Block b)
    {
        ushort data = b.data;
        if ((data & 0x8000) == 0 || (data & 0x2000) != 0)
            return 0;
        ushort id = b.id;
        if (id != BlockTypes.Water.id && id != BlockTypes.Lava.id && id != BlockTypes.Swamp.id)
            return 0;
        int level = Mathf.Clamp(data & 0xF, 1, FluidRules.Max);
        return level < FluidRules.Max ? level : 0;
    }

    private static long ChunkKey(Chunk c) => FluidRules.Key(c.wx >> 5, c.wy >> 5, c.wz >> 5);

    public static void NoteChunkAt(int x, int y, int z)
    {
        lock (setLock)
            chunksWithPartial.Add(FluidRules.Key(x >> 5, y >> 5, z >> 5));
    }

    private static void MarkCell(Chunk chunk, int x, int y, int z)
    {
        if (chunk == null || PartialLevel(chunk[x, y, z]) == 0)
            return;
        hideNext = true;
        lock (setLock)
            chunksWithPartial.Add(ChunkKey(chunk));
    }

    private static void HideFace(ref Surface s)
    {
        if (!hideNext)
            return;
        hideNext = false;
        s = Surface.NONE;
    }

    private static void AddPartialFaces(MeshBuilder __instance)
    {
        hideNext = false;
        Chunk chunk = builderChunk(__instance);
        if (chunk == null)
            return;
        lock (setLock)
            if (!chunksWithPartial.Contains(ChunkKey(chunk)))
                return;
        try
        {
            bool any = false;
            for (int x = 0; x < 32; x++)
                for (int y = 0; y < 32; y++)
                    for (int z = 0; z < 32; z++)
                    {
                        Block b = chunk[x, y, z];
                        int level = PartialLevel(b);
                        if (level == 0)
                            continue;
                        any = true;
                        DrawCell(__instance, chunk, b, level, x, y, z);
                    }
            if (!any)
                lock (setLock)
                    chunksWithPartial.Remove(ChunkKey(chunk));
        }
        catch (Exception)
        {
            // Nunca derrubar a montagem da malha do jogo.
        }
    }

    private static bool Opaque(Block b)
    {
        BlockType t = b.type;
        if (t == null || t == BlockTypes.Unknown)
            return true;
        return t.solid && t.cullOthers;
    }

    private static SurfaceLight LightOf(Block b)
    {
        BlockLight l = b.light;
        var c = new Color32((byte)(l.R * 4), (byte)(l.G * 4), (byte)(l.B * 4), (byte)(l.S * 4));
        return new SurfaceLight(c, c, c, c);
    }

    // Altura do liquido numa celula (0..1), -1 se nao for o mesmo liquido.
    private static float CellHeight(Chunk chunk, ushort id, int x, int y, int z, out bool covered)
    {
        covered = false;
        Block b = chunk[x, y, z];
        if (b.id != id)
            return -1f;
        if (chunk[x, y + 1, z].id == id)
        {
            covered = true;
            return 1f;
        }
        int p = PartialLevel(b);
        return p == 0 ? 1f : p / (float)(FluidRules.Max + 1);
    }

    // Canto (cx, cz) e compartilhado pelas celulas (cx-1..cx, cz-1..cz), como no Minecraft.
    private static float Corner(Chunk chunk, ushort id, int cx, int y, int cz)
    {
        float sum = 0f;
        int count = 0;
        for (int dx = -1; dx <= 0; dx++)
            for (int dz = -1; dz <= 0; dz++)
            {
                float h = CellHeight(chunk, id, cx + dx, y, cz + dz, out bool covered);
                if (covered)
                    return 1f;
                if (h < 0f)
                    continue;
                sum += h;
                count++;
            }
        return count > 0 ? sum / count : 0f;
    }

    private static void DrawCell(MeshBuilder mb, Chunk chunk, Block b, int level, int x, int y, int z)
    {
        var surfaces = SurfacesField.GetValue(b.type) as Surface[];
        if (surfaces == null || surfaces.Length < 6)
            return;
        ushort id = b.id;
        float c00 = y + Corner(chunk, id, x, y, z);
        float c01 = y + Corner(chunk, id, x, y, z + 1);
        float c11 = y + Corner(chunk, id, x + 1, y, z + 1);
        float c10 = y + Corner(chunk, id, x + 1, y, z);
        float x0 = x, x1 = x + 1, z0 = z, z1 = z + 1, y0 = y, y1 = y + 1;

        Block above = chunk[x, y + 1, z];
        if (above.id != id)
            Quad(mb, surfaces[0], 0, LightOf(above.type != null && above.type.air ? above : b),
                new Vector3(x0, c00, z0), new Vector3(x0, c01, z1), new Vector3(x1, c11, z1), new Vector3(x1, c10, z0));

        Block below = chunk[x, y - 1, z];
        if (below.id != id && !Opaque(below))
            Quad(mb, surfaces[1], 1, LightOf(below),
                new Vector3(x1, y0, z0), new Vector3(x1, y0, z1), new Vector3(x0, y0, z1), new Vector3(x0, y0, z0));

        for (int face = 2; face <= 5; face++)
        {
            Vector3i n = BlockFace.normal[face];
            Block nb = chunk[x + n.X, y, z + n.Z];
            if (nb.id == id)
            {
                // Vizinho cheio (fonte/queda, desenhado como cubo): o jogo esconde a face
                // dele virada para ca. Fecha o vao entre a nossa superficie e o topo dele.
                if (PartialLevel(nb) != 0)
                    continue;
                SurfaceLight lt = LightOf(b);
                switch (face)
                {
                    case 2: Quad(mb, surfaces[3], 3, lt, new Vector3(x0, c00, z0), new Vector3(x0, y1, z0), new Vector3(x0, y1, z1), new Vector3(x0, c01, z1)); break;
                    case 3: Quad(mb, surfaces[2], 2, lt, new Vector3(x1, c11, z1), new Vector3(x1, y1, z1), new Vector3(x1, y1, z0), new Vector3(x1, c10, z0)); break;
                    case 4: Quad(mb, surfaces[5], 5, lt, new Vector3(x1, c10, z0), new Vector3(x1, y1, z0), new Vector3(x0, y1, z0), new Vector3(x0, c00, z0)); break;
                    case 5: Quad(mb, surfaces[4], 4, lt, new Vector3(x0, c01, z1), new Vector3(x0, y1, z1), new Vector3(x1, y1, z1), new Vector3(x1, c11, z1)); break;
                }
                continue;
            }
            if (LiquidKind(nb) || Opaque(nb))
                continue;
            SurfaceLight sl = LightOf(nb);
            switch (face)
            {
                case 2: Quad(mb, surfaces[2], 2, sl, new Vector3(x0, y0, z1), new Vector3(x0, c01, z1), new Vector3(x0, c00, z0), new Vector3(x0, y0, z0)); break;
                case 3: Quad(mb, surfaces[3], 3, sl, new Vector3(x1, y0, z0), new Vector3(x1, c10, z0), new Vector3(x1, c11, z1), new Vector3(x1, y0, z1)); break;
                case 4: Quad(mb, surfaces[4], 4, sl, new Vector3(x0, y0, z0), new Vector3(x0, c00, z0), new Vector3(x1, c10, z0), new Vector3(x1, y0, z0)); break;
                case 5: Quad(mb, surfaces[5], 5, sl, new Vector3(x1, y0, z1), new Vector3(x1, c11, z1), new Vector3(x0, c01, z1), new Vector3(x0, y0, z1)); break;
            }
        }
    }

    private static bool LiquidKind(Block b)
    {
        BlockType t = b.type;
        return t != null && t.liquid;
    }

    private static void Quad(MeshBuilder mb, Surface s, int face, SurfaceLight light, Vector3 v0, Vector3 v1, Vector3 v2, Vector3 v3)
    {
        if (!s.Visible)
            return;
        mb.AddSolidFaceFloat(v0, v1, v2, v3, s, light, face);
    }
}
