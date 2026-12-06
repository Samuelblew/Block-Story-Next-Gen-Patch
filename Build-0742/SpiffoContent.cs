using System;
using System.Collections.Generic;
using Blocksters.MathLib;
using Blocksters.Terrain.chunk;
using HarmonyLib;
using UnityEngine;
using com.mindblocks.i18n;

// Spiffo como pet e como NPC, sem tocar nos arquivos do jogo.
//  - Pet: copia do prefab da aranha (Arachy: vida, nivel, fome, inventario, barras) com a
//    arte, o ataque corpo a corpo e os sons do Bear, e o corpo do Deer. Sem montaria.
//  - Item "Spiffo Soul": copia do "Spider Soul" (invocador da cena, modelo na mao, loot).
//  - NPC: copia do Bear com tag NPC (neutro), 2000 de vida, 25 de dano e sem drops.
// O jogo carrega tudo por Resources.Load: SpiffoResources responde pelos nomes novos.
internal static class SpiffoContent
{
    public const string Art = "Spiffo";
    public const string ItemName = "Spiffo Soul";
    public const byte NpcId = 164;                 // logo depois do ultimo MOBTypes do jogo
    private const float SpeedUp = 1.5f;            // mais rapido que o molde (era 1.15; +30%)
    public const float StepSpeed = 1.3f;           // passos de andar/correr acompanham o +30%
    private const int PetType = 20;                // PetNames.Type vai ate 18 (19 = Length)
    private const int ItemId = 900;
    private const string SummonerName = "SpiffoSummoner";

    private static BepInEx.Logging.ManualLogSource log;
    private static Transform holder;
    private static GameObject pet, hand, npc, loot;
    private static UIAtlas atlas;
    public static UIAtlas IconAtlas => atlas;
    private static AccessTools.FieldRef<string[]> petNames;

    public static void Install(BepInEx.Logging.ManualLogSource logger)
    {
        log = logger;
        try
        {
            ResourcesAPI.overrideAPI = new SpiffoResources();
            petNames = AccessTools.StaticFieldRefAccess<string[]>(AccessTools.Field(typeof(PetNames), "petNames"));
            GrowNames();
            var h = new Harmony("blockstory.terrain.renderer.spiffo");
            Patch(h, typeof(InvDatabase), "Awake", nameof(DatabasePrefix), null);
            Patch(h, typeof(Summoner), "OnEnable", nameof(SummonerPrefix), null);
            Patch(h, typeof(BehaviourController), "Start", null, nameof(BrainPostfix));
            Patch(h, typeof(Health), "Start", null, nameof(HealthPostfix));
            Patch(h, typeof(PetNames), "SaveNames", null, nameof(SavePostfix));
            Patch(h, typeof(PetNames), "LoadNamesFromCharPrefs", null, nameof(LoadPostfix));
            SpiffoStory.Install(logger, h);
            SpiffoSpawner.Install(h);
            log.LogInfo("Spiffo: pet, NPC e missao registrados.");
        }
        catch (Exception e)
        {
            log.LogWarning("Spiffo: " + e);
        }
    }

    private static void Patch(Harmony h, Type t, string name, string pre, string post)
    {
        var m = AccessTools.Method(t, name);
        if (m == null)
        {
            log.LogWarning("Spiffo: metodo nao encontrado " + t.Name + "." + name);
            return;
        }
        h.Patch(m, pre == null ? null : new HarmonyMethod(typeof(SpiffoContent), pre),
            post == null ? null : new HarmonyMethod(typeof(SpiffoContent), post));
    }

    // ------------------------------------------------------------ prefabs

    // Objetos dentro de um pai desligado: servem de prefab sem rodar Awake.
    private static Transform Holder
    {
        get
        {
            if (holder == null)
            {
                var go = new GameObject("Spiffo prefabs");
                go.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.hideFlags = HideFlags.HideAndDontSave;
                holder = go.transform;
            }
            return holder;
        }
    }

