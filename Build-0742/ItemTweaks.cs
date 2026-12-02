using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using Blocksters.Terrain.chunk;
using HarmonyLib;
using UnityEngine;

// Itens mais seguros, no estilo do Minecraft. Cada parte pode ser desligada na config.
//  A. Fechar o inventario com item no cursor: o item volta para o inventario (o jogo
//     o jogava 2 blocos a frente, sem poder pegar). So cai no chao se nao couber.
//  B. Item no chao dura 5 min (o jogo: 60 s; morte 3 min).
//  C. A fisica do item continua fora da tela (o jogo a desligava: item parado no ar).
//  D. Itens iguais proximos se juntam num monte (o jogo deixava 64 objetos soltos).
//  E. Comida nao e comida sozinha ao encostar; vai para o inventario.
//  F. Itens do chao sao salvos com o inventario (arquivo no mundo) e voltam ao entrar.
//     Trocar de mundo nao leva mais os itens de um mundo para o outro.
//  G. O inventario vai para o disco logo depois que o mundo grava chunks (antes: so no
//     autosave de 5 min; num crash o mundo e o inventario ficavam em momentos diferentes).
// Multiplayer: so A (o servidor cuida dos itens).
internal static class ItemTweaks
{
    public static bool ReturnCursor = true, KeepPhysics = true, Merge = true, AutoEat = false, SaveGround = true, SyncInventory = true, PushOut = true;
    public static float Lifetime = 300f;
    public static BepInEx.Logging.ManualLogSource Log;

    private static FieldInfo dragOriginField;
    private static AccessTools.FieldRef<Loot, bool> flyingRef;
    private static AccessTools.FieldRef<Loot, Transform> targetRef;
    private static MethodInfo setCountMethod;
    private static FieldInfo directoryField;

    public static int WorldWrites;

    public static void Install(BepInEx.Logging.ManualLogSource log, bool returnCursor, float lifetime, bool keepPhysics,
        bool merge, bool autoEat, bool saveGround, bool syncInventory, bool visuals3D, bool pushOut)
    {
        PushOut = pushOut;
        Log = log;
        ReturnCursor = returnCursor;
        Lifetime = lifetime;
        KeepPhysics = keepPhysics;
        Merge = merge;
        AutoEat = autoEat;
        SaveGround = saveGround;
        SyncInventory = syncInventory;
        var h = new Harmony("blockstory.terrain.renderer.item-tweaks");
        try
        {
            dragOriginField = AccessTools.Field(typeof(UIItemSlot), "dragOrigin");
            flyingRef = AccessTools.FieldRefAccess<Loot, bool>("flyToPlayer");
            targetRef = AccessTools.FieldRefAccess<Loot, Transform>("collectTarget");
            setCountMethod = AccessTools.Method(typeof(Loot), "SetCount");
            directoryField = AccessTools.Field(typeof(FSWorldPersistence), "directory");
        }
        catch (Exception e)
        {
            log.LogWarning("Itens: campos nao encontrados: " + e.Message);
            return;
        }
        if (ReturnCursor)
            Patch(h, AccessTools.Method(typeof(UIItemSlot), "OnDisable"), nameof(ReturnCursorPrefix), null);
        if (Lifetime > 0f)
            Patch(h, AccessTools.Method(typeof(Loot), "Start"), nameof(LifetimePrefix), null);
        if (KeepPhysics)
            Patch(h, AccessTools.Method(typeof(Loot), "OnBecameInvisible"), nameof(SkipFreeze), null);
        if (!AutoEat)
            Patch(h, AccessTools.Method(typeof(Loot), "GetConsumeCount"), nameof(NoAutoEat), null);
        if (SaveGround)
        {
            Patch(h, AccessTools.Method(typeof(CharPrefs), "Save"), null, nameof(AfterCharSave));
            Patch(h, AccessTools.Method(typeof(TerrainLoader), "LoadWorld", new[] { typeof(string) }), nameof(BeforeLoadWorld), null);
        }
        if (SyncInventory)
            Patch(h, AccessTools.Method(typeof(FSWorldPersistence), "Save",
                new[] { typeof(int), typeof(int), typeof(int), typeof(ChunkPersistence) }), null, nameof(AfterChunkSave));

        if (visuals3D)
            ItemVisuals.Install(h, log);

        var keeper = new GameObject("Block Story mod itens");
        UnityEngine.Object.DontDestroyOnLoad(keeper);
        keeper.hideFlags = HideFlags.HideAndDontSave;
        keeper.AddComponent<ItemKeeper>();
        log.LogInfo($"Itens: cursor {(ReturnCursor ? "volta" : "original")}, chao {(Lifetime > 0 ? Lifetime + " s" : "original")}, fisica fora da tela {KeepPhysics}, juntar {Merge}, comer ao pegar {AutoEat}, salvar chao {SaveGround}, inventario sincronizado {SyncInventory}.");
    }

