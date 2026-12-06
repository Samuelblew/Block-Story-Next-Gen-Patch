using System;
using System.Collections.Generic;
using System.IO;
using Blocksters.MathLib;
using Blocksters.Terrain.chunk;
using UnityEngine;

// Mobs proprios do mod: arte do bundle "blockstory-mobs" colocada sobre um mob do jogo
// ("molde"). O molde da IA, vida, barra, som e balanceamento; a malha dele fica escondida
// e a arte nova aparece no lugar, com os pes no fundo da colisao do molde.
// As animacoes da arte (Idle, Walk, Attack1...) tocam no lugar das do molde.
internal static class CustomMobs
{
    private static string dir;
    private static AssetBundle bundle;
    private static readonly Dictionary<string, GameObject> prefabs = new Dictionary<string, GameObject>();
    private static BepInEx.Logging.ManualLogSource log;

    // Giro extra do modelo (o eixo "frente" do FBX pode vir trocado).
    public static float Turn = 0f;

    public static void Install(string pluginDir, BepInEx.Logging.ManualLogSource logger)
    {
        dir = pluginDir;
        log = logger;
    }

    public static GameObject Prefab(string name)
    {
        if (prefabs.TryGetValue(name, out GameObject p) && p != null)
            return p;
        if (bundle == null)
        {
            string path = Path.Combine(dir ?? "", "blockstory-mobs");
            if (!File.Exists(path))
            {
                log?.LogWarning("Mobs proprios: bundle ausente em " + path);
                return null;
            }
            bundle = AssetBundle.LoadFromFile(path);
            if (bundle == null)
                return null;
            log?.LogInfo("Mobs proprios: bundle carregado (" + string.Join(", ", bundle.GetAllAssetNames()) + ").");
        }
        p = bundle.LoadAsset<GameObject>("Assets/Mobs/" + name + "/" + name + ".prefab");
        prefabs[name] = p;
        return p;
    }

    public static Texture2D Texture(string file)
    {
        Prefab("Spiffo");   // abre o bundle
        return bundle != null ? bundle.LoadAsset<Texture2D>("Assets/Mobs/" + file) : null;
    }

    // Spawna o molde na frente do jogador e veste a arte nele.
    public static void SpawnOver(PlayerHealth p, string art, MOBTypes template)
    {
        GameObject prefab = Prefab(art);
        if (prefab == null)
        {
            Notify.Notification("Arte '" + art + "' nao encontrada no bundle blockstory-mobs", Color.red);
            return;
        }
        Spawn(p, template, mob => Dress(mob, prefab, art), art + " (molde " + template + ")");
    }

    public static void Spawn(PlayerHealth p, MOBTypes template, Action<GameObject> done, string label)
    {
        var go = GameObject.FindGameObjectWithTag("MOBManager");
        var mm = go != null ? go.GetComponent<MOBManagement>() : null;
        if (mm == null)
            return;
        Vector3 fwd = p.transform.forward;
        fwd.y = 0f;
        Vector3 at = p.transform.position + (fwd.sqrMagnitude > 0.01f ? fwd.normalized : Vector3.forward) * 6f;
        var near = new Vector3i(Mathf.FloorToInt(at.x), Mathf.FloorToInt(at.y), Mathf.FloorToInt(at.z));
        Vector3i pos = mm.FindSpawnPosition(near, template, 5);
        if (pos.X == 0 && pos.Y == 0 && pos.Z == 0)
            pos = near;
        var spec = mm.mobs[(int)template];
        mm.maxMobs += 20;
        spec.maxCount += 5;
        mm.ForceSpawn(pos, template, -1, done);
        mm.StartCoroutine(Restore(mm, spec));
        Notify.Notification("Spawnando " + label, Color.white);
    }

    private static System.Collections.IEnumerator Restore(MOBManagement mm, MOBManagement.MobSpec spec)
    {
        yield return new WaitForSeconds(5f);
        mm.maxMobs -= 20;
        spec.maxCount -= 5;
    }

