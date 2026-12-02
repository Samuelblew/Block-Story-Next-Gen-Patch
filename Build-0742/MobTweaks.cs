using System;
using System.Collections;
using System.Runtime.CompilerServices;
using Blocksters.AI.BT;
using Blocksters.AI.Navigation;
using Blocksters.MathLib;
using Blocksters.Terrain.chunk;
using HarmonyLib;
using UnityEngine;

// Mobs mais parecidos com os do Minecraft. Cada parte pode ser desligada na config.
//  1. Simulacao fora da tela: o jogo desliga o motor de quem nao esta visivel (para no
//     ar, no meio do pulo). Aqui, perto do jogador, eles continuam vivos.
//  2. Cerebro mais rapido: a arvore de comportamento rodava a 2 Hz.
//  3. Virar rapido: o mob anda para a frente do corpo e o corpo girava devagar (curvas
//     largas, circulos em volta do alvo). Agora o corpo gira ate N graus/s.
//  4. Passeio: em vez de andar 10-30 s sem parar, fica parado olhando em volta / para o
//     jogador e de vez em quando anda ate um ponto proximo e para.
//  5. Knockback: o empurrao era aplicado por frame (dependia do FPS). Agora e por tempo.
//  6. Spawn natural longe do jogador e so onde o corpo cabe.
internal static class MobTweaks
{
    public static float ActiveRadius = 48f;
    public static int BrainHz = 10;
    public static float TurnDegPerSec = 540f;
    public static float MinSpawnDistance = 24f;

    private static AccessTools.FieldRef<BehaviourController, bool> overrideVisible;
    private static AccessTools.FieldRef<BehaviourController, BTTree> treeRef;
    private static AccessTools.FieldRef<CharacterMotor, Vector3> impactRef;

    private class Wander
    {
        public bool walking;
        public float until;
        public float nextLook;
        public bool started;
    }

    private static readonly ConditionalWeakTable<BehaviourController, Wander> wanders =
        new ConditionalWeakTable<BehaviourController, Wander>();

    public static void Install(BepInEx.Logging.ManualLogSource log, bool offscreen, int brainHz, float turnDeg,
        bool wander, bool knockback, float minSpawn)
    {
        var h = new Harmony("blockstory.terrain.renderer.mob-tweaks");
        var bc = typeof(BehaviourController);
        BrainHz = Mathf.Clamp(brainHz, 2, 30);
        TurnDegPerSec = turnDeg;
        MinSpawnDistance = minSpawn;
        try
        {
            overrideVisible = AccessTools.FieldRefAccess<BehaviourController, bool>("overrideVisible");
            treeRef = AccessTools.FieldRefAccess<BehaviourController, BTTree>("m_Tree");
            impactRef = AccessTools.FieldRefAccess<CharacterMotor, Vector3>("impact");
        }
        catch (Exception e)
        {
            log.LogWarning("Mobs: campos nao encontrados: " + e.Message);
            return;
        }
        if (offscreen)
            Patch(h, log, AccessTools.Method(bc, "AIUpdate"), nameof(KeepAwakePrefix), nameof(KeepAwakePostfix));
        if (BrainHz != 2)
            Patch(h, log, AccessTools.Method(bc, "Start"), null, nameof(FasterBrain));
        if (TurnDegPerSec > 0f)
            Patch(h, log, AccessTools.Method(typeof(AICharacterMotor), "UpdateFunction"), nameof(TurnFaster), null);
        if (wander)
            Patch(h, log, AccessTools.Method(bc, "DoWanderOrIdle"), nameof(WanderPrefix), null);
        if (knockback)
            Patch(h, log, AccessTools.Method(typeof(CharacterMotor), "UpdateFunction"), nameof(KnockPrefix), nameof(KnockPostfix));
        if (MinSpawnDistance > 0f)
            Patch(h, log, AccessTools.Method(typeof(MOBManagement), "SpawnBiome"), nameof(SpawnPrefix), null);
        log.LogInfo($"Mobs: fora da tela {(offscreen ? ActiveRadius + " blocos" : "off")}, cerebro {BrainHz} Hz, giro {TurnDegPerSec} graus/s, passeio {(wander ? "on" : "off")}, knockback {(knockback ? "on" : "off")}, spawn >= {MinSpawnDistance} blocos");
    }

