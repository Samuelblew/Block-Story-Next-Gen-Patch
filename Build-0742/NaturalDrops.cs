using System;
using HarmonyLib;

// Mob que morre sem o jogador (queda, lava, outro mob...) tambem solta os itens dele.
// So os itens: sem XP, sem conquista/contagem de morte e sem moeda.
internal static class NaturalDrops
{
    private static AccessTools.FieldRef<Health, bool> notified, playerKill;
    private static bool dropping;

    public static void Install(BepInEx.Logging.ManualLogSource log)
    {
        try
        {
            notified = AccessTools.FieldRefAccess<Health, bool>("deathNotified");
            playerKill = AccessTools.FieldRefAccess<Health, bool>("shouldDropLoot");
            var h = new Harmony("blockstory.terrain.renderer.naturaldrops");
            h.Patch(AccessTools.Method(typeof(Health), "NotifyDeath"),
                prefix: new HarmonyMethod(typeof(NaturalDrops), nameof(Before)),
                postfix: new HarmonyMethod(typeof(NaturalDrops), nameof(After)));
            h.Patch(AccessTools.Method(typeof(CoinLoot), "TryDropCoin"),
                prefix: new HarmonyMethod(typeof(NaturalDrops), nameof(AllowCoin)));
        }
        catch (Exception e)
        {
            log.LogWarning("Drop de morte natural: " + e.Message);
        }
    }

    private static void Before(Health __instance, out bool __state) => __state = !notified(__instance);

    private static void After(Health __instance, bool __state)
    {
        // Vida > 0 = mob so retirado do mapa (Dispawn), nao morreu. No multiplayer fica o do jogo.
        if (!__state || playerKill(__instance) || __instance.skipLootDrop || __instance is PetHealth ||
            __instance.GetHealth() > 0f || MultiplayerMobBridge.IsNetworkActive || __instance.loot == null)
            return;
        dropping = true;
        try { __instance.DropLoot(); }
        finally { dropping = false; }
    }

    private static bool AllowCoin() => !dropping;
}
