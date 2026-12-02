using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

// Progressao sem "RPG de dano" (M3):
//  - Dano de espada, magia, arco e arma de fogo vem so da arma/municao e do bonus do
//    equipamento (ex.: armadura Amber +20 de espada). Pontos de nivel nao somam mais dano.
//  - Os botoes de dano na tela de habilidades nao fazem nada (nem a compra com diamante);
//    os pontos que o personagem ja tinha posto em dano voltam como pontos livres, uma vez.
//  - Vida e mana sobem por ponto ate um teto; o que passou do teto volta como ponto livre.
internal static class ProgressionRules
{
    private static BepInEx.Logging.ManualLogSource log;
    public static int HealthPointCap = 100;  // pontos (+10 cada)
    public static int ManaPointCap = 100;
    public static int BreathPointCap = 20;   // pontos (+5 s cada, base 30)
    public static int NeededPoints;          // pontos para completar a arvore (0 = ainda nao calculado)
    private const float PerPoint = 10f, BaseHealth = 100f, BaseMana = 100f, BaseBreath = 30f, BreathPerPoint = 5f;
    private const string RefundKey = "BSMod Damage Points Refunded";

    private static MethodInfo applyDamage, elementalMultiplier;
    private static float nextNotice;

    private static readonly InvStat.Identifier[] DamageStats =
    {
        InvStat.Identifier.SwordDamage, InvStat.Identifier.MagicDamage,
        InvStat.Identifier.BowDamage, InvStat.Identifier.GunDamage,
    };

    public static void Install(BepInEx.Logging.ManualLogSource logger, int healthCap, int manaCap, int breathCap)
    {
        log = logger;
        HealthPointCap = Math.Max(0, healthCap);
        ManaPointCap = Math.Max(0, manaCap);
        BreathPointCap = Math.Max(0, breathCap);
        applyDamage = AccessTools.Method(typeof(InvEffect), "ApplyDamage",
            new[] { typeof(GameObject), typeof(GameObject), typeof(InvBaseItem), typeof(float), typeof(float) });
        elementalMultiplier = AccessTools.Method(typeof(InvEffect), "ElementalMultiplier");
        var h = new Harmony("blockstory.terrain.renderer.progression");
        if (applyDamage != null && elementalMultiplier != null)
            Patch(h, AccessTools.Method(typeof(InvEffect), "ApplyDamageStat"), nameof(DamageStatPrefix));
        else
            log.LogWarning("Progressao: InvEffect.ApplyDamage nao encontrado; dano dos pontos continua.");
        Patch(h, AccessTools.Method(typeof(SwordHitZone), "MagicBonus"), nameof(SwordMagicBonus));
        Patch(h, AccessTools.Method(typeof(LucidDreamSword), "DarkMagicBonus"), nameof(LucidMagicBonus));
        var s = typeof(StatsCollector);
        foreach (string m in new[] { "SwordAttackLevelUp", "SwordAttackPurchase", "BowAttackLevelUp", "BowAttackPurchase",
                                     "GunAttackLevelUp", "GunAttackPurchase", "MagicAttackLevelUp", "MagicAttackPurchase" })
            Patch(h, AccessTools.Method(s, m), nameof(DamageSkillPrefix));
        Patch(h, AccessTools.Method(s, "HealthLevelUp"), nameof(HealthCapPrefix));
        Patch(h, AccessTools.Method(s, "HealthPurchase"), nameof(HealthCapPrefix));
        Patch(h, AccessTools.Method(s, "ManaLevelUp"), nameof(ManaCapPrefix));
        Patch(h, AccessTools.Method(s, "ManaPurchase"), nameof(ManaCapPrefix));
        Patch(h, AccessTools.Method(s, "BreathSkillLevelUp"), nameof(BreathCapPrefix));
        Patch(h, AccessTools.Method(s, "BreathSkillPurchase"), nameof(BreathCapPrefix));
        try
        {
            h.Patch(AccessTools.Method(s, "CollectStats"), postfix: new HarmonyMethod(typeof(ProgressionRules), nameof(CollectStatsPostfix)));
        }
        catch (Exception ex) { log.LogWarning("Progressao: CollectStats: " + ex.Message); }

        var go = new GameObject("Block Story mod progressao");
        UnityEngine.Object.DontDestroyOnLoad(go);
        go.hideFlags = HideFlags.HideAndDontSave;
        go.AddComponent<ProgressionRefund>();
        log.LogInfo($"Progressao: dano so da arma; vida ate {BaseHealth + HealthPointCap * PerPoint}, mana ate {BaseMana + ManaPointCap * PerPoint}, folego ate {BaseBreath + BreathPointCap * BreathPerPoint} pelos pontos.");
    }

