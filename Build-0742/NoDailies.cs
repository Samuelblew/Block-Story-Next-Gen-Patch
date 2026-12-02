using System;
using HarmonyLib;

// Sem presente diario de login (coisa de jogo mobile): o componente sai no Start, como o
// jogo ja faz no modo criativo. As quests que eram diarias foram retrabalhadas em
// QuestRework (repetem por dia do jogo, nao do calendario).
internal static class NoDailies
{
    public static void Install(BepInEx.Logging.ManualLogSource log)
    {
        try
        {
            new Harmony("blockstory.terrain.renderer.nodailies").Patch(AccessTools.Method(typeof(DailyGifts), "Start"),
                prefix: new HarmonyMethod(typeof(NoDailies), nameof(GiftsPrefix)));
            log.LogInfo("Diarias: presente diario de login desligado.");
        }
        catch (Exception e)
        {
            log.LogWarning("Diarias: " + e.Message);
        }
    }

    private static bool GiftsPrefix(DailyGifts __instance)
    {
        UnityEngine.Object.Destroy(__instance);
        return false;
    }
}
