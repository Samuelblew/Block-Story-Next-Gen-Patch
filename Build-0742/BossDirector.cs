using System;
using System.Collections;
using Blocksters.AI.Navigation;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

// Regras de boss (M2). Liga em todo mob com isBoss (ou listado em "bosses" no
// balanceamento.json). Os bosses lutam so com o proprio arsenal do jogo:
//  - Alcance simetrico (desligado por padrao, config "Alcance simetrico"): se o boss nao alcanca o jogador, os golpes do jogador tambem nao
//    ferem o boss. "Nao alcanca" = jogador dentro de bloco ou com terreno entre os dois
//    por mais de 1 s, ou em cima de pilar/bloco perto do boss (mais de 2,5 blocos acima,
//    a ate 12 blocos na horizontal) sem contato corpo a corpo por 3 s. Atirar de longe no
//    chao continua valendo. Nao quebra bloco, nao teleporta, nao cura.
//  - Pet nao morre para boss: o golpe que o mataria o deixa "caido" (invulneravel, fora
//    da luta, seguindo o dono) e ele volta com parte da vida.
// Sem coleira nem reinicio: os bosses nascem e vagam pelo mundo.
internal static class BossRules
{
    private static BepInEx.Logging.ManualLogSource log;
    public static float PetDownedSeconds = 40f;

    [ThreadStatic] private static bool bossHitOnPet;
    private static float nextHiddenNotice;

    public static bool SymmetricReach;
    public static bool PetDownAnyDamage = true;
    public static float PetReviveMinutes = 2f;

    public static void Install(BepInEx.Logging.ManualLogSource logger, float petDownedSeconds, bool anyDamage, float reviveMinutes)
    {
        log = logger;
        PetDownedSeconds = Mathf.Clamp(petDownedSeconds, 5f, 300f);
        PetDownAnyDamage = anyDamage;
        PetReviveMinutes = Mathf.Clamp(reviveMinutes, 0f, 120f);
        var h = new Harmony("blockstory.terrain.renderer.bosses");
        Patch(h, AccessTools.Method(typeof(MobLvl), "Calculate"), null, nameof(AttachPostfix), null);
        Patch(h, AccessTools.Method(typeof(Health), "Attacked"), nameof(BossHitPrefix), null, null);
        Patch(h, AccessTools.Method(typeof(PetHealth), "Attacked"), nameof(PetAttackedPrefix), null, nameof(PetAttackedFinalizer));
        Patch(h, AccessTools.Method(typeof(PetHealth), "AddjustCurrentHealth"), nameof(PetAdjustPrefix), null, null);
        Patch(h, AccessTools.Method(typeof(SummonerRevive), "OnEnable"), null, nameof(ReviveOnEnablePostfix), null);
        Patch(h, AccessTools.Method(typeof(BehaviourController), "AIUpdate"), nameof(DownedAIPrefix), null, null);
        Patch(h, AccessTools.Method(typeof(SummonerRevive), "KillPet"), nameof(ReviveKillPrefix), null, null);
        log.LogInfo($"Bosses: alcance simetrico {(SymmetricReach ? "ligado" : "desligado")}; pet caido por {PetDownedSeconds} s {(PetDownAnyDamage ? "em qualquer golpe fatal" : "so contra boss")}; pet morto revive em {PetReviveMinutes} min.");
    }

    private static void Patch(Harmony h, System.Reflection.MethodBase m, string pre, string post, string fin)
    {
        try
        {
            if (m == null) { log.LogWarning("Bosses: metodo nao encontrado (" + (pre ?? post) + ")"); return; }
            h.Patch(m,
                prefix: pre == null ? null : new HarmonyMethod(typeof(BossRules), pre),
                postfix: post == null ? null : new HarmonyMethod(typeof(BossRules), post),
                finalizer: fin == null ? null : new HarmonyMethod(typeof(BossRules), fin));
        }
        catch (Exception ex) { log.LogWarning("Bosses: " + m + ": " + ex.Message); }
    }