    private static void Patch(Harmony h, MethodBase m, string pre, string post)
    {
        try
        {
            if (m == null) { Log.LogWarning("Itens: metodo nao encontrado (" + (pre ?? post) + ")"); return; }
            h.Patch(m,
                prefix: pre == null ? null : new HarmonyMethod(typeof(ItemTweaks), pre),
                postfix: post == null ? null : new HarmonyMethod(typeof(ItemTweaks), post));
        }
        catch (Exception ex) { Log.LogWarning("Itens: " + m + ": " + ex.Message); }
    }

    public static bool SinglePlayer => !MultiplayerSessionSettings.IsMultiplayer;

    // ---- A. Item do cursor volta ao fechar ----
    private static void ReturnCursorPrefix()
    {
        InvGameItem dragged = UIItemSlot.draggedItem;
        if (dragged == null)
            return;
        try
        {
            // Mesmo caminho que o jogo usa para itens especiais: slot de origem,
            // qualquer lugar do inventario e, so sem espaco, o chao aos pes.
            var origin = dragOriginField.GetValue(null) as UIItemSlot;
            UIItemSlot.ReturnDraggedItem(origin);
        }
        catch (Exception e)
        {
            Log.LogWarning("Itens: devolver cursor falhou: " + e.Message);
        }
    }

    // ---- B. Tempo no chao ----
    private static void LifetimePrefix(Loot __instance)
    {
        if (SinglePlayer)
            __instance.timeBeforeDestroy *= Lifetime / 60f;
    }

    // ---- C. Fisica fora da tela ----
    private static bool SkipFreeze() => !SinglePlayer;

    // ---- E. Comer ao pegar ----
    // So o JOGADOR deixa de comer ao pegar. O pet come comida jogada no chao por esta
    // mesma funcao (PetList.WantsLoot / Collect), entao para ele o jogo segue igual.
    private static bool NoAutoEat(Loot __instance, GameObject target, ref int __result)
    {
        InvBaseItem item = __instance.item;
        if (!SinglePlayer || item == null || !item.collectable)
            return true;   // so consumivel de verdade (orbe de vida etc.) segue o jogo
        if (target != null && (PetList.IsPet(target) || target.GetComponent<PetExperience>() != null))
            return true;   // pet: come normalmente
        __result = 0;
        return false;
    }

    // ---- G. Inventario sincronizado com o mundo ----
    private static void AfterChunkSave()
    {
        Interlocked.Increment(ref WorldWrites);
    }

    // ---- F. Itens do chao salvos com o inventario ----
    private static void AfterCharSave()
    {
        if (SaveGround && SinglePlayer)
            ItemKeeper.Instance?.SaveGround();
    }

    private static void BeforeLoadWorld()
    {
        if (SaveGround && SinglePlayer)
            ItemKeeper.Instance?.LeaveWorld();
    }