    private static void Patch(Harmony h, BepInEx.Logging.ManualLogSource log, System.Reflection.MethodBase m, string pre, string post)
    {
        try
        {
            if (m == null) { log.LogWarning("Mobs: metodo nao encontrado (" + (pre ?? post) + ")"); return; }
            h.Patch(m,
                prefix: pre == null ? null : new HarmonyMethod(typeof(MobTweaks), pre),
                postfix: post == null ? null : new HarmonyMethod(typeof(MobTweaks), post));
        }
        catch (Exception ex) { log.LogWarning("Mobs: " + m + ": " + ex.Message); }
    }

    private static bool SinglePlayer => !MultiplayerSessionSettings.IsMultiplayer;

    private static Transform Player => PlayerHealth.Instance != null ? PlayerHealth.Instance.transform : null;

    private static float FlatDistToPlayer(Vector3 p)
    {
        Transform pl = Player;
        if (pl == null)
            return float.MaxValue;
        Vector3 d = pl.position - p;
        d.y *= 0.5f;
        return d.magnitude;
    }

    // ---- 1. Nao congelar fora da tela ----
    private static void KeepAwakePrefix(BehaviourController __instance, out bool __state)
    {
        __state = overrideVisible(__instance);
        if (!__state && SinglePlayer && FlatDistToPlayer(__instance.transform.position) < ActiveRadius)
            overrideVisible(__instance) = true;
    }

    private static void KeepAwakePostfix(BehaviourController __instance, bool __state)
    {
        overrideVisible(__instance) = __state;
    }

    // ---- 2. Cerebro mais rapido ----
    private static void FasterBrain(BehaviourController __instance)
    {
        if (!SinglePlayer)
            return;
        BTTree t = treeRef(__instance);
        if (t != null)
            t.Frequency = BrainHz;
    }

    // ---- 3. Virar rapido (so quem anda no chao) ----
    private static void TurnFaster(AICharacterMotor __instance, float DT)
    {
        if (__instance.holdRotation || __instance.forwardOnly || __instance.maxTurnDegreesPerSecond > 0f)
            return;
        if (__instance.flying.flying || __instance.swimming.swimming || __instance.wallCrawling)
            return;
        if (__instance.mount != null && __instance.mount.mounted)
            return;
        BehaviourController c = __instance.controller;
        if (c == null || c.canClimbWalls || c.stationary)
            return;
        if (__instance.health != null && __instance.health.IsDead())
            return;
        Transform tr = __instance.transform;
        // Andando sem brigar: olha para onde vai (senao anda de costas, "moonwalk").
        if (__instance.health == null || !__instance.health.angry)
        {
            Vector3 go = __instance.GetDirection();
            Vector3 vel = __instance.movement.velocity;
            go.y = vel.y = 0f;
            if (go.sqrMagnitude > 0.01f && vel.sqrMagnitude > 0.09f)
                __instance.lookat = Quaternion.LookRotation(vel.normalized);
        }
        Vector3 fwd = __instance.lookat * Vector3.forward;
        fwd.y = 0f;
        if (fwd.sqrMagnitude < 1e-4f)
            return;
        Quaternion want = Quaternion.LookRotation(fwd.normalized);
        tr.rotation = Quaternion.RotateTowards(tr.rotation, want, TurnDegPerSec * DT);
    }

