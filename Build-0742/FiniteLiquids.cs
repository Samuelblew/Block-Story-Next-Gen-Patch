using System;
using System.Collections.Generic;
using Blocksters.MathLib;
using Blocksters.Terrain.chunk;
using HarmonyLib;
using UnityEngine;

// Liquido estilo Minecraft (agua, lava, pantano) ligado ao jogo. Regras em FluidRules.
// - data do bloco: 0 = fonte do mapa; 0x8000|8 = fonte (balde, fonte infinita);
//   0x8000|0x4000|nivel = corrente (0x2000 = caindo). Data antigo do jogo (50, 185...)
//   e enchente da logica original: conta como corrente fraca e seca se nao tiver fonte.
// - Quebrar ou colocar bloco perto de liquido so "acorda" o liquido; nao enche mais
//   o buraco nem reacende os vizinhos com energia 255.
// - O jogo grava blocos num worker em segundo plano. Para nao ler o mundo antigo e
//   duplicar ou sumir com agua, guardamos o que escrevemos ate o worker confirmar.
// - Multiplayer continua com a logica original.
internal static class FiniteLiquids
{
    private const ushort FiniteBit = 0x8000;
    private const ushort FlowBit = 0x4000;
    private const ushort FallBit = 0x2000;
    private const int PendingMs = 1500;

    private static BepInEx.Logging.ManualLogSource log;
    private static bool inRandomTick;
    [ThreadStatic] private static bool suppressConfirm;
    private static bool reportedError;
    private static int statSteps, statWakes, statDigs, statLastLog;

    // Rastreamento (diagnostico): grava em BepInEx\LiquidTrace.log o que acontece logo
    // depois de mexer num bloco perto de liquido.
    private static int traceUntil, traceLines;
    private static System.IO.StreamWriter trace;

    private static string Raw(Block b) => b.type == null ? "?" : (b.type.name + ":" + b.data.ToString("X"));

