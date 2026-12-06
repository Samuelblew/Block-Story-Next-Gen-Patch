using System;
using HarmonyLib;

// Drop especial (o item que so caia com o mob acima de um nivel, ex.: Aragog Eye no nivel 30).
// No balanceamento do mod o nivel nao muda a forca do mob (so a distancia do centro), entao:
//  - boss: o drop especial cai sempre;
//  - mob comum: o nivel pedido nunca passa do nivel maximo do mob (antes a Hydra e o Fuza
//    pediam um nivel que nunca tinham, e o drop nunca caia).
// Continua como no jogo: nao cai no Criativo.
internal static class SpecialLoot
{
    public static void Install(BepInEx.Logging.ManualLogSource log)
    {
        try
        {
            new Harmony("blockstory.terrain.renderer.specialloot").Patch(AccessTools.Method(typeof(Health), "DropLoot"),
                prefix: new HarmonyMethod(typeof(SpecialLoot), nameof(Before)));
        }
        catch (Exception e)
        {
            log.LogWarning("Drop especial: " + e.Message);
        }
    }

    private static void Before(Health __instance)
    {
        if (__instance.specialLoot == null)
            return;
        var behave = __instance.GetComponent<BehaviourController>();
        if (behave != null && behave.isBoss)
        {
            __instance.specialLootMobLvl = 0;
            return;
        }
        var lvl = __instance.GetComponent<MobLvl>();
        if (lvl != null && lvl.maxLvl > 0 && __instance.specialLootMobLvl > lvl.maxLvl)
            __instance.specialLootMobLvl = lvl.maxLvl;
    }
}