    private static void Patch(Harmony h, MethodBase m, string pre)
    {
        try
        {
            if (m == null) { log.LogWarning("Progressao: metodo nao encontrado (" + pre + ")"); return; }
            h.Patch(m, prefix: new HarmonyMethod(typeof(ProgressionRules), pre));
        }
        catch (Exception ex) { log.LogWarning("Progressao: " + m + ": " + ex.Message); }
    }

    // Parte do atributo que vem do equipamento (sem os pontos de nivel).
    public static float GearBonus(CharacterAttribute a) => a == null ? 0f : Mathf.Max(0f, a.maxValue - a.baseMaxValue);

    private static bool DamageStatPrefix(InvEffect __instance, GameObject user, GameObject target, InvBaseItem hitBy, InvStat.Identifier id, float modifier)
    {
        PlayerHealth p = user != null ? user.GetComponent<PlayerHealth>() : null;
        if (p == null || p.attributes == null)
            return true;
        try
        {
            float mult = (float)elementalMultiplier.Invoke(__instance, new object[] { p });
            float dmg = modifier * (__instance.amount + GearBonus(p.attributes[id])) * mult;
            applyDamage.Invoke(__instance, new object[] { user, target, hitBy, dmg, __instance.duration });
            return false;
        }
        catch (Exception e)
        {
            log.LogWarning("Progressao: " + e.Message);
            return true;
        }
    }

    private static bool SwordMagicBonus(SwordHitZone __instance, ref float __result)
    {
        var p = Traverse.Create(__instance).Field("userHealth").GetValue<HealthBase>() as PlayerHealth;
        float per = Traverse.Create(__instance).Field("magicPerDamage").GetValue<float>();
        __result = p == null || per <= 0f || p.attributes == null ? 0f : Mathf.Floor(GearBonus(p.attributes[InvStat.Identifier.MagicDamage]) / per);
        return false;
    }

    private static bool LucidMagicBonus(LucidDreamSword __instance, GameObject user, ref float __result)
    {
        float per = Traverse.Create(__instance).Field("darkMagicPerDamage").GetValue<float>();
        PlayerHealth p = user != null ? user.GetComponent<PlayerHealth>() : null;
        __result = p == null || per <= 0f || p.attributes == null ? 0f : Mathf.Floor(GearBonus(p.attributes[InvStat.Identifier.MagicDamage]) / per);
        return false;
    }

    private static void Notice(string text)
    {
        if (Time.unscaledTime < nextNotice)
            return;
        nextNotice = Time.unscaledTime + 2f;
        Notify.Notification(text, new Color(1f, 0.8f, 0.4f));
    }

    // Botoes de dano: nao fazem nada (e ficam travados na tela, ver CollectStatsPostfix).
    private static bool DamageSkillPrefix() => false;

    private static bool AtCap(StatsCollector s, InvStat.Identifier id, float baseValue, int cap, float perPoint)
    {
        CharacterAttribute a = s[id];
        return a != null && a.baseMaxValue >= baseValue + cap * perPoint - 0.01f;
    }