    public static void Dress(GameObject mob, GameObject prefab, string art)
    {
        try
        {
            if (mob == null || prefab == null)
                return;
            var keeper = mob.GetComponent<CustomMobSkin>() ?? mob.AddComponent<CustomMobSkin>();
            keeper.HideTemplate();

            GameObject inst = UnityEngine.Object.Instantiate(prefab, mob.transform, false);
            inst.name = art + " (arte)";
            float s = Mathf.Max(1e-4f, mob.transform.lossyScale.y);
            float feet = CustomMobSkin.Feet(mob);
            inst.transform.localPosition = new Vector3(0f, feet, 0f);
            inst.transform.localRotation = Quaternion.Euler(0f, Turn, 0f);
            inst.transform.localScale = Vector3.one / s;   // tamanho do proprio modelo (1 unidade = 1 bloco)
            foreach (Transform t in inst.GetComponentsInChildren<Transform>(true))
                t.gameObject.layer = 16;                  // mesma layer dos modelos do jogo
            keeper.Art = inst;
            // Tamanho certo = o do Deer (0,9 no nivel 0 a 1,2 no nivel 50), seja qual for o molde.
            var lv = mob.GetComponent<MobLvl>();
            if (lv != null && !lv.StatsApplied)
            {
                lv.minSizeModifier = CustomMobSkin.MinSize;
                lv.maxSizeModifier = CustomMobSkin.MaxSize;
            }
            CustomMobAnim.Bind(mob, inst, log);

            var h = mob.GetComponent<Health>();
            if (h != null)
                h.nameOverride = art;
            log?.LogInfo($"Mobs proprios: {art} vestido sobre {mob.name} (escala da raiz {s}, pes em {feet}).");
        }
        catch (Exception e)
        {
            log?.LogWarning("Mobs proprios: " + e.Message);
        }
    }
}

// Liga as animacoes da arte na IA do molde: o jogo passa a tocar os clipes da arte.
internal static class CustomMobAnim
{
    public static void Bind(GameObject mob, GameObject art, BepInEx.Logging.ManualLogSource log)
    {
        var anim = art.GetComponentInChildren<Animation>(true);
        var behave = mob.GetComponent<BehaviourController>();
        if (anim == null || anim.GetClipCount() == 0 || behave == null)
        {
            log?.LogWarning("Mobs proprios: arte sem animacoes; fica na pose de repouso.");
            return;
        }
        anim.cullingType = AnimationCullingType.AlwaysAnimate;
        // Nomes que a IA do molde pede e a arte nao tem viram copia do clipe mais parecido.
        int alias = 0;
        Animation old = behave.animation;
        if (old != null && old != anim)
        {
            var wanted = new List<string>();
            foreach (AnimationState st in old)
                if (st != null) wanted.Add(st.name);
            foreach (string n in wanted)
                if (anim.GetClip(n) == null)
                {
                    AnimationClip c = anim.GetClip(Closest(n));
                    if (c == null) continue;
                    anim.AddClip(c, n);
                    anim[n].wrapMode = c.wrapMode;
                    alias++;
                }
            old.Stop();
        }
        behave.animation = anim;
        behave.secondCharAnimation = null;
        behave.deathClip = null;
        behave.deathAnimation = "Death";
        behave.attackAnimationReset();
        var tr = HarmonyLib.Traverse.Create(behave);
        // O jogo dobra a malha com 2 ossos por vertice; a arte usa 4 (com 2 a malha rasga e o contorno vaza).
        FourBones(art);
        var skin = art.GetComponentInChildren<SkinnedMeshRenderer>(true);
        if (skin != null)
            tr.Field("renderer").SetValue(skin);   // a IA dorme quando este nao esta visivel
        AICharacterMotor m = behave.motor != null ? behave.motor : mob.GetComponent<AICharacterMotor>();
        if (m != null)
        {
            m.animation = anim;
            m.walkAnimationName = "Walk";
            m.runAnimationName = "Run";
            m.runAnimationSpeed *= SpiffoContent.StepSpeed;
            m.idleAnimationName = "Idle";
            m.swimAnimationName = "Swim";
            m.idleSwimAnimationName = "Swim idle";
            m.flyAnimationName = m.runFlyAnimationName = m.idleFlyAnimationName = "";
        }
        foreach (string n in new[] { "Idle", "Walk", "Run", "Swim", "Swim idle" })
            if (anim[n] != null) anim[n].wrapMode = WrapMode.Loop;
        if (anim["Walk"] != null)
            anim["Walk"].speed = SpiffoContent.StepSpeed;
        SpiffoGreet.Attach(mob, art, anim);
        if (anim["Idle"] != null)
            anim.Play("Idle");
        log?.LogInfo("Mobs proprios: " + anim.GetClipCount() + " clipes ligados em " + mob.name + " (" + alias + " nomes do molde).");
    }

