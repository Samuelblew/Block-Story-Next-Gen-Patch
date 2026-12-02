using System;
using System.Collections.Generic;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

// Pets (M5). O jogo dava a cada pet vida/dano base + por nivel ate o 59, sem relacao
// com o jogador: no nivel 59 a maioria batia 250-620 por golpe (mais que a melhor arma do
// jogador) e Perseus/Slinki ficavam fracos para sempre (+1 por nivel).
//  - "pets" do balanceamento.json: vida, dano, fogo (base) e vidaPorNivel/danoPorNivel.
//    Os valores salvos do pet sao recalculados ao carregar (o jogo usava o maior entre o
//    salvo e o calculado, entao reduzir so a base nao funcionaria) e salvos de novo.
//  - Armadura do pet percentual, como a do jogador (o jogo subtraia, so no dano Normal).
internal static class PetRules
{
    private static BepInEx.Logging.ManualLogSource log;
    private static readonly Dictionary<string, JObject> pets = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);

    public static void Install(BepInEx.Logging.ManualLogSource logger, JObject cfg, bool percentArmor)
    {
        log = logger;
        if (cfg != null)
            foreach (var p in cfg.Properties())
                if (p.Value is JObject o) pets[p.Name] = o;
        var h = new Harmony("blockstory.terrain.renderer.pets");
        try
        {
            var awake = AccessTools.Method(typeof(PetExperience), "Awake");
            if (pets.Count > 0 && awake != null)
                h.Patch(awake, prefix: new HarmonyMethod(typeof(PetRules), nameof(AwakePrefix)),
                    postfix: new HarmonyMethod(typeof(PetRules), nameof(AwakePostfix)));
            if (percentArmor)
                h.Patch(AccessTools.Method(typeof(PetHealth), "Attacked"),
                    prefix: new HarmonyMethod(typeof(PetRules), nameof(ArmorPrefix)),
                    finalizer: new HarmonyMethod(typeof(PetRules), nameof(ArmorRestore)));
            log.LogInfo($"Pets: {pets.Count} pets rebalanceados; armadura de pet {(percentArmor ? "percentual" : "original")}.");
        }
        catch (Exception e)
        {
            log.LogWarning("Pets: " + e.Message);
        }
    }

    private static string Key(GameObject go) => Alias(go.name.Replace("(Clone)", "").Trim());

    // O Spiffo tem a vida e o dano da aranha.
    private static string Alias(string name) => name == "Spiffo" ? "Arachy" : name;

    private static bool Get(JObject o, string key, out float v)
    {
        v = 0f;
        JToken t = o[key];
        if (t == null || (t.Type != JTokenType.Float && t.Type != JTokenType.Integer))
            return false;
        v = t.Value<float>();
        return true;
    }

    // Antes: o crescimento por nivel do mod (usado tambem ao subir de nivel).
    private static void AwakePrefix(PetExperience __instance)
    {
        if (!pets.TryGetValue(Key(__instance.gameObject), out JObject o))
            return;
        if (Get(o, "vidaPorNivel", out float v)) __instance.hpEachLvl = v;
        if (Get(o, "danoPorNivel", out v)) __instance.attackEachLvl = v;
    }

    // Depois: forca os valores pela formula (o salvo podia ser maior) e salva.
    private static void AwakePostfix(PetExperience __instance)
    {
        try
        {
            if (!pets.TryGetValue(Key(__instance.gameObject), out JObject o))
                return;
            var health = __instance.GetComponent<Health>();
            var behave = __instance.GetComponent<BehaviourController>();
            if (health == null || behave == null)
                return;
            int lvl = __instance.curLvl;
            if (Get(o, "dano", out float dano))
                behave.attackDamage = dano + __instance.attackEachLvl * lvl;
            if (behave.fireball != null && Get(o, "fogo", out float fogo))
                behave.fireball.demage = fogo + __instance.attackEachLvl * lvl;
            if (Get(o, "vida", out float vida))
            {
                float max = vida + __instance.hpEachLvl * lvl;
                health.maxHealth = max;
                health.curHealth = Mathf.Min(health.curHealth, health.GetMaxHealth());
            }
            behave.ResetDamageBaseline();
            health.SendMessage("UpdateBars", SendMessageOptions.DontRequireReceiver);
            __instance.SaveStats();
        }
        catch (Exception e)
        {
            log.LogWarning("Pets: " + e.Message);
        }
    }

    // Armadura do pet (equipamento, stat 6): dano x 100/(100+A) em todo dano de combate.
    // A chave sai do dicionario durante a chamada para o jogo nao subtrair de novo.
    private static void ArmorPrefix(PetHealth __instance, ref float adj, InvEffect.Identifier type, out float __state)
    {
        __state = float.NaN;
        if (__instance.stats == null || !__instance.stats.TryGetValue(6, out float armor))
            return;
        if (adj < 0f && armor > 0f && CombatBalance.Armored(type))
            adj *= 100f / (100f + armor);
        __state = armor;
        __instance.stats.Remove(6);
    }

    private static Exception ArmorRestore(PetHealth __instance, float __state, Exception __exception)
    {
        if (!float.IsNaN(__state) && __instance.stats != null)
            __instance.stats[6] = __state;
        return __exception;
    }
}
