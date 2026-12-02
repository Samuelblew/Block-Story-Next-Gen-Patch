using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

// Quests diarias retrabalhadas (sem cara de jogo mobile). O jogo:
//  - so deixava refazer no dia seguinte do calendario real;
//  - guardava o melhor da quest para a N-esima vez (receita das Angel Wings no 10o dia,
//    receitas de Cannon/Computer/Mech no 6o, o pedido especial dos aldeoes no 6o).
// Aqui, pela secao "quests" do balanceamento.json:
//  - "repetir": a quest volta depois de um dia do JOGO (minutos de jogo), ou nunca;
//  - "ramos": { passo: N } a opcao do inicio que leva ao passo exige N conclusoes
//    (0 = ja na primeira vez);
//  - "recompensas": { passo: { item: quantidade } }.
// O texto, as falas e os pedidos continuam os do jogo.
internal static class QuestRework
{
    private sealed class Rule
    {
        public bool Repeat = true;
        public bool Removed;
        public float Minutes = -1f;   // -1 = padrao da config
        public readonly Dictionary<string, int> Branches = new Dictionary<string, int>();
        public readonly Dictionary<string, Dictionary<string, int>> Rewards = new Dictionary<string, Dictionary<string, int>>();
    }

    private static readonly Dictionary<string, Rule> rules = new Dictionary<string, Rule>(StringComparer.OrdinalIgnoreCase);
    private static float cooldown = 720f;
    private static BepInEx.Logging.ManualLogSource log;

    public static void Install(BepInEx.Logging.ManualLogSource logger, JObject cfg, float minutes)
    {
        log = logger;
        cooldown = Mathf.Max(0f, minutes) * 60f;
        if (cfg != null)
            foreach (var p in cfg.Properties())
            {
                if (!(p.Value is JObject o))
                    continue;
                var r = new Rule();
                if (o["repetir"] != null && o["repetir"].Type == JTokenType.Boolean)
                    r.Repeat = o["repetir"].Value<bool>();
                if (o["remover"] != null && o["remover"].Type == JTokenType.Boolean)
                    r.Removed = o["remover"].Value<bool>();
                if (o["minutos"] != null && (o["minutos"].Type == JTokenType.Float || o["minutos"].Type == JTokenType.Integer))
                    r.Minutes = Mathf.Max(0f, o["minutos"].Value<float>());
                if (o["ramos"] is JObject br)
                    foreach (var b in br.Properties())
                        r.Branches[b.Name] = b.Value.Value<int>();
                if (o["recompensas"] is JObject rw)
                    foreach (var s in rw.Properties())
                        if (s.Value is JObject items)
                        {
                            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                            foreach (var it in items.Properties())
                                d[it.Name] = it.Value.Value<int>();
                            r.Rewards[s.Name] = d;
                        }
                rules[p.Name] = r;
            }
        var h = new Harmony("blockstory.terrain.renderer.quests");
        try
        {
            h.Patch(AccessTools.Method(typeof(QuestManager), "AddQuest"), prefix: new HarmonyMethod(typeof(QuestRework), nameof(AddQuestPrefix)));
            h.Patch(AccessTools.Method(typeof(QuestComplete), "Create"), prefix: new HarmonyMethod(typeof(QuestRework), nameof(CreatePrefix)));
            h.Patch(AccessTools.Method(typeof(Quest), "CheckDaily"), prefix: new HarmonyMethod(typeof(QuestRework), nameof(CheckDailyPrefix)));
            h.Patch(AccessTools.Method(typeof(Quest), "IsAvailable"), postfix: new HarmonyMethod(typeof(QuestRework), nameof(AvailablePostfix)));
            log.LogInfo($"Quests: diarias viram quests repetiveis por dia do jogo ({minutes} min); {rules.Count} retrabalhadas.");
        }
        catch (Exception e)
        {
            log.LogWarning("Quests: " + e.Message);
        }
    }

    // ------------------------------------------------------------ texto da quest

