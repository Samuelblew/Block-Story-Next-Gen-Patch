using System;
using System.Collections.Generic;
using Blocksters.MathLib;
using Blocksters.Terrain;
using Blocksters.Terrain.chunk;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

// Criaturas marinhas grandes:
//  - Tentaclon, Megalodon e os pre-historicos do espaco ficam 2x maiores.
//  - Os pre-historicos ganham um equivalente nos oceanos da Terra (nome, cor, forca e
//    loot proprios), sorteado nos mares fundos/medios. A variante e marcada no nascimento
//    pelo bioma; o resto do jogo continua vendo o mob original (kills, quests, spawners).
internal static class MobVariants
{
    private sealed class Variant
    {
        public MOBTypes Base;
        public string Key;            // chave no balanceamento
        public string[] Names;        // pt, en, es
        public Color Tint;
        public MOBTypes LootFrom;     // loot de um mob da Terra do mesmo porte
        public JObject Stats;
    }

    private static readonly HashSet<string> Big = new HashSet<string>
    {
        "Tentaclon", "Megalodon", "Tylosaurus", "Liopleurodon", "Dunkleosteus"
    };

    private static readonly Dictionary<MOBTypes, Variant> variants = new Dictionary<MOBTypes, Variant>();
    private static readonly Dictionary<string, Variant> byKey = new Dictionary<string, Variant>();
    private static readonly Dictionary<MOBTypes, LootDrop[]> lootCache = new Dictionary<MOBTypes, LootDrop[]>();
    private static float bigScale = 2f;
    private static bool earth = true;
    private static BepInEx.Logging.ManualLogSource log;

    public static void Install(BepInEx.Logging.ManualLogSource logger, float scale, bool earthVariants)
    {
        log = logger;
        bigScale = Mathf.Clamp(scale, 0.5f, 4f);
        earth = earthVariants;
        Add(MOBTypes.Tylosaurus, "Tylosaurus Terra", new[] { "Mossassauro", "Mosasaur", "Mosasaurio" },
            new Color(0.72f, 0.95f, 0.8f), MOBTypes.Megalodon, 2400f, 55f, 900, 15, 60, Megalodon);
        Add(MOBTypes.Liopleurodon, "Liopleurodon Terra", new[] { "Pliossauro", "Pliosaur", "Pliosaurio" },
            new Color(0.7f, 0.8f, 1f), MOBTypes.Megalodon, 3200f, 70f, 1200, 20, 60, Megalodon);
        Add(MOBTypes.Dunkleosteus, "Dunkleosteus Terra", new[] { "Placodermo", "Placoderm", "Placodermo" },
            new Color(1f, 0.88f, 0.68f), MOBTypes.Shark, 500f, 22f, 220, 5, 50, Shark);
        try
        {
            var h = new Harmony("blockstory.terrain.renderer.mobvariants");
            if (earth)
            {
                h.Patch(AccessTools.Method(typeof(BiomeSpawner), "CreateIndex"),
                    prefix: new HarmonyMethod(typeof(MobVariants), nameof(AddFauna)));
                h.Patch(AccessTools.Method(typeof(MOBManagement), nameof(MOBManagement.ChunkSpawnBiome)),
                    prefix: new HarmonyMethod(typeof(MobVariants), nameof(MarkSpawn)));
            }
            h.Patch(AccessTools.Method(typeof(MobLvl), "Calculate"),
                prefix: new HarmonyMethod(typeof(MobVariants), nameof(Shape)) { priority = Priority.First });
            h.Patch(AccessTools.Method(typeof(Health), nameof(Health.DropLoot)),
                prefix: new HarmonyMethod(typeof(MobVariants), nameof(VariantLoot)) { priority = Priority.First });
        }
        catch (Exception e)
        {
            log.LogWarning("Criaturas marinhas: " + e.Message);
        }
    }

    // Forca por tier do lugar: a mesma curva do Megalodon (grandes) e do Tubarao (placodermo).
    private static readonly float[] Megalodon = { 0.3571f, 0.8929f, 1.7818f, 2f, 2f };
    private static readonly float[] Shark = { 0.4064f, 0.868f, 2f, 2f, 2f };

    private static void Add(MOBTypes type, string key, string[] names, Color tint, MOBTypes lootFrom,
        float life, float damage, int xp, int minLvl, int maxLvl, float[] strength)
    {
        var stats = new JObject
        {
            ["vida"] = life, ["dano"] = damage, ["xp"] = xp,
            ["nivelMin"] = minLvl, ["nivelMax"] = maxLvl, ["distMin"] = 200f, ["distMax"] = 2000f,
            ["forcaMin"] = 0.5f, ["forcaMax"] = 2f, ["forcaPorTier"] = new JArray(strength)
        };
        var v = new Variant { Base = type, Key = key, Names = names, Tint = tint, LootFrom = lootFrom, Stats = stats };
        variants[type] = v;
        byKey[key] = v;
    }

    // Valores da variante quando o balanceamento.json nao tem a chave dela.
    public static JObject Defaults(string key) => byKey.TryGetValue(key, out var v) ? v.Stats : null;

    // Chave de balanceamento do mob (variante da Terra) ou null para o nome do objeto.
    public static string BalanceKey(MobLvl mob)
    {
        var tag = mob != null ? mob.GetComponent<EarthVariantTag>() : null;
        return tag != null ? tag.Key : null;
    }

    // ------------------------------------------------------------ nascimento

