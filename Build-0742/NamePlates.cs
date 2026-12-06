using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

// Nome e barra de vida em cima de mobs e NPCs so aparecem quando o jogador mira o
// mob de perto, ou por alguns segundos depois de ele levar dano (combate).
// O jogo continua decidindo o resto (distancia maxima, dormindo, opcao de barras).
internal static class NamePlates
{
    private static float range = 12f;
    private static float afterHit = 4f;
    private static readonly HashSet<Health> shown = new HashSet<Health>();
    // Ultimo dano de combate (o lastDamage do jogo muda ao tocar qualquer bloco).
    private static readonly Dictionary<Health, float> hurt = new Dictionary<Health, float>();
    private static Action<Health> apply;
    private static BepInEx.Logging.ManualLogSource log;

    public static void Install(BepInEx.Logging.ManualLogSource logger, float distance, float combatSeconds)
    {
        log = logger;
        range = Mathf.Clamp(distance, 2f, 60f);
        afterHit = Mathf.Max(0f, combatSeconds);
        try
        {
            var method = AccessTools.Method(typeof(Health), "ApplyBarRootVisibility");
            apply = AccessTools.MethodDelegate<Action<Health>>(method);
            var harmony = new Harmony("blockstory.terrain.renderer.nameplates");
            harmony.Patch(method, postfix: new HarmonyMethod(typeof(NamePlates), nameof(AfterApply)));
            harmony.Patch(AccessTools.Method(typeof(Health), nameof(Health.AddjustCurrentHealth)),
                prefix: new HarmonyMethod(typeof(NamePlates), nameof(OnHealth)));
            var host = new GameObject("Block Story name plates") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.AddComponent<Runner>();
        }
        catch (Exception e)
        {
            log.LogWarning("Nomes so de perto: " + e.Message);
        }
    }

    private static Transform Root(Health h) => h != null && h.barObject != null ? h.barObject.transform.parent : null;

    // Depois do jogo decidir: sem foco, a placa fica escondida.
    private static void AfterApply(Health __instance)
    {
        Transform root = Root(__instance);
        if (root != null && root.gameObject.activeSelf && !shown.Contains(__instance))
            root.gameObject.SetActive(false);
    }

    private static void OnHealth(Health __instance, float adj)
    {
        if (adj < 0f && __instance != null)
            hurt[__instance] = Time.time;
    }

    private static bool Wanted(Health h, Vector3 eye, Vector3 forward)
    {
        if (h == null || h.GetHealth() <= 0f || !h.isActiveAndEnabled)
            return false;
        Transform root = Root(h);
        if (root == null)
            return false;
        Vector3 feet = h.transform.position;
        Vector3 head = root.position;
        if (afterHit > 0f && hurt.TryGetValue(h, out float when) && Time.time - when < afterHit && (feet - eye).sqrMagnitude < 40f * 40f)
            return true;
        // Ponto do corpo (dos pes a placa) mais perto da linha da mira.
        Vector3 body = head - feet;
        float span = body.magnitude;
        float best = float.MaxValue;
        for (int i = 0; i <= 4; i++)
        {
            Vector3 p = feet + body * (i / 4f);
            Vector3 to = p - eye;
            float along = Vector3.Dot(to, forward);
            if (along <= 0f || along > range)
                continue;
            float off = (to - forward * along).magnitude;
            if (off < best)
                best = off;
        }
        // Mobs grandes: tolerancia maior, proporcional a altura.
        return best <= Mathf.Max(0.9f, span * 0.45f);
    }

    private sealed class Runner : MonoBehaviour
    {
        private Health[] all = new Health[0];
        private float nextScan, nextCheck;
        private readonly List<Health> stale = new List<Health>();

        private void Update()
        {
            if (Time.unscaledTime < nextCheck)
                return;
            nextCheck = Time.unscaledTime + 0.1f;
            if (Time.unscaledTime >= nextScan)
            {
                nextScan = Time.unscaledTime + 1f;
                all = FindObjectsOfType<Health>();
                stale.Clear();
                foreach (var h in shown)
                    if (h == null)
                        stale.Add(h);
                foreach (var h in stale)
                    shown.Remove(h);
                stale.Clear();
                foreach (var pair in hurt)
                    if (pair.Key == null || Time.time - pair.Value > afterHit + 1f)
                        stale.Add(pair.Key);
                foreach (var h in stale)
                    hurt.Remove(h);
            }
            Camera camera = Camera.main;
            if (camera == null)
                return;
            Vector3 eye = camera.transform.position;
            Vector3 forward = camera.transform.forward;
            foreach (Health h in all)
            {
                if (h == null)
                    continue;
                bool want = Wanted(h, eye, forward);
                bool has = shown.Contains(h);
                Transform root = Root(h);
                if (want == has && !(root != null && !want && root.gameObject.activeSelf))
                    continue;
                if (want)
                    shown.Add(h);
                else
                    shown.Remove(h);
                try { apply(h); }
                catch (Exception e)
                {
                    log?.LogWarning("Nomes so de perto: " + e.Message);
                    enabled = false;
                    return;
                }
            }
        }
    }
}
