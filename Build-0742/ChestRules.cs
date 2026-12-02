using System;
using System.Collections.Generic;
using Blocksters.MathLib;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

// Baus do mundo (M6). O jogo enchia 16 espacos com 15% de chance cada, de uma tabela
// unica de 249 itens (35% lixo) e com a quantidade sorteada servindo de durabilidade.
// Aqui: tabela "baus" do balanceamento.json, 4-7 espacos, tier pelo lugar do bau,
// durabilidade cheia. So vale para bau gerado pela primeira vez (os ja abertos ficam).
internal static class ChestRules
{
    private sealed class Entry
    {
        public string Item;
        public byte Data;
        public int Min, Max, Tier;
        public float Weight;
    }

    private static readonly List<Entry>[] byTier = { new List<Entry>(), new List<Entry>(), new List<Entry>(), new List<Entry>(), new List<Entry>() };
    private static int minSlots = 4, maxSlots = 7;
    private static AccessTools.FieldRef<ChestStorage, Vector3i> positionRef;
    private static BepInEx.Logging.ManualLogSource log;

    public static void Install(BepInEx.Logging.ManualLogSource logger)
    {
        log = logger;
        JObject cfg = CombatBalance.Chests;
        if (cfg == null || !(cfg["tabela"] is JArray table))
        {
            log.LogInfo("Baus: sem tabela no balanceamento.json; baus originais.");
            return;
        }
        foreach (JToken t in table)
        {
            if (!(t is JObject o) || o["item"] == null)
                continue;
            var e = new Entry
            {
                Item = o["item"].Value<string>(),
                Data = (byte)(o["data"]?.Value<int>() ?? 0),
                Min = Math.Max(1, o["min"]?.Value<int>() ?? 1),
                Max = Math.Max(1, o["max"]?.Value<int>() ?? 1),
                Weight = Math.Max(0.01f, o["peso"]?.Value<float>() ?? 1f),
                Tier = Mathf.Clamp(o["tier"]?.Value<int>() ?? 1, 1, 5),
            };
            byTier[e.Tier - 1].Add(e);
        }
        if (cfg["espacos"] is JArray sl && sl.Count == 2)
        {
            minSlots = Mathf.Clamp(sl[0].Value<int>(), 1, 16);
            maxSlots = Mathf.Clamp(sl[1].Value<int>(), minSlots, 16);
        }
        try
        {
            positionRef = AccessTools.FieldRefAccess<ChestStorage, Vector3i>("position");
            new Harmony("blockstory.terrain.renderer.chests").Patch(AccessTools.Method(typeof(ChestStorage), "RollRandomLoot"),
                prefix: new HarmonyMethod(typeof(ChestRules), nameof(RollPrefix)));
            log.LogInfo($"Baus: tabela por tier com {table.Count} itens, {minSlots}-{maxSlots} espacos.");
        }
        catch (Exception e)
        {
            log.LogWarning("Baus: " + e.Message);
        }
    }

    // 55% o tier do lugar, 30% o de baixo, 15% os mais baixos; nunca acima.
    private static int PickTier(int here)
    {
        float r = UnityEngine.Random.value;
        int t = r < 0.55f ? here : r < 0.85f ? here - 1 : UnityEngine.Random.Range(1, Math.Max(2, here - 1));
        t = Mathf.Clamp(t, 1, here);
        while (t > 1 && byTier[t - 1].Count == 0)
            t--;
        return t;
    }

    private static Entry PickItem(int tier)
    {
        List<Entry> list = byTier[tier - 1];
        if (list.Count == 0)
            return null;
        float total = 0f;
        foreach (var e in list) total += e.Weight;
        float r = UnityEngine.Random.value * total;
        foreach (var e in list)
        {
            r -= e.Weight;
            if (r <= 0f)
                return e;
        }
        return list[list.Count - 1];
    }

    public static bool Active => positionRef != null;

    public struct Rolled
    {
        public string Item;
        public byte Data;
        public int Count, Tier;
    }

    // Sorteio de um bau do tier dado (usado pelo bau e pelo painel de debug).
    public static List<Rolled> Roll(int here, int maxSlots16 = 16)
    {
        var list = new List<Rolled>();
        int fill = Mathf.Min(maxSlots16, UnityEngine.Random.Range(minSlots, maxSlots + 1));
        var used = new HashSet<string>();
        for (int n = 0; n < fill; n++)
        {
            Entry e = null;
            for (int tries = 0; tries < 4 && (e == null || used.Contains(e.Item)); tries++)
                e = PickItem(PickTier(here));
            if (e == null)
                continue;
            used.Add(e.Item);
            InvBaseItem baseItem = InvDatabase.FindByName(e.Item);
            if (baseItem == null)
                continue;
            int count = baseItem.durability > 1
                ? baseItem.durability   // cheio
                : Mathf.Max(1, Mathf.RoundToInt(UnityEngine.Random.Range(e.Min, e.Max + 1) * (1f + 0.5f * (e.Tier - 1))));
            list.Add(new Rolled { Item = e.Item, Data = e.Data, Count = count, Tier = e.Tier });
        }
        return list;
    }

    private static bool RollPrefix(ChestStorage __instance)
    {
        try
        {
            Vector3i p = positionRef(__instance);
            int here = CombatBalance.LocationTier(new Vector3(p.X, p.Y, p.Z));
            int size = __instance.size;
            var slots = new List<int>();
            for (int i = 0; i < size; i++)
            {
                __instance[i].item = null;
                slots.Add(i);
            }
            foreach (Rolled r in Roll(here, size))
            {
                if (slots.Count == 0)
                    break;
                int k = UnityEngine.Random.Range(0, slots.Count);
                int slot = slots[k];
                slots.RemoveAt(k);
                __instance[slot].item = InvDatabase.CreateItem(r.Item, r.Data, r.Count);
            }
            return false;
        }
        catch (Exception ex)
        {
            log.LogWarning("Baus: " + ex.Message);
            return true;
        }
    }
}