    private static void AddQuestPrefix(QuestXml questXml)
    {
        try
        {
            if (questXml == null || questXml.title == null || !rules.TryGetValue(questXml.title, out Rule r) || questXml.steps == null)
                return;
            foreach (var step in questXml.steps)
            {
                if (step == null)
                    continue;
                if (step.id == "#start" && r.Branches.Count > 0)
                    Walk(step, 0, o =>
                    {
                        if (o is QuestXml.Option opt && opt.to != null && r.Branches.TryGetValue(opt.to, out int n))
                            Walk(opt, 0, c =>
                            {
                                if (c is QuestXml.Complete cp && string.IsNullOrEmpty(cp.quest) && cp.level == 0 && string.IsNullOrEmpty(cp.item))
                                    cp.count = n;
                            });
                    });
                if (step.id != null && r.Rewards.TryGetValue(step.id, out var items))
                    Walk(step, 0, o =>
                    {
                        if (o is QuestXml.Reward rw && rw.item != null && items.TryGetValue(rw.item, out int n))
                            rw.count = n;
                    });
            }
        }
        catch (Exception e)
        {
            log.LogWarning("Quests: " + questXml?.title + ": " + e.Message);
        }
    }

    // Percorre os objetos aninhados do XML da quest (classes de QuestXml e arrays delas).
    private static void Walk(object o, int depth, Action<object> visit)
    {
        if (o == null || depth > 12)
            return;
        visit(o);
        foreach (FieldInfo f in o.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            Type t = f.FieldType;
            if (t.IsArray)
            {
                Type e = t.GetElementType();
                if (e == null || e.IsPrimitive || e == typeof(string))
                    continue;
                if (f.GetValue(o) is Array arr)
                    foreach (object x in arr)
                        Walk(x, depth + 1, visit);
            }
            else if (t.IsClass && t != typeof(string) && t.DeclaringType == typeof(QuestXml))
                Walk(f.GetValue(o), depth + 1, visit);
        }
    }

    // O jogo so aceita contar conclusoes a partir de 2; nas diarias aceita 0 e 1 tambem.
    private static bool CreatePrefix(QuestXml.Complete completesXml, Quest quest, ref QuestComplete __result)
    {
        if (quest == null || !quest.isDaily || completesXml == null || completesXml.count > 1
            || !string.IsNullOrEmpty(completesXml.quest) || completesXml.level != 0 || !string.IsNullOrEmpty(completesXml.item))
            return true;
        __result = new QuestCompleteCount(completesXml, quest);
        return false;
    }

    // ------------------------------------------------------------ repetir

    // Quest removida (so dava diamante/XP/moeda sem uso): nao e mais oferecida; a que ja
    // estiver em andamento ainda termina.
    private static void AvailablePostfix(Quest __instance, ref bool __result)
    {
        if (__result && !__instance.isActive && rules.TryGetValue(__instance.title ?? "", out Rule r) && r.Removed)
            __result = false;
    }

    private static bool CheckDailyPrefix(Quest __instance, ref IEnumerator __result)
    {
        rules.TryGetValue(__instance.title ?? "", out Rule r);
        __result = Repeat(__instance, (r == null || r.Repeat) && (r == null || !r.Removed), r != null && r.Minutes >= 0f ? r.Minutes * 60f : cooldown);
        return false;
    }

    private static IEnumerator Repeat(Quest q, bool repeat, float wait_s)
    {
        var wait = new WaitForSeconds(2f);
        float doneAt = -1f;
        while (true)
        {
            yield return wait;
            if (!repeat || q == null || q.currentStep == null)
                continue;
            string id = q.currentStep.id;
            bool ended = id == "#end" || id == "#end_dark_side";
            if (!ended)
            {
                doneAt = -1f;
                continue;
            }
            if (doneAt < 0f)
                doneAt = Time.time;
            if (Time.time - doneAt < wait_s)
                continue;
            doneAt = -1f;
            try
            {
                q.Restart();
                q.CheckAvailable();
            }
            catch (Exception e)
            {
                Debug.LogWarning("Quests: " + q.title + ": " + e.Message);
            }
        }
    }
}