    private static bool HealthAtCap(StatsCollector s) => AtCap(s, InvStat.Identifier.Health, BaseHealth, HealthPointCap, PerPoint);
    private static bool ManaAtCap(StatsCollector s) => AtCap(s, InvStat.Identifier.Mana, BaseMana, ManaPointCap, PerPoint);
    private static bool BreathAtCap(StatsCollector s) => AtCap(s, InvStat.Identifier.Breath, BaseBreath, BreathPointCap, BreathPerPoint);

    private static bool HealthCapPrefix(StatsCollector __instance) => !HealthAtCap(__instance);
    private static bool ManaCapPrefix(StatsCollector __instance) => !ManaAtCap(__instance);
    private static bool BreathCapPrefix(StatsCollector __instance) => !BreathAtCap(__instance);

    // Trava na tela como o jogo faz com coleta/velocidade/voo no maximo: valor amarelo,
    // botao "+" desligado e compra "--".
    private static readonly string[] DamageButtons =
    {
        "SwordAttackLevelUp", "SwordAttackPurchase", "BowAttackLevelUp", "BowAttackPurchase",
        "GunAttackLevelUp", "GunAttackPurchase", "MagicAttackLevelUp", "MagicAttackPurchase",
    };

    private static void CollectStatsPostfix(StatsCollector __instance)
    {
        try
        {
            bool hp = HealthAtCap(__instance), mp = ManaAtCap(__instance), br = BreathAtCap(__instance);
            if (hp) MarkMax(__instance.healthStats);
            if (mp) MarkMax(__instance.manaStats);
            if (br) MarkMax(__instance.breathStats);
            foreach (var b in __instance.GetComponentsInChildren<UIButtonMessage>(true))
            {
                if (b == null || string.IsNullOrEmpty(b.functionName))
                    continue;
                string f = b.functionName;
                bool locked = Array.IndexOf(DamageButtons, f) >= 0
                              || (hp && (f == "HealthLevelUp" || f == "HealthPurchase"))
                              || (mp && (f == "ManaLevelUp" || f == "ManaPurchase"))
                              || (br && (f == "BreathSkillLevelUp" || f == "BreathSkillPurchase"));
                if (!locked)
                    continue;
                b.enabled = false;
                var sprite = b.GetComponent<UISlicedSprite>();
                if (sprite != null) sprite.enabled = false;
                if (f.EndsWith("Purchase"))
                {
                    var label = b.GetComponentInChildren<UILabel>();
                    if (label != null) label.text = "--";
                }
            }
        }
        catch (Exception e)
        {
            log.LogWarning("Progressao: tela: " + e.Message);
        }
    }

    private static void MarkMax(UILabel label)
    {
        if (label != null && !label.text.Contains("[FFFF00]"))
            label.text = label.text.Replace("[00FF00]", "[FFFF00]") + " [FFFF00]MAX[-]";
    }

    // Uma vez por personagem: pontos em dano e acima do teto voltam como pontos livres.
    // Le o valor salvo ("Max <atributo>") para nao depender da ordem de carga.
    public static bool TryRefund()
    {
        var prefs = CharPrefs.Current();
        if (prefs == null)
            return false;
        StatsCollector stats = null;
        foreach (var s in Resources.FindObjectsOfTypeAll<StatsCollector>())
            if (s != null && s.gameObject.scene.IsValid()) { stats = s; break; }
        if (stats == null || GameObject.FindGameObjectWithTag("Player") == null)
            return false;
        int version = prefs.GetInt(RefundKey, 0);
        int points = 0;
        if (version < 1)
        {
            foreach (var id in DamageStats)
            {
                CharacterAttribute a = stats[id];
                if (a == null)
                    continue;
                float saved = prefs.GetFloat("Max " + a.gameObject.name, a.baseMaxValue);
                if (saved > 0.5f)
                    points += Mathf.RoundToInt(saved);
                if (a.baseMaxValue != 0f || saved != 0f)
                {
                    a.baseMaxValue = 0f;
                    a.Save();
                }
            }
        }
        points += TrimToCap(stats, prefs, InvStat.Identifier.Health, BaseHealth, HealthPointCap, PerPoint);
        points += TrimToCap(stats, prefs, InvStat.Identifier.Mana, BaseMana, ManaPointCap, PerPoint);
        points += TrimToCap(stats, prefs, InvStat.Identifier.Breath, BaseBreath, BreathPointCap, BreathPerPoint);
        ComputeLevelCap(stats);
        if (points > 0)
        {
            stats.skillPoints += points;
            stats.Save();
            stats.CollectStats();
            Notify.Notification(points + " pontos de habilidade devolvidos (dano agora vem da arma)", new Color(0.5f, 1f, 0.5f), 5f);
            log.LogInfo("Progressao: " + points + " pontos devolvidos.");
        }
        prefs.SetInt(RefundKey, 1);
        return true;
    }

