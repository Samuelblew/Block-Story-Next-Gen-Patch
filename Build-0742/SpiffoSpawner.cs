using System;
using System.Collections.Generic;
using System.Linq;
using Blocksters.MathLib;
using Blocksters.Terrain.chunk;
using HarmonyLib;
using UnityEngine;
using com.mindblocks.i18n;

// Bloco de spawn do Spiffo (o "Antique Spawner" que o cajado Soul Catcher cria): tem nome,
// funciona sempre, aparece no Criativo e mantem um Spiffo por bloco. O Spiffo do bloco nao
// conta como o que acompanha o jogador.
internal static class SpiffoSpawner
{
    private const float Near = 40f;       // um vivo mais perto que isso do bloco = nao cria outro
    private const float Lock = 10f;       // o nascimento leva ~2 s; o bloco tenta a cada 5 s

    private static readonly Dictionary<Vector3i, float> busy = new Dictionary<Vector3i, float>(new Vector3iEqualityComparer());

    public static void Install(Harmony h)
    {
        Patch(h, AccessTools.Method(typeof(MOBManagement), "Start"), null, nameof(StartPostfix));
        Patch(h, AccessTools.Method(typeof(MOBManagement), "TickSpawner"), nameof(TickPrefix), null);
        Patch(h, AccessTools.Method(typeof(MOBManagement), "SpawnSpawner"), nameof(SpawnPrefix), null);
        Patch(h, AccessTools.PropertyGetter(typeof(InvGameItem), "itemName"), null, nameof(NamePostfix));
        Patch(h, AccessTools.Method(typeof(CreativeBook), "GetExtraItems"), null, nameof(CreativePostfix));
    }

    private static void Patch(Harmony h, System.Reflection.MethodBase m, string pre, string post)
    {
        if (m == null)
            throw new MissingMethodException("SpiffoSpawner: " + (pre ?? post));
        h.Patch(m, pre == null ? null : new HarmonyMethod(typeof(SpiffoSpawner), pre),
            post == null ? null : new HarmonyMethod(typeof(SpiffoSpawner), post));
    }

    private static void StartPostfix(MOBManagement __instance)
    {
        busy.Clear();
        SpiffoContent.EnsureSpec(__instance);
    }

    private static bool TickPrefix(MOBManagement __instance, Block block, Vector3i pos)
    {
        if (block.data != SpiffoContent.NpcId)
            return true;
        if (busy.TryGetValue(pos, out float until) && Time.time < until)
            return false;
        var at = new Vector3(pos.X + 0.5f, pos.Y + 0.5f, pos.Z + 0.5f);
        foreach (var s in UnityEngine.Object.FindObjectsByType<SpiffoFromBlock>(FindObjectsInactive.Include))
        {
            var hp = s.GetComponent<Health>();
            if (hp != null && !hp.IsDead() && (s.Home.Equals(pos) || (s.transform.position - at).sqrMagnitude < 9f)
                && (s.transform.position - at).sqrMagnitude < Near * Near)
                return false;
        }
        busy[pos] = Time.time + Lock;
        SpiffoContent.EnsureSpec(__instance);
        return true;
    }

    // O Spiffo que nasce de um bloco leva a marca do bloco.
    private static void SpawnPrefix(Vector3i spawnerPos, MOBTypes mobId, Vector3i? sourceSpawnerPos, ref Action<GameObject> mobFunc)
    {
        if ((byte)mobId != SpiffoContent.NpcId)
            return;
        Action<GameObject> old = mobFunc;
        Vector3i home = sourceSpawnerPos ?? spawnerPos;
        mobFunc = mob =>
        {
            old?.Invoke(mob);
            if (mob != null)
                (mob.GetComponent<SpiffoFromBlock>() ?? mob.AddComponent<SpiffoFromBlock>()).Home = home;
        };
    }

    private static void NamePostfix(InvGameItem __instance, ref string __result)
    {
        if (__instance.baseItem == null || !__instance.baseItem.spawner || __instance.data != SpiffoContent.NpcId)
            return;
        string text = T.ItemNames(__instance.name);
        __result = string.Format(string.IsNullOrEmpty(text) ? __instance.name : text, "Spiffo");
    }

    private static void CreativePostfix(string category, ref IEnumerable<CreativeBook.CategoryItems> __result)
    {
        if (category != InvBaseItem.CreativeCategory.Animals.ToString() || __result == null)
            return;
        __result = __result.Concat(new[]
        {
            new CreativeBook.CategoryItems { name = "Antique Spawner", category = InvBaseItem.CreativeCategory.Animals, data = SpiffoContent.NpcId }
        });
    }
}

internal sealed class SpiffoFromBlock : MonoBehaviour
{
    public Vector3i Home;
}