    private static void AddFauna(BiomeSpawner __instance)
    {
        try
        {
            if (__instance.fauna == null)
                return;
            AddSpec(__instance, Biome.DeepSea, MOBTypes.Tylosaurus, 0.02f);
            AddSpec(__instance, Biome.DeepSea, MOBTypes.Liopleurodon, 0.01f);
            AddSpec(__instance, Biome.DeepSea, MOBTypes.Dunkleosteus, 0.04f);
            AddSpec(__instance, Biome.MediumSea, MOBTypes.Dunkleosteus, 0.03f);
            AddSpec(__instance, Biome.IceDeepSea, MOBTypes.Liopleurodon, 0.01f);
        }
        catch (Exception e)
        {
            log.LogWarning("Criaturas marinhas (fauna): " + e.Message);
        }
    }

    private static void AddSpec(BiomeSpawner spawner, Biome biome, MOBTypes type, float probability)
    {
        int index = (int)biome;
        if (index >= spawner.fauna.Length || spawner.fauna[index] == null)
            return;
        var list = new List<BiomeSpawner.MobSpec>(spawner.fauna[index].mobs ?? new BiomeSpawner.MobSpec[0]);
        float total = 0f;
        foreach (var spec in list)
        {
            if (spec.name == type)
                return;
            total += spec.probability;
        }
        if (total + probability > 0.99f)
            return;
        list.Add(new BiomeSpawner.MobSpec { name = type, probability = probability });
        spawner.fauna[index].mobs = list.ToArray();
    }

    private static bool IsSpace(Vector3i at)
    {
        var loader = TerrainLoader.instance;
        if (loader == null || loader.world == null)
            return true;
        return loader.world.GetEnvironment(at, out _).biome.ToString().StartsWith("Space", StringComparison.Ordinal);
    }

    private static void MarkSpawn(Vector3i spawnerPos, MOBTypes mobId, ref Action<GameObject> mobFunc)
    {
        if (!variants.TryGetValue(mobId, out var v))
            return;
        try
        {
            if (IsSpace(spawnerPos))
                return;
        }
        catch (Exception)
        {
            return;
        }
        Action<GameObject> original = mobFunc;
        mobFunc = mob =>
        {
            if (mob != null && mob.GetComponent<EarthVariantTag>() == null)
                mob.AddComponent<EarthVariantTag>().Key = v.Key;
            original?.Invoke(mob);
        };
    }

    // ------------------------------------------------------------ forma

    // Antes do nivel e do balanceamento: tamanho, nome e cor (uma vez por mob).
    private static void Shape(MobLvl __instance)
    {
        try
        {
            var go = __instance.gameObject;
            if (go.GetComponent<MobShapeDone>() != null || go.CompareTag("Pet") || go.GetComponent<PetHealth>() != null)
                return;
            go.AddComponent<MobShapeDone>();
            var tag = go.GetComponent<EarthVariantTag>();
            if (tag != null && byKey.TryGetValue(tag.Key, out var v))
            {
                var health = go.GetComponent<Health>();
                if (health != null)
                {
                    if (health.NameLabel != null)
                        health.NameLabel.text = v.Names[Mathf.Clamp(ModText.Language, 0, 2)];
                    health.specialLoot = null;
                }
                Tint(go, v.Tint);
                return;
            }
            string name = go.name.Replace("(Clone)", "").Trim();
            if (!Big.Contains(name) || Mathf.Approximately(bigScale, 1f))
                return;
            go.transform.localScale *= bigScale;
            var behave = go.GetComponent<BehaviourController>();
            if (behave != null)
            {
                behave.attackRange *= bigScale;
                behave.biteAttack *= bigScale;
            }
        }
        catch (Exception e)
        {
            log.LogWarning("Criaturas marinhas (forma): " + e.Message);
        }
    }

    private static void Tint(GameObject go, Color tint)
    {
        var block = new MaterialPropertyBlock();
        foreach (var r in go.GetComponentsInChildren<Renderer>(true))
        {
            if (r == null || r is ParticleSystemRenderer || r.GetComponent<UIDrawCall>() != null)
                continue;
            var materials = r.sharedMaterials;
            for (int i = 0; i < materials.Length; i++)
            {
                var m = materials[i];
                if (m == null || !m.HasProperty("_Color"))
                    continue;
                r.GetPropertyBlock(block, i);
                block.SetColor("_Color", m.color * tint);
                r.SetPropertyBlock(block, i);
            }
        }
    }

    // ------------------------------------------------------------ loot

    // Variante da Terra: loot de um mob da Terra do mesmo porte (nada de arma do espaco).
    private static void VariantLoot(Health __instance)
    {
        var tag = __instance.GetComponent<EarthVariantTag>();
        if (tag == null || !byKey.TryGetValue(tag.Key, out var v) || tag.LootSet)
            return;
        tag.LootSet = true;
        __instance.specialLoot = null;
        var loot = LootOf(v.LootFrom);
        if (loot != null)
            __instance.loot = loot;
    }

    private static LootDrop[] LootOf(MOBTypes type)
    {
        if (lootCache.TryGetValue(type, out var cached))
            return cached;
        LootDrop[] loot = null;
        try
        {
            var manager = MasterDatabase.instance != null ? MasterDatabase.instance.mobManager : null;
            if (manager != null && (int)type < manager.mobs.Length)
            {
                var prefab = Resources.Load<GameObject>(manager.mobs[(int)type].resource + "/" + type);
                var health = prefab != null ? prefab.GetComponent<Health>() : null;
                if (health != null)
                    loot = health.loot;
            }
        }
        catch (Exception e)
        {
            log.LogWarning("Criaturas marinhas (loot): " + e.Message);
        }
        lootCache[type] = loot;
        return loot;
    }
}

internal sealed class EarthVariantTag : MonoBehaviour
{
    public string Key;
    public bool LootSet;
}

internal sealed class MobShapeDone : MonoBehaviour
{
}
