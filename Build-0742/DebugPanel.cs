using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Blocksters.MathLib;
using Blocksters.Terrain.chunk;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;

// Painel TEMPORARIO de testes do balanceamento (tecla Insert). Abas com as ferramentas da
// lista de testes: viagem por tier, jogador, itens, mobs/bosses, pets, baus, quests e
// receitas. Mostra os numeros que o mod aplicou.
internal sealed class DebugPanel : MonoBehaviour
{
    private static Key toggleKey = Key.Insert;
    private static bool immortal;
    private static DebugPanel instance;

    private bool open;
    private int tab;
    private static readonly string[] Tabs = { "Jogador", "Viagem", "Itens", "Mobs", "Pets", "Baus", "Quests", "Arte" };
    private Rect window = new Rect(20, 60, 640, 680);
    private Vector2 scroll;
    private float nextScan;
    private readonly List<MobLvl> mobs = new List<MobLvl>();
    private readonly List<PetExperience> pets = new List<PetExperience>();
    private GUIStyle mono;
    private string itemName = "Grace", itemCount = "9", mobName = "DarkBoss";
    private string chestResult = "";
    private string travelStatus = "";
    private bool travelling;
    private bool cursorFreed;

    public static void Install(string key, BepInEx.Logging.ManualLogSource log)
    {
        if (!string.IsNullOrEmpty(key) && Enum.TryParse(key, true, out Key k))
            toggleKey = k;
        try
        {
            new Harmony("blockstory.terrain.renderer.debug").Patch(AccessTools.Method(typeof(PlayerHealth), "Attacked"),
                prefix: new HarmonyMethod(typeof(DebugPanel), nameof(ImmortalPrefix)));
        }
        catch (Exception e) { log.LogWarning("Debug: " + e.Message); }
        var go = new GameObject("Block Story mod debug");
        DontDestroyOnLoad(go);
        go.hideFlags = HideFlags.HideAndDontSave;
        instance = go.AddComponent<DebugPanel>();
        log.LogInfo("Debug: painel de testes na tecla " + toggleKey + ".");
    }

    private static bool ImmortalPrefix(float adj) => !(immortal && adj < 0f);

    // ------------------------------------------------------------ ciclo

