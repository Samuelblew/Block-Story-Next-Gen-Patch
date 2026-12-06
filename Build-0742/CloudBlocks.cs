using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Blocksters.Terrain.chunk;
using HarmonyLib;

// O bloco "Clouds" fica invisivel enquanto o renderizador do mod esta ligado (ele ja tem nuvens
// volumetricas). So a malha muda: o bloco continua no mundo e volta a aparecer no modo original.
internal static class CloudBlocks
{
    private static volatile bool hidden;
    private static BepInEx.Logging.ManualLogSource log;
    private static readonly FieldInfo ChunksField = AccessTools.Field(typeof(PriorityWorld), "chunks");
    private static readonly MethodInfo Queue = AccessTools.Method(typeof(PriorityWorld), "QueueFollowPlayer");

    public static void Install(BepInEx.Logging.ManualLogSource logger)
    {
        log = logger;
        try
        {
            var h = new Harmony("blockstory.terrain.renderer.cloudblocks");
            h.Patch(AccessTools.Method(typeof(BlockType), "GetSurface", new[] { typeof(BlockType), typeof(int) }),
                postfix: new HarmonyMethod(typeof(CloudBlocks), nameof(HideFace)));
            // Sem a neblina branca de "dentro da nuvem" quando o bloco nao aparece.
            h.Patch(AccessTools.Method(typeof(DayTimeManager), "Update"),
                transpiler: new HarmonyMethod(typeof(CloudBlocks), nameof(NoCloudFog)));
        }
        catch (Exception e)
        {
            log.LogWarning("Bloco de nuvem: " + e.Message);
        }
    }

    private static void HideFace(BlockType __instance, ref Surface __result)
    {
        if (hidden && __instance is CloudsBlock)
            __result = Surface.NONE;
    }

    private static BlockType FogBlock() => hidden ? null : BlockTypes.Clouds;

    private static IEnumerable<CodeInstruction> NoCloudFog(IEnumerable<CodeInstruction> code)
    {
        FieldInfo clouds = AccessTools.Field(typeof(BlockTypes), "Clouds");
        int found = 0;
        foreach (CodeInstruction c in code)
        {
            if (c.opcode == OpCodes.Ldsfld && Equals(c.operand, clouds))
            {
                c.opcode = OpCodes.Call;
                c.operand = AccessTools.Method(typeof(CloudBlocks), nameof(FogBlock));
                found++;
            }
            yield return c;
        }
        if (found != 1)
            log.LogWarning("Bloco de nuvem: neblina encontrada " + found + " vezes (esperado 1).");
    }

    public static void Set(bool hide)
    {
        if (hidden == hide)
            return;
        hidden = hide;
        var world = TerrainLoader.instance != null ? TerrainLoader.instance.world as PriorityWorld : null;
        if (world != null)
            ThreadPool.QueueUserWorkItem(_ => Remesh(world));
    }

    // Refaz a malha so dos chunks carregados que tem nuvem.
    private static void Remesh(PriorityWorld world)
    {
        try
        {
            foreach (Chunk c in (Chunk[,,])ChunksField.GetValue(world))
                if (c != null && !c.empty && HasCloud(c))
                    c.dirty = true;
            Queue.Invoke(world, null);
        }
        catch (Exception e)
        {
            log.LogWarning("Bloco de nuvem, malha: " + e.Message);
        }
    }

    private static bool HasCloud(Chunk c)
    {
        ushort id = BlockTypes.Clouds.id;
        for (int x = 0; x < 32; x++)
            for (int y = 0; y < 32; y++)
                for (int z = 0; z < 32; z++)
                    if (c[x, y, z].id == id)
                        return true;
        return false;
    }
}