    // ---- utilitarios ----
    public static string WorldFolder()
    {
        try
        {
            if (TerrainLoader.GlobalPersistence is FSWorldPersistence fs && directoryField.GetValue(fs) is DirectoryInfo dir)
                return dir.FullName;
        }
        catch (Exception) { }
        return null;
    }

    public static bool Busy(Loot loot) => flyingRef(loot) || targetRef(loot) != null;

    public static void SetCount(Loot loot, int count) => setCountMethod.Invoke(loot, new object[] { count });

    public static GameObject Root(Loot loot) => loot.transform.parent == null ? loot.gameObject : loot.transform.parent.gameObject;

    public static bool Persistable(Loot loot)
    {
        InvBaseItem item = loot.item;
        return loot != null && loot.isActiveAndEnabled && item != null && item.name != "Diamond" && loot.count > 0 && !Busy(loot);
    }
}

internal sealed class ItemKeeper : MonoBehaviour
{
    public static ItemKeeper Instance;

    private struct Saved
    {
        public string Name;
        public ushort Data, Paint;
        public int Count;
        public Vector3 Position;
        public float Remaining;   // segundos de vida restantes (como o Age do Minecraft)
    }

    // Quando cada item apareceu (ou a idade herdada), para juntar mantendo o tempo
    // do mais novo e salvar a vida restante, como o Minecraft (age = min ao juntar,
    // "Age" salvo com o item).
    private readonly Dictionary<Loot, float> born = new Dictionary<Loot, float>();
    private readonly List<Loot> deadIds = new List<Loot>();
    private float nextPrune;

    private float BornOf(Loot loot, float now)
    {
        if (!born.TryGetValue(loot, out float t))
        {
            t = now;
            born[loot] = t;
        }
        return t;
    }

    private float RemainingOf(Loot loot, float now) =>
        Mathf.Max(1f, loot.timeBeforeDestroy - (now - BornOf(loot, now)));

    private void Prune(float now)
    {
        if (now < nextPrune)
            return;
        nextPrune = now + 30f;
        deadIds.Clear();
        foreach (var key in born.Keys)
            if (key == null)   // destruido (comparacao da Unity)
                deadIds.Add(key);
        foreach (var key in deadIds)
            born.Remove(key);
    }

    private const string FileName = "BSMod_itens_no_chao.txt";
    private string loadedFolder;
    private readonly List<Saved> pending = new List<Saved>();
    private float nextMerge, nextSpawn, lastSync;
    private int syncedWrites;

    private void Awake()
    {
        Instance = this;
        // Voltou ao menu: a cena (e os itens dela) acabou; o save de saida do jogo ja
        // gravou o arquivo. Zera sem gravar, para reler ao entrar de novo.
        UnityEngine.SceneManagement.SceneManager.activeSceneChanged += (_, scene) =>
        {
            if (scene.name == "Menu")
            {
                pending.Clear();
                loadedFolder = null;
            }
        };
    }

    private static bool WorldActive() =>
        MasterDatabase.instance != null && MasterDatabase.instance.terrain != null && MasterDatabase.instance.terrain.world != null;

    private void Update()
    {
        if (!ItemTweaks.SinglePlayer)
            return;
        float now = Time.unscaledTime;
        string folder = ItemTweaks.WorldFolder();
        if (folder != loadedFolder)
        {
            // Mundo novo (ou saiu para o menu): le os itens salvos dele.
            pending.Clear();
            loadedFolder = folder;
            if (folder != null && ItemTweaks.SaveGround)
                Read(folder);
            syncedWrites = ItemTweaks.WorldWrites;
            lastSync = now;
        }
        if (folder == null)
            return;
        if (now >= nextSpawn)
        {
            nextSpawn = now + 0.5f;
            SpawnPending();
        }
        if (now >= nextMerge)
        {
            nextMerge = now + 0.5f;
            if (ItemTweaks.Merge)
                MergeNearby();
            else
                foreach (var loot in FindObjectsByType<Loot>(FindObjectsSortMode.None))
                    if (loot != null)
                        BornOf(loot, Time.time);
            Prune(now);
        }
        if (ItemTweaks.SyncInventory)
            SyncInventory(now);
        if (now >= nextVisual)
        {
            nextVisual = now + 0.2f;
            ItemVisuals.Tick();
        }
        if (ItemTweaks.PushOut && now >= nextPush)
        {
            nextPush = now + 0.05f;
            PushOutOfBlocks(0.05f);
        }
    }