    private void Update()
    {
        var kb = Keyboard.current;
        if (kb != null && kb[toggleKey].wasPressedThisFrame)
        {
            open = !open;
            if (!open && cursorFreed)
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
                cursorFreed = false;
            }
        }
        // Com o painel aberto o cursor fica solto (o jogo trava no centro e os botoes
        // nao recebiam o clique).
        if (open && (Cursor.lockState != CursorLockMode.None || !Cursor.visible))
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            cursorFreed = true;
        }
        if (!open || Time.unscaledTime < nextScan)
            return;
        nextScan = Time.unscaledTime + 0.5f;
        mobs.Clear();
        pets.Clear();
        PlayerHealth p = PlayerHealth.Instance;
        if (p == null)
            return;
        Vector3 at = p.transform.position;
        foreach (var m in FindObjectsByType<MobLvl>(FindObjectsInactive.Exclude))
        {
            if (m == null || m.GetComponent<PetExperience>() != null)
                continue;
            var b = m.GetComponent<BehaviourController>();
            if (b == null || b.mobType != BehaviourController.MobType.Enemy)
                continue;
            if (Vector3.Distance(m.transform.position, at) <= 60f)
                mobs.Add(m);
        }
        mobs.Sort((a, b) => Vector3.Distance(a.transform.position, at).CompareTo(Vector3.Distance(b.transform.position, at)));
        if (mobs.Count > 12)
            mobs.RemoveRange(12, mobs.Count - 12);
        foreach (var pe in FindObjectsByType<PetExperience>(FindObjectsInactive.Exclude))
            if (pe != null)
                pets.Add(pe);
    }

    private void OnGUI()
    {
        if (!open)
            return;
        if (mono == null)
            mono = new GUIStyle(GUI.skin.label) { fontSize = 12, wordWrap = true, richText = true };
        window = GUILayout.Window(0x5B5D, window, Draw, "Testes do balanceamento (" + toggleKey + ")");
    }

    private static string F(float v) => v.ToString("0.#");

    private void Draw(int id)
    {
        tab = GUILayout.Toolbar(tab, Tabs);
        scroll = GUILayout.BeginScrollView(scroll);
        try
        {
            PlayerHealth p = PlayerHealth.Instance;
            if (p == null)
                GUILayout.Label("Entre num mundo.", mono);
            else
                switch (tab)
                {
                    case 0: DrawPlayer(p); break;
                    case 1: DrawTravel(p); break;
                    case 2: DrawItems(); break;
                    case 3: DrawMobs(p); break;
                    case 4: DrawPets(); break;
                    case 5: DrawChests(p); break;
                    case 6: DrawQuests(); break;
                    case 7: DrawArt(p); break;
                }
        }
        catch (Exception e)
        {
            GUILayout.Label("Erro: " + e.Message, mono);
        }
        finally
        {
            GUILayout.EndScrollView();
            GUI.DragWindow();
        }
    }

    private static bool Button(string text, float w = 0f) =>
        w > 0f ? GUILayout.Button(text, GUILayout.Width(w)) : GUILayout.Button(text);

    // ------------------------------------------------------------ jogador

    private void DrawPlayer(PlayerHealth p)
    {
        var sb = new StringBuilder();
        Vector3 pos = p.transform.position;
        sb.AppendLine($"Tier do lugar: <b>T{CombatBalance.LocationTier(pos)}</b>   y {F(pos.y)}   dist. horizontal {F(new Vector2(pos.x, pos.z).magnitude)}");
        var a = p.attributes;
        var exp = p.GetComponent<Experience>();
        var stats = FindStats();
        if (exp != null)
            sb.AppendLine($"Nivel {exp.curLvl} de no maximo {LevelTweaks.MaxLevel} (arvore completa = {ProgressionRules.NeededPoints} pontos)   pontos livres {(stats != null ? stats.skillPoints.ToString() : "?")}");
        if (a?[InvStat.Identifier.Breath] is CharacterAttribute fol)
            sb.AppendLine($"Folego: pontos {F(fol.baseMaxValue)} de no maximo {30 + ProgressionRules.BreathPointCap * 5}");
        CharacterAttribute hp = a?[InvStat.Identifier.Health];
        if (hp != null)
            sb.AppendLine($"Vida {F(p.GetHealth())}/{F(p.GetMaxHealth())}  (pontos {F(hp.baseMaxValue)} de no maximo {100 + ProgressionRules.HealthPointCap * 10}; equipamento +{F(ProgressionRules.GearBonus(hp))})");
        if (a?[InvStat.Identifier.Mana] is CharacterAttributeScaled mana)
            sb.AppendLine($"Mana {F(mana.value)}/{F(mana.maxValue)}  (pontos {F(mana.baseMaxValue)} de no maximo {100 + ProgressionRules.ManaPointCap * 10})");
        CharacterAttribute arm = a?[InvStat.Identifier.Armor];
        if (arm != null)
        {
            float v = arm.maxValue * CombatBalance.ArmorScale;
            sb.AppendLine($"Armadura {F(arm.maxValue)}  -> reduz {F(100f - 10000f / (100f + v))}% do dano de combate");
        }
        if (a != null)
            sb.AppendLine($"Bonus do equipamento: espada +{F(ProgressionRules.GearBonus(a[InvStat.Identifier.SwordDamage]))}  magia +{F(ProgressionRules.GearBonus(a[InvStat.Identifier.MagicDamage]))}  arco +{F(ProgressionRules.GearBonus(a[InvStat.Identifier.BowDamage]))}  arma de fogo +{F(ProgressionRules.GearBonus(a[InvStat.Identifier.GunDamage]))}");
        sb.AppendLine("Pontos ja gastos: espada " + F(a?[InvStat.Identifier.SwordDamage]?.baseMaxValue ?? 0) + ", magia " + F(a?[InvStat.Identifier.MagicDamage]?.baseMaxValue ?? 0)
                      + ", arco " + F(a?[InvStat.Identifier.BowDamage]?.baseMaxValue ?? 0) + ", arma " + F(a?[InvStat.Identifier.GunDamage]?.baseMaxValue ?? 0) + " (devem ser 0)");
        InvGameItem w = p.equipment != null ? p.equipment.GetItem(InvBaseItem.Slot.Weapon) : null;
        if (w != null && w.baseItem != null)
            sb.AppendLine($"Arma na mao: <b>{w.baseItem.name}</b>  durab. {w.count}/{w.baseItem.durability}  golpe ~{F(WeaponHit(w.baseItem, a))}  {WeaponParts(w.baseItem, a)}");
        else
            sb.AppendLine("Arma na mao: (nada)");
        GUILayout.Label(sb.ToString(), mono);

        GUILayout.BeginHorizontal();
        if (Button("Curar", 70)) p.AddjustCurrentHealth(p.GetMaxHealth());
        immortal = GUILayout.Toggle(immortal, " Imortal (nada te fere)");
        GUILayout.EndHorizontal();
        GUILayout.BeginHorizontal();
        if (Button("+1 nivel", 80)) AddLevels(exp, 1);
        if (Button("+10 niveis", 90)) AddLevels(exp, 10);
        if (Button("+50 niveis", 90)) AddLevels(exp, 50);
        if (Button("Devolver todos os pontos", 180) && stats != null) stats.ResetSkillsPurchase();
        GUILayout.EndHorizontal();
        GUILayout.Label("Teste: tente subir dano na tela de habilidades (nao deve fazer nada) e vida/mana ate o teto.", mono);
    }

    private static StatsCollector FindStats()
    {
        foreach (var s in Resources.FindObjectsOfTypeAll<StatsCollector>())
            if (s != null && s.gameObject.scene.IsValid())
                return s;
        return null;
    }

    private static void AddLevels(Experience exp, int n)
    {
        if (exp == null)
            return;
        var tr = Traverse.Create(exp);
        for (int i = 0; i < n; i++)
        {
            int need = tr.Property("maxExp").GetValue<int>() - exp.curExp + 1;
            exp.AddjustCurrentExperience(Mathf.Max(1, need));
        }
    }

    private static float Bonus(InvEffect.Identifier id, CharacterAttributeList a)
    {
        if (a == null) return 0f;
        if (id == InvEffect.Identifier.SwordDamage) return ProgressionRules.GearBonus(a[InvStat.Identifier.SwordDamage]);
        if (id == InvEffect.Identifier.BowDamage) return ProgressionRules.GearBonus(a[InvStat.Identifier.BowDamage]);
        if (id == InvEffect.Identifier.GunDamage) return ProgressionRules.GearBonus(a[InvStat.Identifier.GunDamage]);
        if (InvEffect.IsElemental(id)) return ProgressionRules.GearBonus(a[InvStat.Identifier.MagicDamage]);
        return 0f;
    }

    private static float WeaponHit(InvBaseItem it, CharacterAttributeList a)
    {
        float t = 0f;
        if (it.effects != null)
            foreach (var e in it.effects)
                if (e != null && e.amount > 0f && e.duration <= 0f)
                    t += e.amount + Bonus(e.id, a);
        return t;
    }

    private static string WeaponParts(InvBaseItem it, CharacterAttributeList a)
    {
        var parts = new List<string>();
        if (it.effects != null)
            foreach (var e in it.effects)
                if (e != null && e.amount > 0f && e.duration <= 0f)
                {
                    float b = Bonus(e.id, a);
                    parts.Add(e.id + " " + F(e.amount) + (b > 0f ? " +" + F(b) : ""));
                }
        return "[" + string.Join(", ", parts) + "]";
    }

    // ------------------------------------------------------------ viagem

    private struct Place
    {
        public string Name;
        public float X, Z, Top, Bottom;
    }

    private static readonly Place[] Places =
    {
        new Place { Name = "T1 superficie perto do spawn", X = 300, Z = 300, Top = 191, Bottom = -60 },
        new Place { Name = "T2 superficie longe (2500)", X = 2500, Z = 0, Top = 191, Bottom = -60 },
        new Place { Name = "T2 caverna (abaixo de y 0)", X = 300, Z = 300, Top = -2, Bottom = -190 },
        new Place { Name = "T3 ceu 1", X = 300, Z = 300, Top = 319, Bottom = 192 },
        new Place { Name = "T3 ceu 2", X = 300, Z = 300, Top = 415, Bottom = 320 },
        new Place { Name = "T3 hades", X = 300, Z = 300, Top = -193, Bottom = -575 },
        new Place { Name = "T4 espaco 1", X = 300, Z = 300, Top = 639, Bottom = 512 },
        new Place { Name = "T4 espaco 2", X = 300, Z = 300, Top = 767, Bottom = 640 },
        new Place { Name = "T5 espaco 3", X = 300, Z = 300, Top = 895, Bottom = 768 },
        new Place { Name = "T5 espaco 4", X = 300, Z = 300, Top = 1023, Bottom = 896 },
    };

    private void DrawTravel(PlayerHealth p)
    {
        GUILayout.Label("Teleporta e procura chao na camada (voce fica parado e imortal ate achar). Para testar forca dos mobs e baus por tier.", mono);
        foreach (var pl in Places)
            if (Button(pl.Name) && !travelling)
                StartCoroutine(Travel(p, pl));
        if (Button("Voltar ao centro (0, 0)") && !travelling)
            StartCoroutine(Travel(p, new Place { Name = "centro", X = 0, Z = 0, Top = 191, Bottom = -60 }));
        if (!string.IsNullOrEmpty(travelStatus))
            GUILayout.Label(travelStatus, mono);
    }

    private IEnumerator Travel(PlayerHealth p, Place pl)
    {
        travelling = true;
        bool wasImmortal = immortal;
        immortal = true;
        Vector3 hold = new Vector3(pl.X + 0.5f, pl.Top + 2f, pl.Z + 0.5f);
        float until = Time.unscaledTime + 25f;
        Vector3? found = null;
        while (Time.unscaledTime < until && p != null)
        {
            p.transform.position = hold;
            travelStatus = $"{pl.Name}: carregando terreno... {Mathf.CeilToInt(until - Time.unscaledTime)} s";
            found = FindGround(pl);
            if (found.HasValue)
                break;
            yield return new WaitForSeconds(0.25f);
        }
        if (p != null && found.HasValue)
        {
            p.transform.position = found.Value;
            travelStatus = $"{pl.Name}: em {found.Value} (tier T{CombatBalance.LocationTier(found.Value)}).";
        }
        else
            travelStatus = $"{pl.Name}: nao achei chao a tempo; voce esta flutuando em {hold}.";
        yield return new WaitForSeconds(3f);
        immortal = wasImmortal;
        travelling = false;
    }

    // Coluna com bloco solido e 2 de ar em cima, dentro da faixa da camada, perto do alvo.
    private static Vector3? FindGround(Place pl)
    {
        IWorld w = TerrainLoader.instance != null ? TerrainLoader.instance.world : null;
        if (w == null)
            return null;
        int cx = Mathf.FloorToInt(pl.X), cz = Mathf.FloorToInt(pl.Z);
        for (int r = 0; r <= 48; r += 4)
            for (int dx = -r; dx <= r; dx += 4)
                for (int dz = -r; dz <= r; dz += 4)
                {
                    if (Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dz)) != r)
                        continue;
                    int x = cx + dx, z = cz + dz;
                    for (int y = (int)pl.Top; y > (int)pl.Bottom; y--)
                    {
                        Block b = w[x, y, z];
                        if (!b.IsSolid || b.type.liquid)
                            continue;
                        if (!w[x, y + 1, z].IsSolid && !w[x, y + 2, z].IsSolid && !w[x, y + 1, z].type.liquid)
                            return new Vector3(x + 0.5f, y + 1.05f, z + 0.5f);
                        break;
                    }
                }
        return null;
    }

    // ------------------------------------------------------------ itens

    private static readonly (string label, string[] items)[] Kits =
    {
        ("Conjunto T1 Goblin", new[] { "Goblin Helmet", "Goblin Armor", "Goblin Pants" }),
        ("Conjunto T2 Warrior", new[] { "Skeletone Helmet", "Warrior Armor", "Warrior Pants", "Warrior Boots" }),
        ("Conjunto T3 Dragon", new[] { "Dragon Helmet", "Dragon Armor", "Dragon Pants", "Dragon Boots" }),
        ("Conjunto T4 Amber", new[] { "Amber Helmet", "Amber Armor", "Amber Pants", "Amber Boots" }),
        ("Conjunto T5 Cosmic", new[] { "Cosmic Helmet", "Cosmic Armor", "Cosmic Pants", "Cosmic Boots" }),
        ("Armas T1", new[] { "Sword", "Short Sword", "Long Sword", "Hunting Knife" }),
        ("Armas T2", new[] { "Epic Sword", "Great Sword", "Crystal Sword", "Battle Axe", "Magic", "Fire Magic", "Trident" }),
        ("Armas T3", new[] { "Fire Axe", "Ice Axe", "Dark Axe", "Angelic Swords", "Phoenix Swords", "Tentackle Magic" }),
        ("Armas T4", new[] { "Ember Sword", "Gale Sword", "Sunshard", "World Breaker" }),
        ("Arma T5", new[] { "Heavy Metal Swords" }),
        ("Arco + flechas", new[] { "Bow", "Arrow*64", "Fire Arrow*32", "Magic Arrow*32" }),
        ("Armas de fogo + municao", new[] { "Gun", "Bullet*64", "Mashine Gun", "Mashine Gun Bullet*128" }),
        ("Armaduras de pet", new[] { "Old Dragon Armor", "Red Dragon Armor", "Blue Dragon Armor", "Emerald Dragon Armor" }),
        ("Escudos", new[] { "Epic Shield", "Dragon Shield", "Phoenix Shield" }),
        ("Pocoes", new[] { "Health Potion*10", "Mana Potion*10" }),
    };

    private void DrawItems()
    {
        GUILayout.Label("Itens vao para o inventario (arma/armadura com durabilidade cheia). Vista e compare na aba Jogador.", mono);
        foreach (var (label, items) in Kits)
            if (Button(label + "  (" + string.Join(", ", items) + ")"))
                foreach (string s in items)
                {
                    string[] parts = s.Split('*');
                    Give(parts[0], parts.Length > 1 ? int.Parse(parts[1]) : 0);
                }
        GUILayout.Space(6);
        GUILayout.BeginHorizontal();
        GUILayout.Label("Item:", GUILayout.Width(40));
        itemName = GUILayout.TextField(itemName, GUILayout.Width(220));
        GUILayout.Label("Qtd:", GUILayout.Width(32));
        itemCount = GUILayout.TextField(itemCount, GUILayout.Width(50));
        if (Button("Dar", 60))
            Give(itemName.Trim(), int.TryParse(itemCount, out int n) ? n : 1);
        GUILayout.EndHorizontal();
    }

    // count 0 = 1 unidade (com durabilidade cheia se tiver).
    private static void Give(string name, int count)
    {
        InvBaseItem it = InvDatabase.FindByName(name);
        if (it == null)
        {
            Notify.Notification("Item nao existe: " + name, Color.red);
            return;
        }
        int c = it.durability > 1 ? it.durability : Mathf.Max(1, count);
        var go = GameObject.FindGameObjectWithTag("Inventory");
        var col = go != null ? go.GetComponent<InventoryCollector>() : null;
        if (col == null || !col.Collect(name, 0, c))
            Notify.Notification("Inventario cheio: " + name, Color.yellow);
    }

    // ------------------------------------------------------------ mobs

    private static readonly string[] SpawnBosses = { "GiantSpider", "DarkBoss", "TRex", "Hydra", "Shiva", "Ashkore", "DragonWorm", "Mati",
                                                     "Manticore", "Pegasus", "DragonLord", "UndeadDragon", "SwampGolem" };
    private static readonly string[] SpawnOthers = { "OrbisFelix", "InfelixCentrum", "Dagi", "Mech", "Screl", "Liopleurodon", "Tentaclon",
                                                     "Spider", "Werewoolf", "SkeletonDark", "Barlog", "Raptor" };

    private void DrawMobs(PlayerHealth p)
    {
        GUILayout.Label("Spawnar na frente (8 blocos):", mono);
        SpawnRow(p, "Bosses", SpawnBosses);
        SpawnRow(p, "Elites e comuns", SpawnOthers);
        GUILayout.BeginHorizontal();
        mobName = GUILayout.TextField(mobName, GUILayout.Width(200));
        if (Button("Spawnar", 80)) Spawn(p, mobName.Trim());
        GUILayout.EndHorizontal();

        GUILayout.Space(6);
        GUILayout.Label($"<b>Perto (60 blocos): {mobs.Count}</b>", mono);
        foreach (var m in mobs)
        {
            if (m == null)
                continue;
            var h = m.GetComponent<Health>();
            var b = m.GetComponent<BehaviourController>();
            var d = m.GetComponent<BossDirector>();
            int t = CombatBalance.LocationTier(m.transform.position);
            string boss = d != null ? $"  <color=#ffcc66>BOSS{(d.Entrenched ? " - nao te alcanca: " + d.Reason : "")}</color>" : "";
            float dist = Vector3.Distance(m.transform.position, p.transform.position);
            GUILayout.Label($"<b>{BossRules.Key(m.gameObject)}</b> ({F(dist)} m)  nv {m.lvl}  forca {F(m.lvlStrModifier)} (lugar T{t})  vida {F(h != null ? h.curHealth : 0)}/{F(h != null ? h.GetMaxHealth() : 0)}  golpe {F(b.attackDamage)}  projetil {F(b.fireball != null ? b.fireball.demage : 0)}{boss}", mono);
            GUILayout.BeginHorizontal();
            if (Button("Matar", 60) && h != null) Kill(h, p);
            if (Button("Vida 50%", 70) && h != null) h.AddjustCurrentHealth(h.GetMaxHealth() * 0.5f - h.curHealth);
            if (Button("Vida 10%", 70) && h != null) h.AddjustCurrentHealth(h.GetMaxHealth() * 0.1f - h.curHealth);
            GUILayout.EndHorizontal();
        }
        if (Button("Matar todos os mobs perto"))
            foreach (var m in mobs)
                if (m != null && m.GetComponent<Health>() is Health h) Kill(h, p);
    }

    private static void SpawnRow(PlayerHealth p, string title, string[] names)
    {
        GUILayout.Label(title + ":", GUILayout.Width(120));
        int i = 0;
        GUILayout.BeginHorizontal();
        foreach (string n in names)
        {
            if (Button(n, 100)) Spawn(p, n);
            if (++i % 5 == 0)
            {
                GUILayout.EndHorizontal();
                GUILayout.BeginHorizontal();
            }
        }
        GUILayout.EndHorizontal();
    }

    private static void Kill(Health h, PlayerHealth p)
    {
        if (h == null || h.IsDead())
            return;
        h.AddjustCurrentHealth(-h.curHealth - 1f);
        if (!h.IsDead())   // escudo/imortal do mob: golpe como se fosse do jogador
            h.Attacked(-(h.GetMaxHealth() * 10f + 1f), p, null, InvEffect.Identifier.NormalDamage);
        if (!h.IsDead())
            Notify.Notification("Nao consegui matar " + BossRules.Key(h.gameObject) + " (invulneravel)", Color.yellow);
    }

    private static void Spawn(PlayerHealth p, string name)
    {
        if (!Enum.TryParse(name, true, out MOBTypes id))
        {
            Notify.Notification("Mob nao existe: " + name, Color.red);
            return;
        }
        var go = GameObject.FindGameObjectWithTag("MOBManager");
        var mm = go != null ? go.GetComponent<MOBManagement>() : null;
        if (mm == null || mm.mobs == null || (int)id >= mm.mobs.Length)
        {
            Notify.Notification("Gerenciador de mobs indisponivel", Color.red);
            return;
        }
        Vector3 fwd = p.transform.forward;
        fwd.y = 0f;
        Vector3 at = p.transform.position + (fwd.sqrMagnitude > 0.01f ? fwd.normalized : Vector3.forward) * 8f;
        var near = new Vector3i(Mathf.FloorToInt(at.x), Mathf.FloorToInt(at.y), Mathf.FloorToInt(at.z));
        Vector3i pos = mm.FindSpawnPosition(near, id, 6);
        if (pos.X == 0 && pos.Y == 0 && pos.Z == 0)
            pos = near;
        // Abre espaco no limite de mobs (do mundo e do tipo) so durante o spawn.
        var spec = mm.mobs[(int)id];
        mm.maxMobs += 20;
        spec.maxCount += 5;
        mm.ForceSpawn(pos, id);
        instance.StartCoroutine(RestoreCaps(mm, spec));
        Notify.Notification("Spawnando " + id + " em " + pos.X + ", " + pos.Y + ", " + pos.Z, Color.white);
    }

    private static IEnumerator RestoreCaps(MOBManagement mm, MOBManagement.MobSpec spec)
    {
        yield return new WaitForSeconds(5f);
        if (mm != null)
            mm.maxMobs -= 20;
        if (spec != null)
            spec.maxCount -= 5;
    }

    // ------------------------------------------------------------ pets

    private void DrawPets()
    {
        GUILayout.Label($"<b>Pets ativos: {pets.Count}</b>  (curva: nv 0 ~150 vida/8 golpe, nv 59 ~900/105, x0.8-1.25 por especie)", mono);
        foreach (var pe in pets)
        {
            if (pe == null)
                continue;
            var h = pe.GetComponent<PetHealth>();
            var b = pe.GetComponent<BehaviourController>();
            var down = pe.GetComponent<PetDowned>();
            float armor = 0f;
            if (h != null && h.stats != null)
                h.stats.TryGetValue(6, out armor);
            GUILayout.Label($"<b>{BossRules.Key(pe.gameObject)}</b>  nv {pe.curLvl}  vida {F(h != null ? h.curHealth : 0)}/{F(h != null ? h.GetMaxHealth() : 0)} (armadura de pet +{F(h != null ? h.maxHealthModifier : 0)})"
                            + $"  golpe {F(b != null ? b.attackDamage : 0)}  projetil {F(b != null && b.fireball != null ? b.fireball.demage : 0)}"
                            + $"  armadura {F(armor)}{(armor > 0f ? $" (-{F(100f - 10000f / (100f + armor))}%)" : "")}"
                            + $"  por nivel +{F(pe.hpEachLvl)} vida +{F(pe.attackEachLvl)} golpe"
                            + (down != null ? $"  <color=#ff9966>CAIDO {Mathf.CeilToInt(down.SecondsLeft)} s</color>" : ""), mono);
            GUILayout.BeginHorizontal();
            if (Button("+1 nivel", 75)) LevelUp(pe, 1);
            if (Button("+10 niveis", 85)) LevelUp(pe, 10);
            if (Button("Nivel max", 80)) LevelUp(pe, 60);
            if (Button("Curar", 60) && h != null) h.AddjustCurrentHealth(h.GetMaxHealth());
            if (Button("Derrubar (testar caido)", 170) && down == null) pe.gameObject.AddComponent<PetDowned>().Begin(BossRules.PetDownedSeconds);
            GUILayout.EndHorizontal();
        }
        if (pets.Count == 0)
            GUILayout.Label("Nenhum pet ativo. Chame um pet para testar.", mono);
    }

    private static void LevelUp(PetExperience pe, int levels)
    {
        for (int i = 0; i < levels; i++)
        {
            int before = pe.curLvl;
            pe.AddjustCurrentExperience(Mathf.Max(1, pe.maxExp - pe.curExp + 1));
            if (pe.curLvl == before)
                break;   // nivel maximo
        }
        pe.SaveStats();
    }

    // ------------------------------------------------------------ baus

    private void DrawChests(PlayerHealth p)
    {
        int here = CombatBalance.LocationTier(p.transform.position);
        if (!ChestRules.Active)
        {
            GUILayout.Label("Baus por tier desligados (config [Baus]).", mono);
            return;
        }
        GUILayout.Label($"Tier do lugar: T{here}. Simular sorteia como um bau novo (nao da itens):", mono);
        GUILayout.BeginHorizontal();
        if (Button("Simular aqui", 110)) chestResult = Simulate(here);
        for (int t = 1; t <= 5; t++)
            if (Button("T" + t, 45)) chestResult = Simulate(t);
        GUILayout.EndHorizontal();
        if (Button("Colocar um bau do mundo novo na frente (abra para sortear)"))
            PlaceChest(p);
        if (!string.IsNullOrEmpty(chestResult))
            GUILayout.Label(chestResult, mono);
    }

    private static string Simulate(int tier)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"<b>Bau de T{tier}</b>:");
        foreach (var r in ChestRules.Roll(tier))
            sb.AppendLine($"  {r.Item} x{r.Count}  (item de T{r.Tier})");
        return sb.ToString();
    }

    private static void PlaceChest(PlayerHealth p)
    {
        IWorld w = TerrainLoader.instance != null ? TerrainLoader.instance.world : null;
        if (w == null)
            return;
        Vector3 fwd = p.transform.forward;
        fwd.y = 0f;
        Vector3 at = p.transform.position + (fwd.sqrMagnitude > 0.01f ? fwd.normalized : Vector3.forward) * 2f;
        var pos = new Vector3i(Mathf.FloorToInt(at.x), Mathf.FloorToInt(at.y + 0.1f), Mathf.FloorToInt(at.z));
        if (w[pos].IsSolid)
        {
            Notify.Notification("Tem bloco ali; olhe para um espaco livre.", Color.yellow);
            return;
        }
        var changes = new Dictionary<Vector3i, Block>(new Vector3iEqualityComparer())
        {
            [pos] = new Block(BlockTypes.Safebox, 1, w[pos].light)
        };
        w.Modify(changes);
        try { BlocksUpdate.UpdateModelBlocks(pos, 1); } catch (Exception) { }
        Notify.Notification("Bau do mundo colocado (tier T" + CombatBalance.LocationTier(at) + ")", Color.white);
    }

    // ------------------------------------------------------------ arte propria

    private static readonly string[] Molds = { "Deer", "Cow", "Werewoolf", "Bear" };

    private void DrawArt(PlayerHealth p)
    {
        GUILayout.Label("Mobs proprios (bundle blockstory-mobs): a arte e vestida sobre um mob do jogo (molde), que da a IA, a vida e o balanceamento.", mono);
        GUILayout.BeginHorizontal();
        if (Button("Item: Spiffo Soul (pet)", 170)) Give(SpiffoContent.ItemName, 1);
        if (Button("NPC Spiffo", 120)) SpiffoContent.SpawnNpc(p);
        GUILayout.EndHorizontal();
        GUILayout.Label("Spiffo sobre:", mono);
        GUILayout.BeginHorizontal();
        foreach (string m in Molds)
            if (Button(m, 100) && Enum.TryParse(m, out MOBTypes id))
                CustomMobs.SpawnOver(p, "Spiffo", id);
        GUILayout.EndHorizontal();
        GUILayout.BeginHorizontal();
        GUILayout.Label($"Giro do modelo: {CustomMobs.Turn:0} graus (vale para os proximos)", mono, GUILayout.Width(330));
        if (Button("+90", 50)) CustomMobs.Turn = (CustomMobs.Turn + 90f) % 360f;
        if (Button("0", 40)) CustomMobs.Turn = 0f;
        GUILayout.EndHorizontal();
        int n = 0;
        foreach (var skin in FindObjectsByType<CustomMobSkin>(FindObjectsInactive.Exclude))
            if (skin != null && skin.Art != null)
            {
                n++;
                if (Button("Girar " + skin.name + " +90 agora"))
                    skin.Art.transform.localRotation *= Quaternion.Euler(0f, 90f, 0f);
            }
        GUILayout.Label(n + " mobs com arte propria no mundo.", mono);
    }

    // ------------------------------------------------------------ quests e receitas

    private static readonly string[] WatchRecipes = { "Angel Wings", "Cannon", "Computer", "Mech Leg Left", "Mech Leg Right", "Rocket Launcher",
                                                      "Ventilation Left", "Ventilation Right", "Rockets", "World Breaker", "Baby Ashkore Soul",
                                                      "Old Dragon Armor", "Red Dragon Armor", "Blue Dragon Armor", "Emerald Dragon Armor" };

    private void DrawQuests()
    {
        QuestManager qm = QuestManager.instance;
        if (qm == null)
            return;
        GUILayout.Label("<b>Quests que eram diarias</b> (conclusoes decidem o ramo: receita/especial cedo). 'Repetir agora' pula o dia do jogo.", mono);
        foreach (var kv in qm.questsTitle)
        {
            Quest q = kv.Value;
            if (q == null || !q.isDaily)
                continue;
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{q.title}  [{q.npcName()}]  conclusoes {q.timesCompleted}  passo {(q.currentStep != null ? q.currentStep.id : "?")}{(q.isActive ? "  (ativa)" : "")}", mono, GUILayout.Width(400));
            if (Button("Repetir agora", 100)) { q.Restart(); q.CheckAvailable(); }
            if (Button("+1 conclusao", 95)) q.Complete();
            GUILayout.EndHorizontal();
        }
        GUILayout.Space(6);
        GUILayout.Label("<b>Receitas acompanhadas</b>", mono);
        var managers = Resources.FindObjectsOfTypeAll<RecipeManager>();
        var sb = new StringBuilder();
        foreach (string r in WatchRecipes)
        {
            string state = "nao achada";
            foreach (var m in managers)
            {
                if (m == null || !m.gameObject.scene.IsValid())
                    continue;
                Recipe rec = m.search(r, clone: false);
                if (rec != null) { state = rec.locked ? "<color=#ff8866>travada</color>" : "<color=#88ff88>liberada</color>"; break; }
            }
            sb.AppendLine($"  {r}: {state}");
        }
        GUILayout.Label(sb.ToString(), mono);
    }
}

internal static class QuestNpcExt
{
    public static string npcName(this Quest q)
    {
        try { return Traverse.Create(q).Field("npc").GetValue<string>() ?? ""; }
        catch (Exception) { return ""; }
    }
}
