using System;
using HarmonyLib;

// Sistema de nivel do personagem:
// - sem o limite de nivel 199;
// - XP por nivel segue a curva do jogo ate um teto fixo (XpCap) e depois fica fixo;
// - 3 pontos de habilidade por nivel, sempre (o jogo dava 1/2/3/2/1);
// - uma vez por personagem, completa os pontos que ele teria com a regra nova.
internal static class LevelTweaks
{
    // Calculado por ProgressionRules: o nivel em que a arvore de habilidades fica completa.
    public static int MaxLevel = 100000;
    public const int PointsPerLevel = 3;
    public static int XpCap = 5000;
    private const string BonusKey = "BSMod Level Points Bonus";

    public static void Install(BepInEx.Logging.ManualLogSource log, int xpCap)
    {
        XpCap = Math.Max(10, xpCap);
        var h = new Harmony("blockstory.terrain.renderer.level-tweaks");
        var e = typeof(Experience);
        Patch(h, log, AccessTools.Method(e, "Awake"), nameof(RaiseCap), null);
        Patch(h, log, AccessTools.Method(e, "ReloadFromCharPrefs"), nameof(RaiseCap), null);
        Patch(h, log, AccessTools.Method(e, "CalculateMaxExp"), null, nameof(CapExp));
        Patch(h, log, AccessTools.Method(e, "AddjustCurrentExperience"), nameof(BeforeXp), nameof(AfterXp));
        Patch(h, log, AccessTools.Method(e, "LvlDown"), nameof(LevelDown), null);
        Patch(h, log, AccessTools.Method(typeof(StatsCollector), "CalculateSkillPoints"), null, nameof(TotalPoints));
        Patch(h, log, AccessTools.Method(typeof(StatsCollector), "InitFromCharPrefs"), null, nameof(GrantMissing));
    }

    private static void Patch(Harmony h, BepInEx.Logging.ManualLogSource log, System.Reflection.MethodBase m, string pre, string post)
    {
        try
        {
            if (m == null) { log.LogWarning("LevelTweaks: metodo nao encontrado"); return; }
            h.Patch(m,
                prefix: pre == null ? null : new HarmonyMethod(typeof(LevelTweaks), pre),
                postfix: post == null ? null : new HarmonyMethod(typeof(LevelTweaks), post));
        }
        catch (Exception ex) { log.LogWarning("LevelTweaks: " + m + ": " + ex.Message); }
    }

    private static void RaiseCap(Experience __instance) { __instance.maxLvl = MaxLevel; }

    private static void CapExp(ref int __result) { if (__result > XpCap || __result <= 0) __result = XpCap; }

    // Ao subir de nivel o jogo soma 1/2/3/2/1 pontos; aqui troca por 3 por nivel.
    private static void BeforeXp(Experience __instance, out int[] __state)
    {
        __instance.maxLvl = MaxLevel;
        __state = new[] { __instance.curLvl, __instance.stats != null ? __instance.stats.skillPoints : 0 };
    }

    private static void AfterXp(Experience __instance, int[] __state)
    {
        int gained = __instance.curLvl - __state[0];
        if (gained > 0 && __instance.stats != null)
        {
            __instance.stats.skillPoints = __state[1] + gained * PointsPerLevel;
            __instance.stats.CollectStats();
        }
    }

    // Hardcore (perde um nivel ao morrer): tira os mesmos 3 pontos que o nivel deu.
    private static bool LevelDown(Experience __instance)
    {
        var tr = Traverse.Create(__instance);
        if (__instance.curLvl > 0)
        {
            __instance.ReduceStat(PointsPerLevel);
            __instance.curLvl--;
            tr.Property("maxExp").SetValue(tr.Method("CalculateMaxExp", __instance.curLvl).GetValue<int>());
            tr.Field("OnLevelUp").GetValue<Action<int>>()?.Invoke(__instance.curLvl);
            tr.Field("LvlUpAction").GetValue<Action>()?.Invoke();
        }
        __instance.curExp = 0;
        __instance.Save();
        return false;
    }

    // Total que o personagem deveria ter (usado no reset de habilidades).
    private static void TotalPoints(StatsCollector __instance, ref int __result)
    {
        int level = Traverse.Create(__instance).Field("experience").GetValue<Experience>()?.curLvl
                    ?? CharPrefs.Current().GetInt("Current Level", 0);
        __result = 5 + level * PointsPerLevel + CharPrefs.Current().GetInt("Purchased Skill Points", 0);
    }

    // Pontos que o jogo original deu ao subir ate este nivel.
    private static int OriginalEarned(int level)
    {
        int n = 0;
        for (int l = 0; l < level; l++)   // l = nivel antes de subir
            n += l < 10 ? 1 : l < 30 ? 2 : l < 60 ? 3 : l < 100 ? 2 : l < 198 ? 1 : l < 199 ? 20 : 3;
        return n;
    }

    // Uma vez por personagem: soma a diferenca entre a regra nova e a antiga.
    private static void GrantMissing(StatsCollector __instance)
    {
        var prefs = CharPrefs.Current();
        if (prefs.HasKey(BonusKey))
            return;
        int level = prefs.GetInt("Current Level", 0);
        int bonus = Math.Max(0, level * PointsPerLevel - OriginalEarned(level));
        prefs.SetInt(BonusKey, bonus);
        if (bonus > 0)
        {
            __instance.skillPoints += bonus;
            __instance.Save();
        }
    }
}