    public static string Key(GameObject go) => go.name.Replace("(Clone)", "").Trim();

    // Pet abatido: a IA dele fica parada (ela tocava andar/parado por cima da pose e piscava).
    // Qualquer mob: pet abatido nao e alvo (larga e procura outro no mesmo ciclo).
    private static bool DownedAIPrefix(BehaviourController __instance, ref bool __result)
    {
        GameObject t = __instance.target;
        if (t != null && t != __instance.gameObject && t.GetComponent<PetDowned>() != null)
            __instance.target = null;
        if (__instance.GetComponent<PetDowned>() == null)
            return true;
        __result = true;
        return false;
    }

    // Se o pet morrer mesmo assim (caminho especial), a espera para reviver e curta.
    private static void ReviveKillPrefix(SummonerRevive __instance)
    {
        __instance.revivalMinutes = PetReviveMinutes;
    }

    private static void ReviveOnEnablePostfix(SummonerRevive __instance)
    {
        try
        {
            __instance.revivalMinutes = PetReviveMinutes;
            var speed = __instance.revivalSpeedUp;
            if (speed == null || speed.displayTime == null)
                return;
            DateTime limit = DateTime.Now.AddMinutes(PetReviveMinutes);
            if (speed.displayTime.finalTime > limit)
            {
                speed.displayTime.finalTime = limit;
                CharPrefs.Current().SetString(__instance.gameObject.name, BlockStory.MiniJSON.Json.FormatDateForSave(limit));
                if (!string.IsNullOrEmpty(__instance.prefabName))
                    PetExperience.SetReviveTime(__instance.prefabName + "(Clone)", limit);
            }
        }
        catch (Exception e) { log.LogWarning("Bosses: revive: " + e.Message); }
    }

    private static void AttachPostfix(MobLvl __instance)
    {
        try
        {
            var behave = __instance.GetComponent<BehaviourController>();
            if (behave == null)
                return;
            JObject cfg = CombatBalance.Boss(Key(__instance.gameObject));
            if (cfg == null && (behave.mobType != BehaviourController.MobType.Enemy || !behave.isBoss))
                return;
            if (cfg != null && cfg["diretor"] != null && cfg["diretor"].Type == JTokenType.Boolean && !cfg["diretor"].Value<bool>())
                return;
            if (__instance.GetComponent<BossDirector>() == null)
                __instance.gameObject.AddComponent<BossDirector>();
        }
        catch (Exception e) { log.LogWarning("Bosses: " + e.Message); }
    }

    // Golpe do jogador num boss que nao alcanca o jogador: nao fere.
    private static bool BossHitPrefix(Health __instance, float adj, HealthBase from)
    {
        if (!SymmetricReach || adj >= 0f || from == null || !from.CompareTag("Player"))
            return true;
        var d = __instance.GetComponent<BossDirector>();
        if (d == null || !d.Entrenched)
            return true;
        if (Time.unscaledTime >= nextHiddenNotice)
        {
            nextHiddenNotice = Time.unscaledTime + 5f;
            Notify.Notification("O chefe nao te alcanca, entao seus golpes nao o ferem", new Color(1f, 0.8f, 0.4f));
        }
        return false;
    }

    private static void PetAttackedPrefix(HealthBase from)
    {
        bossHitOnPet = from != null && from.GetComponent<BossDirector>() != null;
    }

    private static Exception PetAttackedFinalizer(Exception __exception)
    {
        bossHitOnPet = false;
        return __exception;
    }

    private static bool PetAdjustPrefix(PetHealth __instance, ref float adj)
    {
        if (adj >= 0f)
            return true;
        if (__instance.GetComponent<PetDowned>() != null)
            return false;
        if ((bossHitOnPet || PetDownAnyDamage) && __instance.curHealth + adj <= 1f)
        {
            if (__instance.curHealth <= 1f)
                return false;
            adj = 1f - __instance.curHealth;
            __instance.gameObject.AddComponent<PetDowned>().Begin(PetDownedSeconds);
        }
        return true;
    }
}