    private static int TrimToCap(StatsCollector stats, CharPrefs prefs, InvStat.Identifier id, float baseValue, int cap, float perPoint)
    {
        CharacterAttribute a = stats[id];
        if (a == null)
            return 0;
        float max = baseValue + cap * perPoint;
        float saved = prefs.GetFloat("Max " + a.gameObject.name, a.baseMaxValue);
        if (saved <= max + 0.01f)
            return 0;
        a.baseMaxValue = max;
        a.Save();
        return Mathf.RoundToInt((saved - max) / perPoint);
    }

    // Nivel maximo = nivel em que os pontos completam a arvore inteira: vida, mana e
    // folego ate o teto do mod; coleta, velocidade, voo, forca do arco e escavacao ate o
    // limite do proprio jogo. Dano nao recebe pontos.
    private static void ComputeLevelCap(StatsCollector stats)
    {
        var a = stats.attributes;
        if (a == null)
            return;
        int need = HealthPointCap + ManaPointCap + BreathPointCap;
        need += Steps(a.GetMax(InvStat.Identifier.LootDistance), 0.1f);
        need += Steps(a.GetMax(InvStat.Identifier.Speed), 0.05f);
        need += Steps(a.GetMax(InvStat.Identifier.FlySpeed), 0.1f);
        need += Steps(a.GetMax(InvStat.Identifier.BowForce), 10f);
        CharacterAttributeMin dig = a.GetMin(InvStat.Identifier.DigSpeed);
        if (dig != null)
            need += Mathf.Max(0, Mathf.RoundToInt((1f - dig.absoluteMin) / 0.01f));
        NeededPoints = need;
        int level = Mathf.Max(1, Mathf.CeilToInt((need - 5) / (float)LevelTweaks.PointsPerLevel));
        LevelTweaks.MaxLevel = level;
        var exp = stats.experience;
        if (exp != null)
            exp.maxLvl = level;
        log.LogInfo($"Progressao: arvore completa com {need} pontos -> nivel maximo {level}.");
    }

    private static int Steps(CharacterAttributeMax m, float step) =>
        m == null ? 0 : Mathf.Max(0, Mathf.RoundToInt(m.absoluteMax / step));
}

internal sealed class ProgressionRefund : MonoBehaviour
{
    private float next;
    private bool done;
    private string world;

    private void Update()
    {
        if (Time.unscaledTime < next)
            return;
        next = Time.unscaledTime + 2f;
        // Novo personagem/mundo: checa de novo (o teto vale sempre; a devolucao de dano so uma vez).
        string current = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "|" + (CharPrefs.Current() != null ? CharPrefs.Current().GetHashCode() : 0);
        if (current != world)
        {
            world = current;
            done = false;
        }
        if (done)
            return;
        try
        {
            done = ProgressionRules.TryRefund();
        }
        catch (Exception e)
        {
            done = true;
            Debug.LogWarning("Progressao: " + e.Message);
        }
    }
}