    public static UnityEngine.Object Resolve(string path)
    {
        try
        {
            switch (path)
            {
                case "PetPrefabs/Spiffo":
                    return pet != null ? pet : pet = BuildPet();
                case "ToolsPrefab/" + SummonerName:
                    return hand != null ? hand : hand = BuildHand();
                // O jogo monta o nome pelo enum; o id novo nao tem nome e fica vazio.
                case "NPCPrefabs/":
                    return npc != null ? npc : npc = BuildNpc();
            }
        }
        catch (Exception e)
        {
            log.LogWarning("Spiffo: " + path + ": " + e);
        }
        return null;
    }

    private static bool IsUi(Transform t, Transform root)
    {
        for (; t != null && t != root; t = t.parent)
            if (t.name == "HealthBar" || t.name == "Inventory")
                return true;
        return false;
    }

    // Copia do prefab do jogo sem a malha dele, com a arte no lugar.
    private static GameObject Base(string path, float size)
    {
        var src = Resources.Load<GameObject>(path);
        var prefab = CustomMobs.Prefab(Art);
        if (src == null || prefab == null)
            throw new Exception("faltou " + (src == null ? path : "a arte"));
        var go = UnityEngine.Object.Instantiate(src, Holder, false);
        go.name = "Spiffo";
        foreach (var r in go.GetComponentsInChildren<Renderer>(true))
            if ((r is SkinnedMeshRenderer || r is MeshRenderer) && !IsUi(r.transform, go.transform))
                UnityEngine.Object.DestroyImmediate(r);

        // Corpo do Deer (tamanho aprovado pelo artista).
        var deer = Resources.Load<GameObject>("MobsPrefabs/Deer");
        go.transform.localScale = deer.transform.localScale;
        go.GetComponent<TerrainCharacterController>().eRadius = deer.GetComponent<TerrainCharacterController>().eRadius;
        var cc = go.GetComponent<CharacterController>();
        var dc = deer.GetComponent<CharacterController>();
        cc.height = dc.height;
        cc.radius = dc.radius;
        cc.center = dc.center;

        var keeper = go.AddComponent<CustomMobSkin>();
        var inst = UnityEngine.Object.Instantiate(prefab, go.transform, false);
        inst.name = CustomMobSkin.ArtName;
        foreach (Transform t in inst.GetComponentsInChildren<Transform>(true))
            t.gameObject.layer = 16;
        keeper.Art = inst;
        inst.transform.localPosition = new Vector3(0f, CustomMobSkin.Feet(go), 0f);
        inst.transform.localScale = Vector3.one * (size / go.transform.localScale.y);

        // Barra acima da cabeca.
        Transform bar = go.transform.Find("HealthBar");
        if (bar != null)
        {
            bar.localScale *= src.transform.localScale.y / go.transform.localScale.y;   // mesmo tamanho na tela
            bar.localPosition = new Vector3(0f, CustomMobSkin.Feet(go) + (Height(inst) * size + 0.3f) / go.transform.localScale.y, 0f);
        }
        return go;
    }