    // ---- Item dentro de bloco (Minecraft: Entity.moveTowardsClosestSpace) ----
    // Vai pelo lado livre mais perto (ou para cima, se nenhum estiver livre) a ~2
    // blocos/s. A fisica que o jogo desliga de vez ("grudento") volta ao sair do
    // bloco ou ao ficar sem chao, para o item cair como no Minecraft.
    private float nextVisual, nextPush, nextLootScan;
    private readonly List<Loot> allLoot = new List<Loot>();
    private static readonly Vector3Int[] Sides =
    {
        Vector3Int.up, Vector3Int.left, Vector3Int.right, new Vector3Int(0, 0, -1), new Vector3Int(0, 0, 1), Vector3Int.down
    };

    private void PushOutOfBlocks(float dt)
    {
        IWorld world = WorldActive() ? MasterDatabase.instance.terrain.world : null;
        if (world == null)
            return;
        float now = Time.unscaledTime;
        if (now >= nextLootScan)
        {
            nextLootScan = now + 0.5f;
            allLoot.Clear();
            allLoot.AddRange(FindObjectsByType<Loot>(FindObjectsSortMode.None));
        }
        foreach (Loot loot in allLoot)
        {
            if (loot == null || ItemTweaks.Busy(loot))
                continue;
            Transform t = loot.transform;
            Vector3 p = t.position + Vector3.up * 0.1f;
            int x = Mathf.FloorToInt(p.x), y = Mathf.FloorToInt(p.y), z = Mathf.FloorToInt(p.z);
            Block here = world[x, y, z];
            ItemMotor motor = loot.GetComponent<ItemMotor>();
            if (here.type == BlockTypes.Unknown)
                continue;
            if (here.IsSolid)
            {
                Vector3 frac = new Vector3(p.x - x, p.y - y, p.z - z);
                Vector3Int best = Vector3Int.up;
                float bestDistance = float.MaxValue;
                foreach (Vector3Int d in Sides)
                {
                    if (world[x + d.x, y + d.y, z + d.z].IsSolid)
                        continue;
                    float distance = d.x > 0 ? 1f - frac.x : d.x < 0 ? frac.x
                        : d.y > 0 ? 1f - frac.y : d.y < 0 ? frac.y
                        : d.z > 0 ? 1f - frac.z : frac.z;
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        best = d;
                    }
                }
                t.position += (Vector3)best * (2f * dt);
                if (motor != null)
                    motor.velocity = Vector3.zero;
                continue;
            }
            // Fora de bloco com a fisica desligada e sem chao: volta a cair.
            if (ItemTweaks.KeepPhysics && motor != null && !motor.enabled && !world[x, Mathf.FloorToInt(p.y - 0.2f), z].IsSolid)
            {
                var controller = loot.GetComponent<AABBCharacterController>();
                if (controller != null)
                    controller.enabled = true;
                motor.enabled = true;
            }
        }
    }

    // ---- G ----
    private void SyncInventory(float now)
    {
        int writes = ItemTweaks.WorldWrites;
        if (writes == syncedWrites || now - lastSync < 45f)
            return;
        syncedWrites = writes;
        lastSync = now;
        try
        {
            if (PlayerStateSave.instance == null || CharPrefs.Current() == null)
                return;
            PlayerItemStorage.PersistAllToCharPrefs();
            CharPrefs.Current().Save();   // o patch salva os itens do chao junto
        }
        catch (Exception e)
        {
            ItemTweaks.Log.LogWarning("Itens: sincronizar inventario falhou: " + e.Message);
        }
    }

    // ---- D ----
    private readonly List<Loot> scratch = new List<Loot>();

    private void MergeNearby()
    {
        scratch.Clear();
        float clock = Time.time;
        foreach (var loot in FindObjectsByType<Loot>(FindObjectsSortMode.None))
        {
            if (loot == null)
                continue;
            BornOf(loot, clock);
            if (!ItemTweaks.Persistable(loot))
                continue;
            InvBaseItem item = loot.item;
            if (item.requestDrop || (item.durability > 1 && !item.alwaysCombine))
                continue;
            scratch.Add(loot);
            if (scratch.Count >= 600)
                break;
        }
        for (int i = 0; i < scratch.Count; i++)
        {
            Loot a = scratch[i];
            if (a == null)
                continue;
            Vector3 pa = a.transform.position;
            for (int j = i + 1; j < scratch.Count; j++)
            {
                Loot b = scratch[j];
                if (b == null || b.item != a.item || b.data != a.data || b.paintData != a.paintData || b.GetType() != a.GetType())
                    continue;
                Vector3 d = b.transform.position - pa;
                if (Mathf.Abs(d.x) > 1f || Mathf.Abs(d.z) > 1f || Mathf.Abs(d.y) > 0.6f)
                    continue;
                // Fica o mais novo (mais vida restante): igual ao age = min do Minecraft.
                Loot keep = BornOf(a, clock) >= BornOf(b, clock) ? a : b;
                Loot gone = keep == a ? b : a;
                try
                {
                    ItemTweaks.SetCount(keep, keep.count + gone.count);
                    gone.count = 0;
                    Destroy(ItemTweaks.Root(gone));
                }
                catch (Exception e)
                {
                    ItemTweaks.Log.LogWarning("Itens: juntar falhou: " + e.Message);
                    return;
                }
                if (gone == a)
                {
                    scratch[i] = null;
                    break;
                }
                scratch[j] = null;
            }
        }
    }

    // ---- F ----
    public void SaveGround()
    {
        string folder = ItemTweaks.WorldFolder();
        if (folder == null || !WorldActive())
            return;
        if (folder != loadedFolder)
        {
            // Salvou antes do primeiro Update deste mundo: le o que ja havia antes de
            // regravar (senao o arquivo perderia os itens ainda nao recriados).
            pending.Clear();
            loadedFolder = folder;
            Read(folder);
        }
        Write(folder, true);
    }

    public void LeaveWorld()
    {
        string folder = ItemTweaks.WorldFolder();
        // So com um mundo de verdade aberto (no carregamento vindo do menu nao ha
        // itens vivos e gravar apagaria os salvos).
        if (folder != null && folder == loadedFolder && WorldActive())
            Write(folder, true);
        // Os itens deste mundo nao vao para o proximo.
        foreach (var loot in FindObjectsByType<Loot>(FindObjectsSortMode.None))
            if (loot != null)
                Destroy(ItemTweaks.Root(loot));
        pending.Clear();
        loadedFolder = null;
    }

    private void Write(string folder, bool includeLive)
    {
        var lines = new List<string>();
        var ci = CultureInfo.InvariantCulture;
        if (includeLive)
        {
            foreach (var loot in FindObjectsByType<Loot>(FindObjectsSortMode.None))
            {
                if (!ItemTweaks.Persistable(loot))
                    continue;
                Vector3 p = loot.transform.position;
                lines.Add(string.Join("\t", loot.item.name, loot.data.ToString(ci), loot.paintData.ToString(ci), loot.count.ToString(ci),
                    p.x.ToString("R", ci), p.y.ToString("R", ci), p.z.ToString("R", ci),
                    RemainingOf(loot, Time.time).ToString("R", ci)));
            }
        }
        foreach (var s in pending)
            lines.Add(string.Join("\t", s.Name, s.Data.ToString(ci), s.Paint.ToString(ci), s.Count.ToString(ci),
                s.Position.x.ToString("R", ci), s.Position.y.ToString("R", ci), s.Position.z.ToString("R", ci),
                s.Remaining.ToString("R", ci)));
        string path = Path.Combine(folder, FileName);
        string temp = path + ".tmp";
        try
        {
            File.WriteAllLines(temp, lines);
            if (File.Exists(path))
                File.Replace(temp, path, null);
            else
                File.Move(temp, path);
        }
        catch (Exception e)
        {
            ItemTweaks.Log.LogWarning("Itens: salvar itens do chao falhou: " + e.Message);
        }
    }

    private void Read(string folder)
    {
        string path = Path.Combine(folder, FileName);
        if (!File.Exists(path))
            return;
        var ci = CultureInfo.InvariantCulture;
        try
        {
            foreach (string line in File.ReadAllLines(path))
            {
                string[] f = line.Split('\t');
                if (f.Length < 7)
                    continue;
                pending.Add(new Saved
                {
                    Name = f[0],
                    Data = ushort.Parse(f[1], ci),
                    Paint = ushort.Parse(f[2], ci),
                    Count = int.Parse(f[3], ci),
                    Position = new Vector3(float.Parse(f[4], ci), float.Parse(f[5], ci), float.Parse(f[6], ci)),
                    Remaining = f.Length > 7 ? float.Parse(f[7], ci) : ItemTweaks.Lifetime
                });
            }
            if (pending.Count > 0)
                ItemTweaks.Log.LogInfo("Itens: " + pending.Count + " itens do chao salvos neste mundo; voltam quando o chunk carregar.");
        }
        catch (Exception e)
        {
            ItemTweaks.Log.LogWarning("Itens: ler itens do chao falhou: " + e.Message);
        }
    }

    // Recria os itens salvos quando o chunk onde estavam carrega (antes disso
    // cairiam pelo terreno que ainda nao existe).
    private void SpawnPending()
    {
        if (pending.Count == 0)
            return;
        IWorld world = MasterDatabase.instance != null && MasterDatabase.instance.terrain != null ? MasterDatabase.instance.terrain.world : null;
        GameObject inventory = GameObject.FindWithTag("Inventory");
        InventoryCollector collector = inventory != null ? inventory.GetComponent<InventoryCollector>() : null;
        if (world == null || collector == null)
            return;
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            Saved s = pending[i];
            int x = Mathf.FloorToInt(s.Position.x), y = Mathf.FloorToInt(s.Position.y), z = Mathf.FloorToInt(s.Position.z);
            if (world[x, y, z].type == BlockTypes.Unknown || world[x, y - 1, z].type == BlockTypes.Unknown)
                continue;
            pending.RemoveAt(i);
            InvBaseItem item = InvDatabase.FindByName(s.Name);
            if (item == null)
                continue;
            try
            {
                // A vida restante volta pelo modificador de tempo do jogo (o patch de
                // tempo multiplica a base de 60 s pelo tempo configurado).
                float life = ItemTweaks.Lifetime > 0f ? ItemTweaks.Lifetime : 60f;
                float modifier = Mathf.Clamp(s.Remaining / life, 0.02f, 3f);
                GameObject spawned = collector.SpawnDroppedItem(s.Position + Vector3.up * 0.05f, item, s.Data, s.Count, true, modifier, s.Paint);
                if (spawned != null)
                    foreach (var loot in spawned.GetComponentsInChildren<Loot>(true))
                        born[loot] = Time.time;
            }
            catch (Exception e)
            {
                ItemTweaks.Log.LogWarning("Itens: recriar " + s.Name + " falhou: " + e.Message);
            }
        }
    }
}