// Pet caido: invulneravel, deitado com a animacao de morte do proprio pet (pose final
// segurada), sem andar nem atacar; levanta com 35% da vida.
internal sealed class PetDowned : MonoBehaviour
{
    private float until;
    private BehaviourController behave;
    private Animation anim;
    private string clip;
    private bool animatorWas;
    private Animator animator;

    public float SecondsLeft => Mathf.Max(0f, until - Time.time);

    public void Begin(float seconds)
    {
        until = Time.time + seconds;
        behave = GetComponent<BehaviourController>();
        Notify.Notification("Seu pet foi abatido! Levanta em " + Mathf.RoundToInt(seconds) + " s", new Color(1f, 0.6f, 0.3f));
        try
        {
            if (behave == null)
                return;
            behave.target = null;
            if (behave.motor != null)
                behave.motor.enabled = false;
            animator = GetComponent<Animator>();
            if (animator != null)
            {
                animatorWas = animator.enabled;
                animator.enabled = false;
            }
            // Mesmo clipe que o jogo usaria na morte (Death Clip, deathAnimation ou "die"...).
            anim = behave.animation;
            if (anim != null)
                clip = Traverse.Create(behave).Method("ChooseDeathClip", anim, true).GetValue<string>();
            if ((clip == null || anim == null || anim[clip] == null) && behave.secondCharAnimation != null)
            {
                anim = behave.secondCharAnimation;
                clip = Traverse.Create(behave).Method("ChooseDeathClip", anim, true).GetValue<string>();
            }
            if (anim != null && clip != null && anim[clip] != null)
            {
                anim.Stop();
                AnimationState st = anim[clip];
                st.wrapMode = WrapMode.ClampForever;
                st.speed = behave.deathAnimationSpeed > 0f ? behave.deathAnimationSpeed : 1f;
                anim.Play(clip);
            }
            else
                clip = null;
        }
        catch (Exception e)
        {
            Debug.LogWarning("Pets: animacao de caido: " + e.Message);
            clip = null;
        }
    }

    private void LateUpdate()
    {
        if (behave != null)
        {
            if (behave.target != null)
                behave.target = null;
            if (behave.motor != null && behave.motor.enabled)
                behave.motor.enabled = false;
        }
        // So a animacao de morte: toca a queda inteira e depois segura o ultimo quadro
        // (deitado). Qualquer outra animacao e desligada a cada quadro, senao pisca.
        if (anim != null && clip != null)
        {
            AnimationState dead = anim[clip];
            if (dead != null)
            {
                foreach (AnimationState st in anim)
                    if (st != null && st != dead && (st.enabled || st.weight > 0f))
                    {
                        st.enabled = false;
                        st.weight = 0f;
                    }
                dead.enabled = true;
                dead.weight = 1f;
                if (dead.time >= dead.length)
                {
                    dead.time = dead.length;
                    dead.speed = 0f;
                }
                anim.Sample();
            }
        }
        if (Time.time < until)
            return;
        var h = GetComponent<PetHealth>();
        Destroy(this);
        if (h != null && !h.IsDead())
            h.AddjustCurrentHealth(h.GetMaxHealth() * 0.35f - h.curHealth);
    }

    // Levanta: devolve movimento, Animator e as animacoes normais.
    private void OnDestroy()
    {
        try
        {
            if (anim != null && clip != null && anim[clip] != null)
            {
                anim[clip].wrapMode = WrapMode.Once;
                anim[clip].speed = behave != null && behave.deathAnimationSpeed > 0f ? behave.deathAnimationSpeed : 1f;
                anim.Stop(clip);
                if (behave != null && !string.IsNullOrEmpty(behave.idleClip) && anim[behave.idleClip] != null)
                    anim.CrossFade(behave.idleClip, 0.3f);
            }
            var h = GetComponent<PetHealth>();
            if (behave != null && behave.motor != null && (h == null || !h.IsDead()))
                behave.motor.enabled = true;
            if (animator != null)
                animator.enabled = animatorWas;
        }
        catch (Exception) { }
    }
}

