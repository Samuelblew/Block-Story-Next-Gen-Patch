using System;
using HarmonyLib;
using UnityEngine;

// A bola escura embaixo dos mobs (Projector do jogo) some enquanto o renderizador do mod
// esta ligado: ele ja faz a sombra de verdade. Com o renderizador desligado ela volta.
internal static class BlobShadows
{
    private static bool hidden;
    private static System.Reflection.MethodInfo enable, disable;

    public static void Install(BepInEx.Logging.ManualLogSource log)
    {
        try
        {
            enable = AccessTools.Method(typeof(Shadow), "EnableShadow");
            disable = AccessTools.Method(typeof(Shadow), "DisableShadow");
            new Harmony("blockstory.terrain.renderer.blobs").Patch(enable, prefix: new HarmonyMethod(typeof(BlobShadows), nameof(Allow)));
        }
        catch (Exception e)
        {
            log.LogWarning("Sombra redonda: " + e.Message);
        }
    }

    private static bool Allow() => !hidden;

    public static void Set(bool hide)
    {
        if (hidden == hide || enable == null || disable == null)
            return;
        hidden = hide;
        foreach (var s in UnityEngine.Object.FindObjectsByType<Shadow>(FindObjectsInactive.Exclude))
        {
            if (hide)
                disable.Invoke(s, null);
            else if (GameSettings.shadowsActive)
                enable.Invoke(s, null);
        }
    }
}