    public static void FourBones(GameObject art)
    {
        if (QualitySettings.skinWeights != SkinWeights.FourBones && QualitySettings.skinWeights != SkinWeights.Unlimited)
            QualitySettings.skinWeights = SkinWeights.FourBones;
        foreach (var s in art.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            s.quality = SkinQuality.Bone4;
    }

    private static void attackAnimationReset(this BehaviourController b)
    {
        var tr = HarmonyLib.Traverse.Create(b);
        tr.Field("_attackAnimCatalog").SetValue(null);
        tr.Field("_cachedAttackAnimName").SetValue("");
    }

    private static string Closest(string name)
    {
        string n = name.ToLowerInvariant();
        if (n.Contains("death") || n.Contains("die") || n.Contains("dying")) return "Death";
        if (n.Contains("swim")) return n.Contains("idle") ? "Swim idle" : "Swim";
        if (n.Contains("attack") || n.Contains("bite") || n.Contains("strike")) return "Attack1";
        if (n.Contains("hit")) return "Hit";
        if (n.Contains("walk")) return "Walk";
        if (n.Contains("run")) return "Run";
        if (n.Contains("jump")) return "Jump";
        if (n.Contains("roar") || n.Contains("taunt") || n.Contains("dance")) return "Taunt";
        return "Idle";
    }
}

// Mantem escondida a malha do molde (o fade de spawn/morte do jogo mexe nos renderers).
internal sealed class CustomMobSkin : MonoBehaviour
{
    public const float MinSize = 0.9f, MaxSize = 1.2f;
    public const string ArtName = "Spiffo (arte do prefab)";
    public GameObject Art;

    // Veio de um prefab do mod (pet/NPC), nao vestido depois de nascer.
    public bool IsPrefab => Art != null && Art.name == ArtName;

    // A copia do prefab pode nao trazer a referencia (script carregado em runtime).
    private void Awake()
    {
        if (Art == null)
        {
            Transform t = transform.Find(ArtName);
            if (t != null)
                Art = t.gameObject;
        }
    }

    private MobLvl level;
    private readonly List<Renderer> hidden = new List<Renderer>();

    // O chao do mob e o fundo da caixa do TerrainCharacterController (o CharacterController
    // do Unity e so para golpes e pode ser maior: afundava os pes).
    public static float Feet(GameObject mob)
    {
        var body = mob.GetComponent<TerrainCharacterController>();
        if (body != null)
            return -body.eRadius.y;
        var cc = mob.GetComponent<CharacterController>();
        return cc != null ? cc.center.y - cc.height * 0.5f : 0f;
    }

    public void HideTemplate()
    {
        hidden.Clear();
        foreach (var r in GetComponentsInChildren<Renderer>(true))
        {
            if (r == null || IsUi(r.transform))
                continue;
            hidden.Add(r);
            r.enabled = false;
        }
    }

    private bool IsUi(Transform t)
    {
        for (; t != null && t != transform; t = t.parent)
            if (t.name == "HealthBar" || t.gameObject.layer == 20)
                return true;
        return false;
    }

    private void LateUpdate()
    {
        if (Art != null)   // a caixa pode mudar depois de nascer (FitMobToModel)
        {
            Art.transform.localPosition = new Vector3(0f, Feet(gameObject), 0f);
            if (level == null)
                level = GetComponent<MobLvl>();
            // Mesma conta do MobLvl com os numeros do Deer; desfaz a escala do molde.
            float size = level == null ? 1f : MinSize * Mathf.Pow(MaxSize / MinSize, level.lvl / 50f);
            Art.transform.localScale = Vector3.one * (size / Mathf.Max(1e-4f, transform.lossyScale.y));
        }
        foreach (var r in hidden)
            if (r != null && r.enabled && (Art == null || !r.transform.IsChildOf(Art.transform)))
                r.enabled = false;
    }
}
