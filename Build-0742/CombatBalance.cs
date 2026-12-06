using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

// Fundacao do rebalanceamento (M1).
//  1. Armadura percentual: o jogo subtraia a armadura do dano (com minimo de 5) e so
//     no dano "Normal"; magia e explosao a ignoravam. Agora: dano x 100/(100+A*k)
//     em todo dano de combate. Veneno, alergia, queda e fome ficam fora (como no
//     Minecraft, armadura nao segura veneno nem queda).
//  2. Arquivo de balanceamento (BepInEx/config/BlockStory/balanceamento.json):
//     valores base de mobs (vida, dano, fogo, XP, faixa de nivel e de forca) e de
//     itens (dano por tipo, armadura, durabilidade, preco). So os campos presentes no
//     arquivo mudam; o resto fica como o jogo. Editar e reabrir o mundo aplica.
internal static class CombatBalance
{
    public static bool PercentArmor = true;
    public static float ArmorScale = 1f;
    private static BepInEx.Logging.ManualLogSource log;

    private static AccessTools.FieldRef<CharacterAttribute, float> maxValueRef;
    private static AccessTools.FieldRef<MobLvl, bool> statsAppliedRef;

    private static readonly Dictionary<string, JObject> mobs = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, JObject> items = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, JObject> bosses = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);

    // Ajustes do diretor de boss ("bosses": { "DarkBoss": {...} }), ou null.
    public static JObject Chests;
    public static JObject Recipes;
    public static JObject Pets;
    public static JObject Quests;
    public static JObject NewRecipes;

    public static JObject Boss(string key) => BossByName(key);

    private static JObject BossByName(string name) => name != null && bosses.TryGetValue(name, out JObject o) ? o : null;
    public static string FilePath;

    // Multiplicador do dano de todas as armas (categoria Armas do jogo), por cima dos valores.
    public static float WeaponScale = 1f;

    public static void Install(BepInEx.Logging.ManualLogSource logger, bool percentArmor, float armorScale)
    {
        log = logger;
        PercentArmor = percentArmor;
        ArmorScale = Mathf.Max(0f, armorScale);
        var h = new Harmony("blockstory.terrain.renderer.combat");
        try
        {
            maxValueRef = AccessTools.FieldRefAccess<CharacterAttribute, float>("_maxValue");
            statsAppliedRef = AccessTools.FieldRefAccess<MobLvl, bool>("statsApplied");
        }
        catch (Exception e)
        {
            log.LogWarning("Combate: campos nao encontrados: " + e.Message);
            return;
        }
        if (PercentArmor)
            Patch(h, AccessTools.Method(typeof(PlayerHealth), "Attacked"), nameof(ArmorPrefix), null, nameof(ArmorRestore));
        Patch(h, AccessTools.Method(typeof(MobLvl), "Calculate"), nameof(MobPrefix), null, null);
        Patch(h, AccessTools.Method(typeof(MobLvl), "RefreshLevelLabel"), null, nameof(LabelPostfix), null);

        FilePath = Path.Combine(BepInEx.Paths.ConfigPath, "BlockStory", "balanceamento.json");
        Load();
        var go = new GameObject("Block Story mod balanceamento");
        UnityEngine.Object.DontDestroyOnLoad(go);
        go.hideFlags = HideFlags.HideAndDontSave;
        go.AddComponent<BalanceItems>();
        log.LogInfo($"Combate: armadura {(PercentArmor ? "percentual (escala " + ArmorScale + ")" : "original")}, balanceamento com {mobs.Count} mobs e {items.Count} itens ({FilePath}).");
    }

    private static void Patch(Harmony h, System.Reflection.MethodBase m, string pre, string post, string fin)
    {
        try
        {
            if (m == null) { log.LogWarning("Combate: metodo nao encontrado (" + (pre ?? post) + ")"); return; }
            h.Patch(m,
                prefix: pre == null ? null : new HarmonyMethod(typeof(CombatBalance), pre),
                postfix: post == null ? null : new HarmonyMethod(typeof(CombatBalance), post),
                finalizer: fin == null ? null : new HarmonyMethod(typeof(CombatBalance), fin));
        }
        catch (Exception ex) { log.LogWarning("Combate: " + m + ": " + ex.Message); }
    }

    // ------------------------------------------------------------ arquivo

    private static void Load()
    {
        mobs.Clear();
        items.Clear();
        bosses.Clear();
        try
        {
            if (!File.Exists(FilePath))
                return;
            var root = JObject.Parse(File.ReadAllText(FilePath));
            if (root["mobs"] is JObject m)
                foreach (var p in m.Properties())
                    if (p.Value is JObject o) mobs[p.Name] = o;
            if (root["itens"] is JObject it)
                foreach (var p in it.Properties())
                    if (p.Value is JObject o) items[p.Name] = o;
            Chests = root["baus"] as JObject;
            Recipes = root["receitas"] as JObject;
            Pets = root["pets"] as JObject;
            Quests = root["quests"] as JObject;
            NewRecipes = root["receitasNovas"] as JObject;
            if (root["bosses"] is JObject b)
                foreach (var p in b.Properties())
                    if (p.Value is JObject o) bosses[p.Name] = o;
        }
        catch (Exception e)
        {
            log.LogWarning("Combate: balanceamento.json invalido, ignorado: " + e.Message);
            mobs.Clear();
            items.Clear();
            bosses.Clear();
        }
    }

    private static bool Get(JObject o, string key, out float value)
    {
        value = 0f;
        JToken t = o[key];
        if (t == null || (t.Type != JTokenType.Float && t.Type != JTokenType.Integer))
            return false;
        value = t.Value<float>();
        return true;
    }

    // ------------------------------------------------------------ armadura

    // Tipos de dano de combate que a armadura segura.
    internal static bool Armored(InvEffect.Identifier type)
    {
        switch (type)
        {
            case InvEffect.Identifier.NormalDamage:
            case InvEffect.Identifier.FireMagic:
            case InvEffect.Identifier.EarthMagic:
            case InvEffect.Identifier.LightningMagic:
            case InvEffect.Identifier.DarkMagic:
            case InvEffect.Identifier.IceMagic:
            case InvEffect.Identifier.Magic:
            case InvEffect.Identifier.AcidDamage:
            case InvEffect.Identifier.SwordDamage:
            case InvEffect.Identifier.BowDamage:
            case InvEffect.Identifier.GunDamage:
            case InvEffect.Identifier.RadialDamage:
                return true;
            default:
                return false;
        }
    }

    // O jogo soma a armadura plana dentro do Attacked (so no dano Normal). Aqui o dano
    // ja chega reduzido em percentual e a armadura fica zerada durante a chamada.
    private static void ArmorPrefix(PlayerHealth __instance, ref float adj, InvEffect.Identifier type, out float __state)
    {
        __state = float.NaN;
        CharacterAttribute armor = __instance.attributes != null ? __instance.attributes[InvStat.Identifier.Armor] : null;
        if (armor == null)
            return;
        float value = armor.maxValue * LucidDreamSword.ArmorMultiplier(__instance.gameObject);
        if (adj < 0f && Armored(type) && value > 0f)
            adj *= 100f / (100f + value * ArmorScale);
        // Zera so o campo (sem o evento de mudanca, que refaria a interface a cada golpe).
        __state = maxValueRef(armor);
        maxValueRef(armor) = maxValueRef(armor) - armor.maxValue;
    }

    private static Exception ArmorRestore(PlayerHealth __instance, float __state, Exception __exception)
    {
        if (!float.IsNaN(__state) && __instance.attributes != null)
        {
            CharacterAttribute armor = __instance.attributes[InvStat.Identifier.Armor];
            if (armor != null)
                maxValueRef(armor) = __state;
        }
        return __exception;
    }

    // ------------------------------------------------------------ mobs

    // Antes do MobLvl multiplicar a vida e o dano pelo nivel: troca os valores base.
    private static void MobPrefix(MobLvl __instance)
    {
        if (mobs.Count == 0 || statsAppliedRef(__instance))
            return;
        string key = MobVariants.BalanceKey(__instance) ?? __instance.gameObject.name.Replace("(Clone)", "").Trim();
        // Tier do mob no nome: o de progressao (bosses/elites/final) ou o do lugar onde nasceu.
        var tag = __instance.GetComponent<MobTierTag>() ?? __instance.gameObject.AddComponent<MobTierTag>();
        tag.Text = TierText(LocationTier(__instance.transform.position));
        if (!mobs.TryGetValue(key, out JObject o) && (o = MobVariants.Defaults(key)) == null)
            return;
        if (o["tier"] != null)
            tag.Text = o["tier"].Type == JTokenType.Integer ? TierText(o["tier"].Value<int>()) : TierText(o["tier"].Value<string>());
        var health = __instance.GetComponent<Health>();
        var behave = __instance.GetComponent<BehaviourController>();
        if (Get(o, "vida", out float v) && health != null) health.maxHealth = v;
        if (behave != null)
        {
            if (Get(o, "dano", out v)) behave.attackDamage = v;
            if (Get(o, "fogo", out v) && behave.fireball != null) behave.fireball.demage = v;
            if (Get(o, "xp", out v)) behave.experienceGain = Mathf.RoundToInt(v);
        }
        if (Get(o, "nivelMin", out v)) __instance.minLvl = Mathf.RoundToInt(v);
        if (Get(o, "nivelMax", out v)) __instance.maxLvl = Mathf.RoundToInt(v);
        if (Get(o, "distMin", out v)) __instance.minLvlDistance = v;
        if (Get(o, "distMax", out v)) __instance.maxLvlDistance = v;
        if (Get(o, "forcaMin", out v)) __instance.minStrModifier = v;
        if (Get(o, "forcaMax", out v)) __instance.maxStrModifier = v;
        // Forca pelo tier do lugar (camada do mundo + distancia), nao pelo nivel. O nivel
        // continua o do jogo (drop especial, XP, cor do nome); so vida/dano seguem o tier.
        if (o["forcaPorTier"] is JArray ft && ft.Count == 5)
        {
            int t = LocationTier(__instance.transform.position);
            JToken f = ft[t - 1];
            if (f.Type == JTokenType.Float || f.Type == JTokenType.Integer)
            {
                float s = Mathf.Max(0.01f, f.Value<float>());
                __instance.minStrModifier = s;
                __instance.maxStrModifier = s;
            }
        }
    }

    public static string TierText(int t) => TierText("T" + t);

    public static string TierText(string t)
    {
        string c;
        switch (t)
        {
            case "T1": c = "BBBBBB"; break;
            case "T2": c = "55DD55"; break;
            case "T3": c = "4FA3FF"; break;
            case "T4": c = "C07BFF"; break;
            case "T5": c = "FF9933"; break;
            default: c = "FF3333"; break;
        }
        return "[" + c + "]" + t + "[-]";
    }

    // Depois do jogo escrever o nome e o nivel: acrescenta o tier.
    private static void LabelPostfix(MobLvl __instance)
    {
        try
        {
            var tag = __instance.GetComponent<MobTierTag>();
            var h = __instance.GetComponent<Health>();
            var b = __instance.GetComponent<BehaviourController>();
            if (tag == null || h == null || h.NameLabel == null || string.IsNullOrEmpty(tag.Text))
                return;
            if (b != null && b.mobType != BehaviourController.MobType.Enemy && Boss(key: __instance.gameObject.name.Replace("(Clone)", "").Trim()) == null)
                return;
            if (!h.NameLabel.text.Contains(tag.Text))
                h.NameLabel.text += "  " + tag.Text;
        }
        catch (Exception) { }
    }

    // Tier do lugar. Superficie: T1 ate DistanciaT2 blocos do centro, depois T2; cavernas
    // (y < 0) T2; ceu e hades T3; exosfera e espaco 1-2 T4; espaco 3-4 e alem T5.
    public static float DistanciaT2 = 1500f;

    public static int LocationTier(Vector3 p)
    {
        float y = p.y;
        if (y < -192f) return 3;
        if (y < 0f) return 2;
        if (y < 192f) return new Vector2(p.x, p.z).magnitude < DistanciaT2 ? 1 : 2;
        if (y < 416f) return 3;
        if (y < 768f) return 4;
        return 5;
    }

    // ------------------------------------------------------------ itens


    // Bonus fixo (somado) do item; cria se o item nao tinha. 0 zera o existente.
    private static void SetStat(InvBaseItem item, InvStat.Identifier id, float value)
    {
        if (item.stats == null)
            item.stats = new List<InvStat>();
        foreach (var s in item.stats)
            if (s != null && s.id == id)
            {
                s.amount = value;
                return;
            }
        if (value != 0f)
            item.stats.Add(new InvStat { id = id, modifier = InvStat.Modifier.Added, amount = value });
    }

    // Em todo banco de itens que aparecer. O banco e um objeto da cena: o mundo cria o dele
    // (o do menu nao serve). Os valores sao absolutos, entao reaplicar e seguro.
    private static readonly HashSet<InvDatabase> applied = new HashSet<InvDatabase>();

    public static void ApplyItems()
    {
        if (items.Count == 0 && Mathf.Approximately(WeaponScale, 1f))
            return;
        applied.RemoveWhere(d => d == null);
        foreach (var db in UnityEngine.Object.FindObjectsByType<InvDatabase>(FindObjectsInactive.Include))
        {
            if (db == null || db.items == null || applied.Contains(db))
                continue;
            applied.Add(db);
            int changed = ApplyTo(db);
            log.LogInfo($"Combate: balanceamento aplicado a {changed} itens ({db.name}, cena {db.gameObject.scene.name}).");
            RefreshEquipped();
        }
    }

    // O item equipado guarda os bonus calculados ao vestir: tira e recoloca para valerem
    // os numeros novos.
    private static void RefreshEquipped()
    {
        PlayerHealth p = PlayerHealth.Instance;
        InvEquipment eq = p != null ? p.equipment : null;
        if (eq == null)
            return;
        int n = 0;
        foreach (InvBaseItem.Slot slot in Enum.GetValues(typeof(InvBaseItem.Slot)))
        {
            InvGameItem it;
            try { it = eq.GetItem(slot); }
            catch (Exception) { continue; }
            if (it == null)
                continue;
            eq.DeactivateStatsItem(it);
            eq.ActivateStatsItem(it);
            n++;
        }
        if (n > 0)
            log.LogInfo("Combate: bonus de " + n + " itens equipados recalculados.");
    }

    private static int ApplyTo(InvDatabase db)
    {
        int changed = 0;
        foreach (var item in db.items)
        {
            if (item == null)
                continue;
            if (!items.TryGetValue(item.name, out JObject o))
            {
                ScaleWeapon(item);
                continue;
            }
            changed++;
            if (Get(o, "durabilidade", out float v)) item.durability = Mathf.Max(1, Mathf.RoundToInt(v));
            if (Get(o, "preco", out v)) item.price = Mathf.RoundToInt(v);
            if (Get(o, "armadura", out v)) SetStat(item, InvStat.Identifier.Armor, v);
            if (Get(o, "vida", out v)) SetStat(item, InvStat.Identifier.Health, v);
            // "bonus": { "BowDamage": 30, "SwordDamage": 0 } -> bonus fixo do equipamento.
            if (o["bonus"] is JObject bonus)
                foreach (var p in bonus.Properties())
                    if (Enum.TryParse(p.Name, out InvStat.Identifier sid) && (p.Value.Type == JTokenType.Float || p.Value.Type == JTokenType.Integer))
                        SetStat(item, sid, p.Value.Value<float>());
            // "dano": { "SwordDamage": 35, "FireMagic": 20 } -> primeiro efeito de cada tipo.
            if (o["dano"] is JObject dano && item.effects != null)
                foreach (var p in dano.Properties())
                {
                    if (!Enum.TryParse(p.Name, out InvEffect.Identifier id) || (p.Value.Type != JTokenType.Float && p.Value.Type != JTokenType.Integer))
                        continue;
                    foreach (var ef in item.effects)
                        if (ef != null && ef.id == id)
                        {
                            ef.amount = p.Value.Value<float>();
                            break;
                        }
                }
            ScaleWeapon(item);
        }
        return changed;
    }

    // Uma vez por banco de itens (ApplyTo roda uma vez por banco): nao acumula.
    private static void ScaleWeapon(InvBaseItem item)
    {
        if (Mathf.Approximately(WeaponScale, 1f) || item.category != InvBaseItem.CreativeCategory.Weapons || item.effects == null)
            return;
        foreach (var ef in item.effects)
            if (ef != null && IsDamage(ef.id))
                ef.amount *= WeaponScale;
    }

    private static bool IsDamage(InvEffect.Identifier id)
    {
        switch (id)
        {
            case InvEffect.Identifier.NormalDamage:
            case InvEffect.Identifier.FireMagic:
            case InvEffect.Identifier.EarthMagic:
            case InvEffect.Identifier.LightningMagic:
            case InvEffect.Identifier.DarkMagic:
            case InvEffect.Identifier.PoisonDamage:
            case InvEffect.Identifier.AcidDamage:
            case InvEffect.Identifier.SwordDamage:
            case InvEffect.Identifier.BowDamage:
            case InvEffect.Identifier.GunDamage:
            case InvEffect.Identifier.Magic:
            case InvEffect.Identifier.RadialDamage:
            case InvEffect.Identifier.IceMagic:
                return true;
            default:
                return false;
        }
    }
}

internal sealed class BalanceItems : MonoBehaviour
{
    private float next;

    private void Update()
    {
        if (Time.unscaledTime < next)
            return;
        next = Time.unscaledTime + 2f;
        try
        {
            CombatBalance.ApplyItems();
        }
        catch (Exception e)
        {
            next = Time.unscaledTime + 30f;
            Debug.LogWarning("Combate: itens: " + e.Message);
        }
    }
}

internal sealed class MobTierTag : MonoBehaviour
{
    public string Text;
}