    // ---- 4. Passeio estilo Minecraft ----
    private static bool WanderPrefix(BehaviourController __instance, INavigationProvider nav, bool isAggressive, ref bool __result)
    {
        BehaviourController c = __instance;
        AICharacterMotor m = c.motor;
        if (!SinglePlayer || m == null || nav == null || c.mobType == BehaviourController.MobType.Pet || c.canOnlySwimming
            || c.stationary || m.flying.flying || m.swimming.swimming || c.canClimbWalls)
            return true;   // jogo original

        if (c.health != null && (c.health.curHealth <= 0f || c.health.IsDead()))
        {
            c.InitStopAction();
            __result = false;
            return false;
        }
        if (c.IsInFight()
            || (isAggressive && c.target != null && (c.target.transform.position - c.transform.position).sqrMagnitude < 400f)
            || (c.GetComponent<NPCButton>() != null && c.IsPlayerInGreetRange()))
        {
            __result = false;
            return false;
        }

        Wander w = wanders.GetOrCreateValue(c);
        float now = MobClock.time;
        if (!w.started)
        {
            w.started = true;
            w.walking = false;
            w.until = now + UnityEngine.Random.Range(0.5f, 6f);
            w.nextLook = now + UnityEngine.Random.Range(1f, 3f);
        }

        if (w.walking)
        {
            nav.UpdateNavigation(Time.deltaTime);
            m._useRunAnimation = false;
            float max = Mathf.Max(0.01f, m.movement.maxForwardSpeed);
            nav.ApplySteering(c.useWalkSpeedFactor ? m.movement.walkSpeedFactor / max : 0.5f);
            c._wanderState = 0;
            if (nav.HasArrived() || now >= w.until)
            {
                w.walking = false;
                w.until = now + UnityEngine.Random.Range(3f, 10f);
                w.nextLook = now + UnityEngine.Random.Range(0.5f, 2f);
                nav.Stop();
            }
        }
        else
        {
            nav.Stop();
            m.SetInputMoveDirection(3, Vector3.zero);
            Vector3 v = m.movement.velocity;
            m.movement.velocity = new Vector3(0f, v.y, 0f);
            c._wanderState = 1;
            if (now >= w.nextLook)
            {
                w.nextLook = now + UnityEngine.Random.Range(2f, 4f);
                Vector3 look;
                Transform pl = Player;
                if (pl != null && (pl.position - c.transform.position).sqrMagnitude < 64f && UnityEngine.Random.value < 0.6f)
                    look = pl.position - c.transform.position;
                else
                    look = UnityEngine.Random.insideUnitSphere;
                look.y = 0f;
                if (look.sqrMagnitude > 1e-3f)
                    m.lookat = Quaternion.LookRotation(look.normalized);
            }
            if (now >= w.until)
            {
                Vector2 r = UnityEngine.Random.insideUnitCircle.normalized;
                Vector3 dir = c.AvoidGivenUpTarget(new Vector3(r.x, 0f, r.y)).normalized;
                if (dir.sqrMagnitude < 1e-3f)
                    dir = c.transform.forward;
                Vector3 dest = c.transform.position + dir * UnityEngine.Random.Range(4f, 10f);
                dest.y = c.transform.position.y;
                nav.SetDestination(dest);
                w.walking = true;
                w.until = now + 10f;
            }
        }
        __result = true;
        return false;
    }

    // ---- 5. Knockback independente do FPS ----
    // O jogo faz Move(impact) por frame e decai impact por tempo. Escalando por DT*60 o
    // empurrao fica igual ao de 60 FPS em qualquer FPS. O decaimento e linear, entao da
    // para desfazer a escala depois.
    private static void KnockPrefix(CharacterMotor __instance, float DT, out float __state)
    {
        __state = 0f;
        Vector3 imp = impactRef(__instance);
        if (imp.sqrMagnitude <= 0.0001f)
            return;
        float s = Mathf.Clamp(DT * 60f, 0.05f, 3f);
        __state = s;
        impactRef(__instance) = imp * s;
    }

    private static void KnockPostfix(CharacterMotor __instance, float __state)
    {
        if (__state > 0f)
            impactRef(__instance) = impactRef(__instance) / __state;
    }

    // ---- 6. Spawn natural longe do jogador e com espaco ----
    private static IEnumerator Nothing() { yield break; }

    private static bool SpawnPrefix(Vector3i position, bool fromSpawner, ref IEnumerator __result)
    {
        if (fromSpawner || !SinglePlayer)
            return true;
        Vector3 p = new Vector3(position.X + 0.5f, position.Y, position.Z + 0.5f);
        Transform pl = Player;
        bool tooClose = pl != null && (pl.position - p).sqrMagnitude < MinSpawnDistance * MinSpawnDistance;
        bool stuck = false;
        try
        {
            IWorld world = MasterDatabase.instance?.terrain?.world;
            if (world != null)
                stuck = world[position.X, position.Y, position.Z].IsSolid || world[position.X, position.Y + 1, position.Z].IsSolid;
        }
        catch (Exception) { }
        if (!tooClose && !stuck)
            return true;
        __result = Nothing();
        return false;
    }
}
