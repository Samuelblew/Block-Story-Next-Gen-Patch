using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

// Receitas que so saiam de quest diaria (sorteada; podia levar semanas). Pelo
// "receitas" do balanceamento.json: { "Cannon": ["Dragon Armor"], ... } a receita
// libera quando qualquer quest da lista estiver concluida (o pre-requisito da diaria).
// Usa o mesmo caminho do jogo ao carregar o save: QuestCompleted + Recipe.Unlock.
internal sealed class RecipeUnlocks : MonoBehaviour
{
    private static readonly Dictionary<string, string[]> rules = new Dictionary<string, string[]>();
    private static BepInEx.Logging.ManualLogSource log;
    private readonly HashSet<string> done = new HashSet<string>();
    private float next;
    private int charHash;

    public static void Install(BepInEx.Logging.ManualLogSource logger, JObject cfg)
    {
        log = logger;
        if (cfg == null)
            return;
        foreach (var p in cfg.Properties())
            if (p.Value is JArray a)
            {
                var list = new List<string>();
                foreach (var t in a)
                    if (t.Type == JTokenType.String) list.Add(t.Value<string>());
                rules[p.Name] = list.ToArray();
            }
        if (rules.Count == 0)
            return;
        var go = new GameObject("Block Story mod receitas");
        DontDestroyOnLoad(go);
        go.hideFlags = HideFlags.HideAndDontSave;
        go.AddComponent<RecipeUnlocks>();
        log.LogInfo("Receitas: " + rules.Count + " receitas de quest diaria liberam pelo pre-requisito.");
    }

    // Condicao: "quest:Titulo" (ou so "Titulo"), "receita:Nome" (ja liberada); varias
    // ligadas por " + " precisam todas. Qualquer item da lista basta.
    private static bool Met(QuestManager qm, RecipeManager[] managers, string cond)
    {
        foreach (string raw in cond.Split(new[] { " + " }, StringSplitOptions.RemoveEmptyEntries))
        {
            string c = raw.Trim();
            if (c.StartsWith("receita:", StringComparison.OrdinalIgnoreCase))
            {
                string name = c.Substring(8).Trim();
                bool unlocked = false;
                foreach (var m in managers)
                {
                    if (m == null || !m.gameObject.scene.IsValid())
                        continue;
                    Recipe r = m.search(name, clone: false);
                    if (r != null && !r.locked) { unlocked = true; break; }
                }
                if (!unlocked)
                    return false;
            }
            else
            {
                string q = c.StartsWith("quest:", StringComparison.OrdinalIgnoreCase) ? c.Substring(6).Trim() : c;
                if (!qm.QuestCompleted(q))
                    return false;
            }
        }
        return true;
    }

    private void Update()
    {
        if (Time.unscaledTime < next)
            return;
        next = Time.unscaledTime + 5f;
        try
        {
            QuestManager qm = QuestManager.instance;
            if (qm == null || CharPrefs.Current() == null)
                return;
            int h = CharPrefs.Current().GetHashCode();
            if (h != charHash)
            {
                charHash = h;
                done.Clear();
            }
            RecipeManager[] managers = null;
            foreach (var kv in rules)
            {
                if (done.Contains(kv.Key))
                    continue;
                if (managers == null)
                    managers = Resources.FindObjectsOfTypeAll<RecipeManager>();
                bool ok = false;
                foreach (string cond in kv.Value)
                    if (Met(qm, managers, cond)) { ok = true; break; }
                if (!ok)
                    continue;
                bool found = false;
                foreach (var m in managers)
                {
                    if (m == null || !m.gameObject.scene.IsValid())
                        continue;
                    Recipe r = m.search(kv.Key, clone: false);
                    if (r == null)
                        continue;
                    found = true;
                    if (r.locked)
                    {
                        r.Unlock();
                        Notify.Notification("Receita liberada: " + kv.Key, new Color(0.5f, 1f, 0.5f), 4f);
                        log.LogInfo("Receitas: liberada " + kv.Key);
                    }
                }
                if (found)
                    done.Add(kv.Key);
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("Receitas: " + e.Message);
        }
    }
}

// Receitas trocadas pelo mod ("receitasNovas" no balanceamento.json: { "Resultado": "<recipe ...>" }).
// O texto da receita do jogo e substituido na hora em que o jogo a le.
internal static class RecipeOverrides
{
    private static readonly Dictionary<string, string> byResult = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static void Install(BepInEx.Logging.ManualLogSource log, JObject cfg)
    {
        if (cfg == null)
            return;
        foreach (var p in cfg.Properties())
            if (p.Value.Type == JTokenType.String)
                byResult[p.Name] = p.Value.Value<string>();
        if (byResult.Count == 0)
            return;
        try
        {
            new HarmonyLib.Harmony("blockstory.terrain.renderer.recipes").Patch(
                HarmonyLib.AccessTools.Method(typeof(RecipeManager), "parse", new[] { typeof(System.IO.TextReader) }),
                prefix: new HarmonyLib.HarmonyMethod(typeof(RecipeOverrides), nameof(ParsePrefix)));
            log.LogInfo("Receitas: " + byResult.Count + " receitas trocadas (" + string.Join(", ", byResult.Keys) + ").");
        }
        catch (Exception e)
        {
            log.LogWarning("Receitas: " + e.Message);
        }
    }

    private static void ParsePrefix(ref System.IO.TextReader text)
    {
        if (text == null)
            return;
        string xml = text.ReadToEnd();
        var m = System.Text.RegularExpressions.Regex.Match(xml, @"<result\s+name=""([^""]+)""");
        if (m.Success && byResult.TryGetValue(m.Groups[1].Value, out string replacement))
            xml = replacement;
        text = new System.IO.StringReader(xml);
    }
}
