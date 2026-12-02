using System;
using HarmonyLib;

// Fornalha e bigorna: troca os timers de "jogo de celular" por 5 segundos.
// Fornalha: o timer roda 5 s e, ao terminar, funde o lote inteiro pelo mesmo caminho do
//   botao "acelerar" do jogo (OnPurchase -> Craft(maxCraftAmount)), entao o gasto de
//   combustivel e material e exatamente o do jogo original (1 combustivel por item).
// Bigorna: o conserto inteiro leva 5 s.
internal static class FastTimers
{
    private const double Minutes = 5.0 / 60.0;

    public static void Install(BepInEx.Logging.ManualLogSource log)
    {
        var h = new Harmony("blockstory.terrain.renderer.fast-timers");
        var t = typeof(CraftingOutputSlotSpeedUp);
        TryPatch(h, log, AccessTools.PropertyGetter(t, "FuelSpeedMultiplier"), null, nameof(FurnaceSpeed));
        TryPatch(h, log, AccessTools.Method(t, "OnComplete"), nameof(FurnaceComplete), null);
        TryPatch(h, log, AccessTools.Method(t, "CalculateMaxCraftTime"), null, nameof(FurnaceDisplay));
        TryPatch(h, log, AccessTools.Method(t, "PostNotification"), nameof(FurnaceNotify), null);
        TryPatch(h, log, AccessTools.PropertyGetter(typeof(RepairSlot.ConsumableItem), "minutesPerTick"), null, nameof(TickMinutes));
        TryPatch(h, log, AccessTools.PropertyGetter(typeof(RepairSlot), "ConsumptionTime"), null, nameof(RepairTime));
        TryPatch(h, log, AccessTools.Method(typeof(RepairSlot), "ActivateRepairTick"), nameof(RepairAll), null);
    }

    private static void TryPatch(Harmony h, BepInEx.Logging.ManualLogSource log, System.Reflection.MethodBase m, string pre, string post)
    {
        try
        {
            if (m == null) { log.LogWarning("FastTimers: metodo nao encontrado"); return; }
            h.Patch(m,
                prefix: pre == null ? null : new HarmonyMethod(typeof(FastTimers), pre),
                postfix: post == null ? null : new HarmonyMethod(typeof(FastTimers), post));
        }
        catch (Exception e) { log.LogWarning("FastTimers: " + m + ": " + e.Message); }
    }

    // Um ciclo = 5 s (finalTime = start + recipe.minutes / multiplicador).
    private static void FurnaceSpeed(CraftingOutputSlotSpeedUp __instance, ref double __result)
    {
        var recipe = Traverse.Create(__instance).Field("currentRecipe").GetValue<Recipe>();
        if (recipe != null && recipe.minutes > 0) __result = recipe.minutes / Minutes;
    }

    // Fim dos 5 s: funde o lote inteiro de uma vez (caminho do "acelerar", sem diamantes).
    private static bool FurnaceComplete(CraftingOutputSlotSpeedUp __instance)
    {
        if (MultiplayerSessionSettings.IsMultiplayer) return true;   // servidor manda no tempo
        var tr = Traverse.Create(__instance);
        if (tr.Field("available").GetValue<InvGameItem>() == null) return true;
        if (DateTime.Now < tr.Property("finalTime").GetValue<DateTime>()) return true;
        tr.Method("CalculateMaxCraftTime").GetValue();
        if (tr.Field("maxCraftAmount").GetValue<int>() <= 0) return true;
        tr.Method("OnPurchase").GetValue();
        return false;
    }

    // O contador/custo mostra o fim do timer de 5 s, nao 5 s x quantidade.
    private static void FurnaceDisplay(CraftingOutputSlotSpeedUp __instance)
    {
        var tr = Traverse.Create(__instance);
        if (tr.Field("maxCraftAmount").GetValue<int>() <= 0) return;
        // Sem receita (tiraram o minerio ou o combustivel) o jogo deixa a quantidade antiga: nao ha
        // o que mostrar, e o aviso de "terminou" quebraria no meio da retirada (o item sumia).
        if (tr.Field("currentRecipe").GetValue<Recipe>() == null || tr.Field("available").GetValue<InvGameItem>() == null) return;
        DateTime end = tr.Property("finalTime").GetValue<DateTime>();
        tr.Field("maxCraftTime").SetValue(end);
        __instance.speedUp.displayTime.finalTime = end;
    }

    // O aviso usa o nome do item pronto: sem item, so tira o aviso antigo.
    private static bool FurnaceNotify(CraftingOutputSlotSpeedUp __instance)
    {
        var tr = Traverse.Create(__instance);
        if (tr.Field("available").GetValue<InvGameItem>() != null) return true;
        tr.Field("maxCraftAmount").SetValue(0);
        tr.Field("RemoveCraftTime").GetValue<Action>()?.Invoke();
        return false;
    }

    private static void TickMinutes(ref double __result) { __result = Minutes; }

    // O timer mostrado = um unico tick de 5 s.
    private static void RepairTime(ref double __result) { if (__result > 0) __result = Minutes; }

    // Um tick conserta tudo que o material permite.
    private static bool RepairAll(RepairSlot __instance)
    {
        var t = Traverse.Create(__instance).Field("repairTick");
        t.SetValue(t.GetValue<DateTime>().AddMinutes(Minutes));
        int n = __instance.RepairCount;
        if (n > 0) __instance.Repair(n);
        return false;
    }
}