// Acompanha se o boss alcanca o jogador; o boss tambem larga pet caido como alvo.
internal sealed class BossDirector : MonoBehaviour
{
    private BehaviourController behave;
    private Health health;
    private Collider body;
    private GameObject player;
    private HealthBase playerHealth;
    private float nextFind, blocked, perched;

    public bool Entrenched { get; private set; }
    public string Reason { get; private set; } = "";

    private void Start()
    {
        behave = GetComponent<BehaviourController>();
        health = GetComponent<Health>();
        body = GetComponent<Collider>();
        StartCoroutine(Tick());
    }

    private IEnumerator Tick()
    {
        var wait = new WaitForSeconds(0.2f);
        while (true)
        {
            yield return wait;
            try
            {
                if (health == null || behave == null || health.IsDead())
                {
                    Entrenched = false;
                    yield break;
                }
                if (!MultiplayerMobBridge.IsNetworkActive)
                    Step(0.2f);
            }
            catch (Exception e)
            {
                Debug.LogWarning("Bosses: " + e.Message);
            }
        }
    }

    private static Bounds BoundsOf(GameObject go)
    {
        var c = go.GetComponent<Collider>();
        return c != null ? c.bounds : new Bounds(go.transform.position + Vector3.up, new Vector3(0.6f, 1.8f, 0.6f));
    }

    private void Step(float dt)
    {
        if (player == null || Time.time >= nextFind)
        {
            nextFind = Time.time + 2f;
            player = GameObject.FindGameObjectWithTag("Player");
            playerHealth = player != null ? player.GetComponent<HealthBase>() : null;
        }

        GameObject target = behave.target;
        if (target != null && target.GetComponent<PetDowned>() != null)
            behave.target = player != null && Vector3.Distance(player.transform.position, transform.position) < 40f ? player : null;

        var w = TerrainLoader.instance != null ? TerrainLoader.instance.world : null;
        if (w == null || player == null || playerHealth == null || playerHealth.IsDead()
            || Vector3.Distance(player.transform.position, transform.position) > 40f)
        {
            Entrenched = false;
            Reason = "";
            blocked = perched = 0f;
            return;
        }
        Vector3 feet = player.transform.position;
        Vector3Int a = Vector3Int.FloorToInt(feet + Vector3.up * 0.3f), b = Vector3Int.FloorToInt(feet + Vector3.up * 1.5f);
        bool inside = w[a.x, a.y, a.z].IsSolid || w[b.x, b.y, b.z].IsSolid;
        Bounds me = body != null ? body.bounds : BoundsOf(gameObject);
        Bounds you = BoundsOf(player);
        bool walled = inside || !NavTerrain.CanReachThroughTerrain(me, you);
        blocked = walled ? blocked + dt : 0f;

        // Pilar: no alto, perto na horizontal e sem contato corpo a corpo.
        float gap = Vector3.Distance(me.ClosestPoint(you.center), you.ClosestPoint(me.center));
        bool contact = !walled && gap <= behave.attackRange + 1.5f;
        float above = feet.y - me.min.y;
        float flat = new Vector2(feet.x - transform.position.x, feet.z - transform.position.z).magnitude;
        bool high = above > 2.5f && flat < 12f && !contact;
        perched = high ? perched + dt : 0f;

        Entrenched = blocked >= 1f || perched >= 3f;
        Reason = blocked >= 1f ? (inside ? "dentro de bloco" : "terreno entre") : perched >= 3f ? "pilar" : "";
    }

    private void OnDestroy()
    {
        Entrenched = false;
    }
}