    private static void Trace(string line)
    {
        if (traceLines > 4000 || Environment.TickCount - traceUntil > 0)
            return;
        try
        {
            if (trace == null)
            {
                trace = new System.IO.StreamWriter(System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "LiquidTrace.log"), false);
                trace.AutoFlush = true;
            }
            traceLines++;
            trace.WriteLine($"{Time.frameCount} {line}");
        }
        catch { }
    }

    private static string Around(GameWorld w, int x, int y, int z) =>
        $"c={Raw(w.Read(x, y, z))} +x={Raw(w.Read(x + 1, y, z))} -x={Raw(w.Read(x - 1, y, z))} " +
        $"+z={Raw(w.Read(x, y, z + 1))} -z={Raw(w.Read(x, y, z - 1))} up={Raw(w.Read(x, y + 1, z))} dn={Raw(w.Read(x, y - 1, z))}";

    private struct Pending { public Block Block; public int Until; }
    private static readonly Dictionary<long, Pending> pending = new Dictionary<long, Pending>();
    private static readonly object pendingLock = new object();

    private static AccessTools.FieldRef<TerrainLoader, Dictionary<Vector3i, ChunkLoader>> chunkMap;
    private static Action<ChunkLoader, int, int, int, Block> blockUpdated;

    public static void Install(BepInEx.Logging.ManualLogSource logger)
    {
        log = logger;
        mainThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
        var h = new Harmony("blockstory.terrain.renderer.finite-liquids");
        try
        {
            chunkMap = AccessTools.FieldRefAccess<TerrainLoader, Dictionary<Vector3i, ChunkLoader>>("chunkMap");
            blockUpdated = AccessTools.MethodDelegate<Action<ChunkLoader, int, int, int, Block>>(
                AccessTools.Method(typeof(ChunkLoader), "blockUpdated"));
        }
        catch (Exception e)
        {
            log.LogWarning("Liquidos finitos desligados: " + e.Message);
            return;
        }

        var flowArgs = new[] { typeof(IWorld), typeof(int), typeof(int), typeof(int), typeof(Dictionary<Vector3i, Block>) };
        Patch(h, AccessTools.Method(typeof(WaterBlock), "Flow", flowArgs), nameof(FlowPrefix), null);
        Patch(h, AccessTools.Method(typeof(LavaBlock), "Flow", flowArgs), nameof(FlowPrefix), null);
        Patch(h, AccessTools.Method(typeof(SwampBlock), "Flow", flowArgs), nameof(FlowPrefix), null);
        Patch(h, AccessTools.Method(typeof(WaterBlock), "ExtinguishAt", flowArgs), nameof(ExtinguishPrefix), null);
        Patch(h, AccessTools.Method(typeof(Digger), "CheckForPhisics"), nameof(PhysicsPrefix), null);
        Patch(h, AccessTools.Method(typeof(Digger), "CheckForLiquid"), nameof(LiquidPrefix), null);
        Patch(h, AccessTools.Method(typeof(BucketPlacer), "PlaceBlock",
            new[] { typeof(IWorld), typeof(Vector3i), typeof(GameObject) }), null, nameof(BucketPostfix));
        Patch(h, AccessTools.Method(typeof(ChunkLoader), "blockUpdated"), null, nameof(ConfirmPostfix));
        // Escritas do proprio jogo (colocar/cavar/explosao) tambem vao para a memoria de
        // escritas pendentes: o worker do jogo grava depois, e a agua acordada logo em
        // seguida precisa enxergar o bloco novo (senao "ve" a passagem ainda aberta).
        Patch(h, AccessTools.Method(typeof(PriorityWorld), "set_Item",
            new[] { typeof(int), typeof(int), typeof(int), typeof(Block) }), null, nameof(WorldSetPostfix));
        Patch(h, AccessTools.Method(typeof(PriorityWorld), "Modify",
            new[] { typeof(Dictionary<Vector3i, Block>), typeof(Action) }), null, nameof(WorldModifyPostfix));
        try
        {
            h.Patch(AccessTools.Method(typeof(ChunkLoader), "Load"),
                prefix: new HarmonyMethod(typeof(FiniteLiquids), nameof(LoadPrefix)),
                postfix: new HarmonyMethod(typeof(FiniteLiquids), nameof(LoadPostfix)));
        }
        catch (Exception e) { log.LogWarning("Liquidos finitos: Load: " + e.Message); }
        FiniteWaterMesh.Install(h, log);

        var randomTick = AccessTools.Method(typeof(ChunkLoader), "Tick",
            new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(Dictionary<Vector3i, Block>) });
        if (randomTick != null)
            h.Patch(randomTick, prefix: new HarmonyMethod(typeof(FiniteLiquids), nameof(RandomTickStart)),
                finalizer: new HarmonyMethod(typeof(FiniteLiquids), nameof(RandomTickEnd)));
    }

    private static void Patch(Harmony h, System.Reflection.MethodBase m, string pre, string post)
    {
        try
        {
            if (m == null) { log.LogWarning("Liquidos finitos: metodo nao encontrado"); return; }
            h.Patch(m,
                prefix: pre == null ? null : new HarmonyMethod(typeof(FiniteLiquids), pre),
                postfix: post == null ? null : new HarmonyMethod(typeof(FiniteLiquids), post));
        }
        catch (Exception e) { log.LogWarning("Liquidos finitos: " + m + ": " + e.Message); }
    }

    private static bool Active => !MultiplayerSessionSettings.IsMultiplayer;

    private static int LiquidOf(Block b)
    {
        ushort id = b.id;
        if (id == BlockTypes.Water.id) return FluidRules.Water;
        if (id == BlockTypes.Lava.id) return FluidRules.Lava;
        if (id == BlockTypes.Swamp.id) return FluidRules.Swamp;
        return -1;
    }

    private static BlockType TypeOf(byte liquid) =>
        liquid == FluidRules.Lava ? BlockTypes.Lava : liquid == FluidRules.Swamp ? BlockTypes.Swamp : BlockTypes.Water;

    public static Block FullBlock(BlockType type) => new Block(type, (ushort)(FiniteBit | FluidRules.Max));

    private static Cell Decode(Block b, byte liquid)
    {
        ushort data = b.data;
        if (data == 0)
            return Cell.SourceOf(liquid);
        if ((data & FiniteBit) == 0)
            return Cell.Flow(liquid, 1, false);   // enchente da logica antiga
        int level = Mathf.Clamp(data & 0xF, 1, FluidRules.Max);
        if ((data & FlowBit) == 0 && level == FluidRules.Max)
            return Cell.SourceOf(liquid);
        return Cell.Flow(liquid, level, (data & FallBit) != 0);
    }

    private static ushort Encode(Cell c)
    {
        if (c.Source)
            return (ushort)(FiniteBit | FluidRules.Max);
        return (ushort)(FiniteBit | FlowBit | (c.Falling ? FallBit : 0) | c.Level);
    }

    // ---------- adaptador do mundo ----------

    private sealed class GameWorld : IFluidWorld
    {
        public IWorld World;
        public Dictionary<Vector3i, Block> Changes;

        public int Now => Environment.TickCount;

        public Block Read(int x, int y, int z)
        {
            if (Changes != null && Changes.TryGetValue(new Vector3i(x, y, z), out Block c))
                return c;
            long k = FluidRules.Key(x, y, z);
            lock (pendingLock)
            {
                if (pending.TryGetValue(k, out Pending p))
                {
                    if (p.Until - Environment.TickCount > 0)
                        return p.Block;
                    pending.Remove(k);
                }
            }
            return World[x, y, z];
        }

        public Cell Get(int x, int y, int z)
        {
            Block b = Read(x, y, z);
            BlockType t = b.type;
            if (t == null || t == BlockTypes.Unknown)
                return Cell.Wall;
            if (t.air)
                return Cell.Air;
            int liquid = LiquidOf(b);
            if (liquid < 0)
                return Cell.Wall;
            return Decode(b, (byte)liquid);
        }

        public void Set(int x, int y, int z, Cell cell)
        {
            Block b = cell.Kind == CellKind.Liquid
                ? new Block(TypeOf(cell.Liquid), Encode(cell))
                : AirBlock.GetAirBlock(World, x, y, z);
            Write(x, y, z, b);
        }

        public void Harden(int x, int y, int z, bool obsidian) =>
            Write(x, y, z, new Block(obsidian ? BlockTypes.Obsidian : BlockTypes.Rock));

        private void Write(int x, int y, int z, Block b)
        {
            Trace($"   grava {x},{y},{z} {Raw(b)}");
            if (FiniteWaterMesh.PartialLevel(b) > 0)
                FiniteWaterMesh.NoteChunkAt(x, y, z);
            Remember(x, y, z, b);
            if (Changes != null)
                Changes[new Vector3i(x, y, z)] = b;
            else
                World[x, y, z] = b;
        }

        public void Wake(int x, int y, int z) { statWakes++; WakeAt(x, y, z, Read(x, y, z)); }
    }

    private static readonly GameWorld ctx = new GameWorld();

    private static void Remember(int x, int y, int z, Block b)
    {
        lock (pendingLock)
        {
            if (pending.Count > 8192)
            {
                int now = Environment.TickCount;
                var old = new List<long>();
                foreach (var kv in pending)
                    if (kv.Value.Until - now <= 0)
                        old.Add(kv.Key);
                foreach (long k in old)
                    pending.Remove(k);
            }
            pending[FluidRules.Key(x, y, z)] = new Pending { Block = b, Until = Environment.TickCount + PendingMs };
        }
    }

    private static void WakeAt(int x, int y, int z, Block b)
    {
        TerrainLoader terrain = TerrainLoader.instance;
        if (terrain == null)
            return;
        var map = chunkMap(terrain);
        if (map == null || !map.TryGetValue(new Vector3i(x & ~31, y & ~31, z & ~31), out ChunkLoader loader) || loader == null)
        {
            Trace($"   SEM LOADER para {x},{y},{z} (chunks no mapa: {map?.Count})");
            return;
        }
        Trace($"   wake {x},{y},{z} loader={loader.name} ativo={loader.isActiveAndEnabled}");
        suppressConfirm = true;
        try { blockUpdated(loader, x & 31, y & 31, z & 31, b); }
        finally { suppressConfirm = false; }
    }

    private static GameWorld Context(IWorld world, Dictionary<Vector3i, Block> changes)
    {
        ctx.World = world;
        ctx.Changes = changes;
        return ctx;
    }

    // ---------- patches ----------

    private static bool FlowPrefix(IWorld world, int x, int y, int z, Dictionary<Vector3i, Block> changes)
    {
        if (!Active)
            return true;
        if (!CreativeOptions.LiquidsFlow)
            return false;
        statSteps++;
        int now = Environment.TickCount;
        if (now - statLastLog > 10000)
        {
            statLastLog = now;
            log.LogInfo($"Liquidos: {statSteps} ticks, {statWakes} acordados, {statDigs} blocos mexidos perto, " +
                $"{FluidRules.StatSpread} espalhou, {FluidRules.StatDecay} baixou/secou, {FluidRules.StatSources} fontes novas.");
        }
        try
        {
            if (!inRandomTick && Environment.TickCount - traceUntil <= 0)
            {
                GameWorld tw = Context(world, changes);
                Trace($"TICK {x},{y},{z} {Around(tw, x, y, z)}");
                int before = FluidRules.StatDecay + FluidRules.StatSpread;
                FluidRules.Step(tw, x, y, z, false);
                Trace($"   -> mudancas {FluidRules.StatDecay + FluidRules.StatSpread - before}, agora c={Raw(tw.Read(x, y, z))}");
                return false;
            }
            FluidRules.Step(Context(world, changes), x, y, z, inRandomTick);
        }
        catch (Exception e)
        {
            if (!reportedError) { reportedError = true; log.LogError("Liquidos finitos: " + e); }
        }
        return false;
    }

    // A agua "apagava" a lava so limpando um bit do data (a lava continuava lava e
    // perdia a energia). Agora quem trata lava + agua e FluidRules (vira pedra).
    private static bool ExtinguishPrefix(IWorld world, int x, int y, int z, Dictionary<Vector3i, Block> changes)
    {
        if (!Active)
            return true;
        return LiquidOf(Context(world, changes).Read(x, y, z)) != FluidRules.Lava;
    }

    // Original: areia vizinha cai e todo liquido vizinho recebe energia 255.
    // Aqui: areia igual; liquido so e acordado (acido mantem o comportamento antigo).
    private static bool PhysicsPrefix(IWorld world, Vector3i currentBlock)
    {
        if (!Active)
            return true;
        GameWorld w = Context(world, null);
        statDigs++;
        traceUntil = Environment.TickCount + 8000;
        Trace($"MEXEU {currentBlock.X},{currentBlock.Y},{currentBlock.Z} mundo={Raw(world[currentBlock.X, currentBlock.Y, currentBlock.Z])} visto={Raw(w.Read(currentBlock.X, currentBlock.Y, currentBlock.Z))}");
        for (int d = 0; d < 6; d++)
        {
            int x = currentBlock.X + (d == 0 ? 1 : d == 1 ? -1 : 0);
            int y = currentBlock.Y + (d == 4 ? 1 : d == 5 ? -1 : 0);
            int z = currentBlock.Z + (d == 2 ? 1 : d == 3 ? -1 : 0);
            Block b = world[x, y, z];
            if (b.IsPhysicSand)
            {
                world[x, y, z] = new Block(b.type, PhysicsSandData.SetFalling(b.data));
                continue;
            }
            if (!CreativeOptions.LiquidsFlow)
                continue;
            if (b.id == BlockTypes.Acid.id)
                world[x, y, z] = new Block(b.type, 255);
            else if (LiquidOf(b) >= 0)
            {
                Trace($"  acorda {x},{y},{z} {Raw(b)}");
                w.Wake(x, y, z);
            }
        }
        return false;
    }

    // Original: o buraco cavado ao lado de liquido virava liquido 255 na hora.
    // Aqui o buraco fica vazio e o liquido vizinho escorre para ele (se tiver volume).
    private static bool LiquidPrefix(IWorld world, Vector3i currentBlock, ref bool __result)
    {
        if (!Active || !CreativeOptions.LiquidsFlow)
            return true;
        for (int d = 0; d < 5; d++)
        {
            int x = currentBlock.X + (d == 0 ? 1 : d == 1 ? -1 : 0);
            int y = currentBlock.Y + (d == 4 ? 1 : 0);
            int z = currentBlock.Z + (d == 2 ? 1 : d == 3 ? -1 : 0);
            if (world[x, y, z].id == BlockTypes.Acid.id)
                return true;
        }
        __result = false;
        return false;
    }

    // Balde: o liquido colocado e um bloco cheio de liquido finito.
    private static void BucketPostfix(BucketPlacer __instance, IWorld world, Vector3i placePos)
    {
        if (!Active || world == null)
            return;
        BlockType type = BlockTypes.GetByName(__instance.blocktype);
        if (type == null)
            return;
        Block b = FullBlock(type);
        if (LiquidOf(b) < 0)
            return;
        Remember(placePos.X, placePos.Y, placePos.Z, b);
        world[placePos.X, placePos.Y, placePos.Z] = b;
    }

    // O worker do jogo aplicou um bloco: se for o que escrevemos, para de lembrar.
    private static void ConfirmPostfix(ChunkLoader __instance, int lx, int ly, int lz, Block block)
    {
        if (suppressConfirm)
            return;
        Chunk chunk = __instance.chunk;
        if (chunk == null || LiquidOf(block) < 0 && !block.type.air && block.id != BlockTypes.Rock.id)
            return;
        long k = FluidRules.Key(chunk.wx + (lx & 31), chunk.wy + (ly & 31), chunk.wz + (lz & 31));
        lock (pendingLock)
        {
            if (pending.TryGetValue(k, out Pending p) && p.Block.id == block.id && p.Block.data == block.data)
                pending.Remove(k);
        }
    }

    private static void WorldSetPostfix(PriorityWorld __instance, int wx, int wy, int wz, Block value)
    {
        if (!Active)
            return;
        Remember(wx, wy, wz, value);
        NotifyNeighbors(__instance, wx, wy, wz);
    }

    private static void WorldModifyPostfix(PriorityWorld __instance, Dictionary<Vector3i, Block> blocks)
    {
        if (!Active || blocks == null)
            return;
        foreach (var kv in blocks)
            Remember(kv.Key.X, kv.Key.Y, kv.Key.Z, kv.Value);
        foreach (var kv in blocks)
            NotifyNeighbors(__instance, kv.Key.X, kv.Key.Y, kv.Key.Z);
    }

    // Como no Minecraft: toda escrita de bloco avisa os 6 vizinhos. Se algum for
    // liquido, ele recalcula (muitos "colocadores" do jogo nao chamam CheckForPhisics).
    private static readonly GameWorld notifyCtx = new GameWorld();
    private static int mainThread;

    private static void NotifyNeighbors(IWorld world, int x, int y, int z)
    {
        if (System.Threading.Thread.CurrentThread.ManagedThreadId != mainThread || !CreativeOptions.LiquidsFlow)
            return;
        notifyCtx.World = world;
        notifyCtx.Changes = null;
        for (int d = 0; d < 6; d++)
        {
            int nx = x + (d == 0 ? 1 : d == 1 ? -1 : 0);
            int ny = y + (d == 4 ? 1 : d == 5 ? -1 : 0);
            int nz = z + (d == 2 ? 1 : d == 3 ? -1 : 0);
            Block b = notifyCtx.Read(nx, ny, nz);
            if (LiquidOf(b) < 0)
                continue;
            if (d == 0 || Environment.TickCount - traceUntil <= 0)
            {
                traceUntil = Environment.TickCount + 8000;
                Trace($"ESCRITA {x},{y},{z} -> {Raw(notifyCtx.Read(x, y, z))}, acorda {nx},{ny},{nz} {Raw(b)}");
            }
            WakeAt(nx, ny, nz, b);
        }
    }

    private static void RandomTickStart() => inRandomTick = true;
    private static void RandomTickEnd() => inRandomTick = false;

    // Chunk carregado: liquido finito que estava escorrendo volta a escorrer.
    // O Load tambem roda a cada nova malha do mesmo chunk; so varre quando o chunk mudou.
    private static void LoadPrefix(ChunkLoader __instance, out Chunk __state) => __state = __instance.chunk;

    private static void LoadPostfix(ChunkLoader __instance, Chunk chunk, Chunk __state)
    {
        if (!Active || chunk == null || ReferenceEquals(chunk, __state) || !CreativeOptions.LiquidsFlow)
            return;
        try
        {
            suppressConfirm = true;
            bool partial = false;
            for (int lx = 0; lx < 32; lx++)
                for (int ly = 0; ly < 32; ly++)
                    for (int lz = 0; lz < 32; lz++)
                    {
                        Block b = chunk[lx, ly, lz];
                        if ((b.data & FiniteBit) == 0 || (b.data & FlowBit) == 0 || LiquidOf(b) < 0)
                            continue;
                        blockUpdated(__instance, lx, ly, lz, b);
                        partial |= FiniteWaterMesh.PartialLevel(b) > 0;
                    }
            if (partial)
                FiniteWaterMesh.NoteChunkAt(chunk.wx, chunk.wy, chunk.wz);
        }
        catch (Exception e)
        {
            if (!reportedError) { reportedError = true; log.LogError("Liquidos finitos (load): " + e); }
        }
        finally { suppressConfirm = false; }
    }
}