    // Altura da arte em blocos, medida no prefab (metros do modelo).
    private static float Height(GameObject art)
    {
        float top = 1.5f;
        foreach (var s in art.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            if (s.name.StartsWith("Body"))
            {
                Vector3 e = s.sharedMesh.bounds.size;
                top = Mathf.Max(e.x, Mathf.Max(e.y, e.z));   // o eixo "de pe" do FBX varia
                var l = s.sharedMesh.bindposes;
                if (l.Length > 0 && s.bones.Length > 0 && s.bones[0] != null)
                {
                    // vertice -> raiz da arte, pela pose de repouso do primeiro osso
                    Matrix4x4 m = art.transform.worldToLocalMatrix * s.bones[0].localToWorldMatrix * l[0];
                    Bounds b = s.sharedMesh.bounds;
                    float max = float.MinValue;
                    for (int i = 0; i < 8; i++)
                    {
                        var c = new Vector3((i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);
                        max = Mathf.Max(max, m.MultiplyPoint3x4(c).y);
                    }
                    top = max;
                }
            }
        return Mathf.Clamp(top, 0.5f, 4f);
    }

    private static void BearSounds(GameObject go)
    {
        var bear = Resources.Load<GameObject>("MobsPrefabs/Bear").GetComponent<MobsSoundController>();
        foreach (var s in go.GetComponents<MobsSoundController>())
        {
            s.sounds = bear.sounds;
            s.soundsLengthFrom = bear.soundsLengthFrom;
            s.soundsLengthTo = bear.soundsLengthTo;
            s.getHitSounds = bear.getHitSounds;
            s.dieSounds = bear.dieSounds;
            s.hitSoundsTimer = bear.hitSoundsTimer;
            s.speakSounds = bear.speakSounds;
        }
    }

    private static GameObject BuildPet()
    {
        var go = Base("PetPrefabs/Arachy", 1f);
        var climb = go.GetComponent<RiddenWallClimb>();
        if (climb != null) UnityEngine.Object.DestroyImmediate(climb);
        var mount = go.GetComponent<Mount>();
        if (mount != null) UnityEngine.Object.DestroyImmediate(mount);
        BearSounds(go);

        // Ataque do Bear: so o golpe corpo a corpo padrao (a aranha cuspia e tinha mordida propria).
        var bear = Resources.Load<GameObject>("MobsPrefabs/Bear").GetComponent<BehaviourController>();
        var b = go.GetComponent<BehaviourController>();
        b.attacks = bear.attacks;
        if (b.fireball != null)
            b.fireball.fireballs = bear.fireball.fireballs;
        b.attackRange = bear.attackRange;
        b.attackForwardCosine = bear.attackForwardCosine;

        var exp = go.GetComponent<PetExperience>();
        exp.minLvlSpeed *= SpeedUp;
        exp.maxLvlSpeed *= SpeedUp;
        exp.fixedSize = true;                      // os outros crescem ate 10x com o nivel
        go.GetComponent<PetInventoryButton>().type = (PetNames.Type)PetType;
        foreach (var st in go.GetComponentsInChildren<PlayerItemStorage>(true))
            st.storageName = string.IsNullOrEmpty(st.storageName) ? "Spiffo_" + st.GetType().Name : st.storageName.Replace("Arachy", "Spiffo");
        var speak = go.GetComponent<SpeakBubbleControl>();
        if (speak != null)                         // falas de aranha
            speak.randomSpeak = speak.attackSpeak = speak.scarySpeak = speak.killSpeak = new string[0];
        log.LogInfo("Spiffo: pet montado.");
        return go;
    }

    private static GameObject BuildNpc()
    {
        // O aldeao ja tem conversa, balao de fala e icone de missao; corpo e sons sao do Spiffo.
        var go = Base("NPCPrefabs/PeasantMale", 1f);
        foreach (var x in go.GetComponentsInChildren<Peasant>(true)) UnityEngine.Object.DestroyImmediate(x);
        foreach (var x in go.GetComponents<StoreInventory>()) UnityEngine.Object.DestroyImmediate(x);
        foreach (var x in go.GetComponents<NPCNames>()) UnityEngine.Object.DestroyImmediate(x);
        go.tag = "NPC";
        BearSounds(go);
        var h = go.GetComponent<Health>();
        h.maxHealth = h.curHealth = 2000f;
        h.loot = new LootDrop[0];
        h.specialLoot = null;
        h.fishingLoot = null;
        h.nameOverride = "Spiffo";
        var bear = Resources.Load<GameObject>("MobsPrefabs/Bear").GetComponent<BehaviourController>();
        var b = go.GetComponent<BehaviourController>();
        b.mobType = BehaviourController.MobType.NPC;
        b.attackDamage = 25f;
        b.attacks = bear.attacks;
        b.attackRange = bear.attackRange;
        b.attackForwardCosine = bear.attackForwardCosine;
        if (b.teleportEffect == null)
            b.teleportEffect = Resources.Load<GameObject>("PetPrefabs/Arachy").GetComponent<BehaviourController>().teleportEffect;
        var motor = go.GetComponent<AICharacterMotor>();
        motor.movement.maxForwardSpeed *= SpeedUp;
        motor.movement.maxSidewaysSpeed *= SpeedUp;
        motor.movement.maxBackwardsSpeed *= SpeedUp;
        // Vida e dano iguais em qualquer nivel; tamanho como o Deer.
        var l = go.GetComponent<MobLvl>();
        l.minStrModifier = l.maxStrModifier = 1f;
        l.maxLvl = 50;
        l.minSizeModifier = CustomMobSkin.MinSize;
        l.maxSizeModifier = CustomMobSkin.MaxSize;
        go.GetComponent<NPCButton>().nameOverride = SpiffoStory.Title;
        var sp = go.GetComponent<SpeakBubbleControl>();
        sp.randomSpeak = SpiffoStory.Falas;
        sp.attackSpeak = SpiffoStory.FalasDeLuta;
        sp.scarySpeak = sp.killSpeak = sp.hungerSpeak = sp.collectLoot = sp.lvlUp = new string[0];
        log.LogInfo("Spiffo: NPC montado.");
        return go;
    }

    // Na mao o jogo mostra uma miniatura do pet (nao o pet de verdade): mesma posicao da do gato.
    private static GameObject BuildHand()
    {
        var src = Resources.Load<GameObject>("ToolsPrefab/CatSummoner");
        var prefab = CustomMobs.Prefab(Art);
        var go = UnityEngine.Object.Instantiate(src, Holder, false);
        go.name = SummonerName;
        Transform cat = go.transform.Find("Cat");
        Vector3 pos = cat.localPosition;
        Quaternion rot = cat.localRotation;
        UnityEngine.Object.DestroyImmediate(cat.gameObject);
        var inst = UnityEngine.Object.Instantiate(prefab, go.transform, false);
        inst.name = CustomMobSkin.ArtName;
        inst.transform.localPosition = pos;
        inst.transform.localRotation = rot;
        float scale = 0.27f / Height(inst);
        inst.transform.localScale = Vector3.one * scale;
        // Contorno na escala da miniatura.
        foreach (var r in inst.GetComponentsInChildren<Renderer>(true))
        {
            var mats = r.sharedMaterials;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                mats[i] = new Material(mats[i]);
                if (mats[i].HasProperty("_OutlineWidth")) mats[i].SetFloat("_OutlineWidth", mats[i].GetFloat("_OutlineWidth") * 0.4f);
                if (mats[i].HasProperty("_OutlineBias")) mats[i].SetFloat("_OutlineBias", mats[i].GetFloat("_OutlineBias") * 0.4f);
            }
            r.sharedMaterials = mats;
        }
        CustomMobAnim.FourBones(inst);
        go.AddComponent<HandModelClip>().clipName = "Idle";
        return go;
    }

    // ------------------------------------------------------------ item

    private static UIAtlas Atlas(UIAtlas like)
    {
        if (atlas != null)
            return atlas;
        Texture2D tex = CustomMobs.Texture("Spiffo/Spiffo_Icone.png");
        if (tex == null || like == null || like.spriteMaterial == null)
        {
            log.LogWarning("Spiffo: icone ausente no bundle.");
            return null;
        }
        var go = new GameObject("Spiffo icone");
        go.transform.SetParent(Holder, false);
        atlas = go.AddComponent<UIAtlas>();
        atlas.spriteMaterial = new Material(like.spriteMaterial) { name = "Spiffo icone", mainTexture = tex };
        var rect = new Rect(0f, 0f, tex.width, tex.height);
        atlas.spriteList.Add(new UIAtlas.Sprite { name = "Spiffo", outer = rect, inner = rect });
        return atlas;
    }

    // Antes do jogo montar o indice por nome: o item precisa existir quando o inventario carrega.
    private static void DatabasePrefix(InvDatabase __instance)
    {
        try
        {
            InvBaseItem src = __instance.items.Find(i => i != null && i.name == "Spider Soul");
            if (src == null)
                return;
            InvBaseItem item = __instance.items.Find(i => i != null && i.name == ItemName);
            if (item == null)
            {
                item = new InvBaseItem();
                __instance.items.Add(item);
            }
            item.id16 = ItemId;
            item.name = ItemName;
            item.slot = src.slot;
            item.stats = new List<InvStat>(src.stats);
            item.effects = new List<InvEffect>(src.effects);
            item.color = src.color;
            item.iconAtlas = Atlas(src.iconAtlas) ?? src.iconAtlas;
            item.iconName = atlas != null ? "Spiffo" : src.iconName;
            item.options = src.options;
            item.extraOptions = src.extraOptions;
            item.category = src.category;
            item.price = src.price;
            item.durability = src.durability;
            item.loot = Loot(src.loot);
            item.attachment = MakeSummoner(src.attachment);
            log.LogInfo("Spiffo: item \"" + ItemName + "\" registrado (" + (item.attachment != null ? "com" : "sem") + " invocador).");
        }
        catch (Exception e)
        {
            log.LogWarning("Spiffo: item: " + e);
        }
    }

    private static GameObject Loot(GameObject src)
    {
        if (loot != null || src == null)
            return loot;
        loot = UnityEngine.Object.Instantiate(src, Holder, false);
        loot.name = ItemName;
        if (atlas != null)
            foreach (var s in loot.GetComponentsInChildren<UISprite>(true))
                if (s.spriteName == "Arachy")
                {
                    s.atlas = atlas;
                    s.spriteName = "Spiffo";
                }
        return loot;
    }

    private static GameObject MakeSummoner(GameObject src)
    {
        var from = src != null ? src.GetComponent<SummonerRevive>() : null;
        if (from == null)
            return null;
        Transform old = src.transform.parent != null ? src.transform.parent.Find(SummonerName) : null;
        if (old != null)
            return old.gameObject;
        var go = UnityEngine.Object.Instantiate(src, src.transform.parent, false);
        go.name = SummonerName;
        var s = go.GetComponent<SummonerRevive>();
        s.prefabName = "Spiffo";
        if (from.tool != null)
        {
            s.tool = UnityEngine.Object.Instantiate(from.tool, from.tool.transform.parent, false);
            s.tool.name = SummonerName;
        }
        return go;
    }

    // O botao de invocar e um so para todos os pets: troca o atlas enquanto o Spiffo esta na mao.
    private static UIAtlas buttonAtlas;

    private static void SummonerPrefix(Summoner __instance)
    {
        var sprite = __instance.summonSprite;
        if (sprite == null || atlas == null)
            return;
        if (sprite.atlas != atlas)
            buttonAtlas = sprite.atlas;
        UIAtlas want = __instance.prefabName == "Spiffo" ? atlas : buttonAtlas;
        if (want != null && sprite.atlas != want)
            sprite.atlas = want;
    }

    // ------------------------------------------------------------ em jogo

    private static CustomMobSkin Skin(Component c)
    {
        var k = c.GetComponent<CustomMobSkin>();
        return k != null && k.Art != null && k.IsPrefab ? k : null;
    }

    private static void BrainPostfix(BehaviourController __instance)
    {
        var k = Skin(__instance);
        if (k == null)
            return;
        try { CustomMobAnim.Bind(__instance.gameObject, k.Art, log); }
        catch (Exception e) { log.LogWarning("Spiffo: animacoes: " + e.Message); }
    }

    // Nem moeda: o DropLoot inteiro fica desligado no NPC.
    private static void HealthPostfix(Health __instance)
    {
        if (!(__instance is PetHealth) && Skin(__instance) != null)
            __instance.skipLootDrop = true;
    }

    public static void EnsureSpec(MOBManagement mm)
    {
        if (mm.mobs.Length > NpcId)
            return;
        int n = mm.mobs.Length;
        MOBManagement.MobSpec deer = mm.mobs[(int)MOBTypes.Deer];
        Array.Resize(ref mm.mobs, NpcId + 1);
        for (int i = n; i <= NpcId; i++)
            mm.mobs[i] = new MOBManagement.MobSpec
            {
                resource = MOBManagement.ResourceType.NPCPrefabs,
                spawnerDistance = deer.spawnerDistance,
                spawnStrategy = deer.spawnStrategy,
                spawnOffset = deer.spawnOffset,
                maxCount = 20,
                NPC = true
            };
    }

    // Lugar livre no chao perto do ponto (o jogo devolve 0,0,0 quando nao acha).
    public static bool Spot(MOBManagement mm, Vector3 at, out Vector3i spot)
    {
        EnsureSpec(mm);
        spot = mm.FindSpawnPosition(Vector3i.Floor(at), (MOBTypes)NpcId, 10);
        return spot.X != 0 || spot.Y != 0 || spot.Z != 0;
    }

    private static void SpawnNpcAt(MOBManagement mm, Vector3 at, bool quiet)
    {
        if (Spot(mm, at, out Vector3i spot))
            mm.ForceSpawn(spot, (MOBTypes)NpcId);
        else if (!quiet)
            Notify.Notification("Sem lugar livre perto; tente em outro ponto.", Color.yellow);
    }

    // Nasce sem a fumaca de invocacao (o ForceSpawn do jogo sempre mostra).
    public static void SpawnQuiet(MOBManagement mm, Vector3i spot)
    {
        EnsureSpec(mm);
        var m = AccessTools.Method(typeof(MOBManagement), "SpawnBiome");
        var run = (System.Collections.IEnumerator)m.Invoke(mm, new object[]
            { (MOBTypes)NpcId, spot, null, Quaternion.identity, 0, false, true, false, null });
        mm.StartCoroutine(run);
    }

    // Painel de teste: so existe um Spiffo; se ja houver, traz ele para perto.
    public static void SpawnNpc(PlayerHealth p)
    {
        var go = GameObject.FindGameObjectWithTag("MOBManager");
        var mm = go != null ? go.GetComponent<MOBManagement>() : null;
        if (mm == null)
            return;
        Vector3 fwd = p.transform.forward;
        fwd.y = 0f;
        Vector3 at = p.transform.position + (fwd.sqrMagnitude > 0.01f ? fwd.normalized : Vector3.forward) * 6f;
        GameObject npc = SpiffoStory.Find(mm);
        if (npc == null)
            SpawnNpcAt(mm, at, false);
        else if (npc.activeInHierarchy && Spot(mm, at, out Vector3i spot))
            npc.GetComponent<BehaviourController>().TeleportTo(new Vector3(spot.X + 0.5f, spot.Y + 1f, spot.Z + 0.5f));
    }

    // ------------------------------------------------------------ nome do pet

    private static void GrowNames()
    {
        ref string[] names = ref petNames();
        if (names == null || names.Length <= PetType)
            Array.Resize(ref names, PetType + 1);
        if (string.IsNullOrEmpty(names[PetType]))
            names[PetType] = "Spiffo";
    }

    private static void SavePostfix()
    {
        GrowNames();
        CharPrefs.Current().SetString("Spiffo_Name", petNames()[PetType]);
    }

    private static void LoadPostfix()
    {
        GrowNames();
        petNames()[PetType] = CharPrefs.Current().GetString("Spiffo_Name", "Spiffo");
    }
}

// Responde pelos caminhos novos; o resto segue para o jogo. O ResourceRequest.asset
// tambem passa por Load, entao o carregamento assincrono funciona sem mais nada.
internal sealed class SpiffoResources : ResourcesAPI
{
    protected override UnityEngine.Object Load(string path, Type systemTypeInstance)
    {
        return SpiffoContent.Resolve(path) ?? base.Load(path, systemTypeInstance);
    }
}
