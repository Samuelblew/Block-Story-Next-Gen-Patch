using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using HarmonyLib;

// Receitas que ja nascem liberadas: o bloco <locked> (conquista ou quest) e tirado quando
// o jogo le a receita.
//  - Spawners de mob (resultado "Antique Spawner": Aragog, T-Rex, Dark Boss, Hydra...).
//  - Armaduras do jogador (capacete, peitoral, calca, bota) e espadas.
internal static class SpawnerRecipes
{
    private static readonly Regex Result = new Regex(@"<result\s+name=""([^""]+)""", RegexOptions.IgnoreCase);
    private static readonly Regex Locked = new Regex(@"<locked\b.*?</locked>", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    // Receitas travadas do jogo (dados/receitas_travadas.json): vestivel com status de
    // armadura nos slots de capacete/peitoral/calca/bota, e as espadas.
    private static readonly string[] Armor =
    {
        "Amber Armor", "Amber Boots", "Amber Helmet", "Amber Pants",
        "Cosmic Armor", "Cosmic Boots", "Cosmic Helmet", "Cosmic Pants",
        "Dragon Armor", "Dragon Boots", "Dragon Helmet", "Dragon Pants",
        "Goblin Armor", "Goblin Helmet", "Goblin Pants",
        "Miner Helmet", "Skeletone Helmet",
        "Warrior Armor", "Warrior Boots", "Warrior Pants"
    };
    private static readonly string[] Swords =
    {
        "Epic Sword", "Great Sword", "Crystal Sword", "Angelic Swords", "Phoenix Swords",
        "Ember Sword", "Gale Sword", "Sunshard", "World Breaker"
    };

    private static readonly HashSet<string> unlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static bool installed;

    public static void Install(BepInEx.Logging.ManualLogSource log, bool spawners, bool gear)
    {
        if (spawners)
            unlocked.Add("Antique Spawner");
        if (gear)
        {
            unlocked.UnionWith(Armor);
            unlocked.UnionWith(Swords);
        }
        if (unlocked.Count == 0 || installed)
            return;
        installed = true;
        try
        {
            new Harmony("blockstory.terrain.renderer.spawnerrecipes").Patch(
                AccessTools.Method(typeof(RecipeManager), "parse", new[] { typeof(System.IO.TextReader) }),
                prefix: new HarmonyMethod(typeof(SpawnerRecipes), nameof(ParsePrefix)) { priority = Priority.Low });
        }
        catch (Exception e)
        {
            log.LogWarning("Receitas liberadas: " + e.Message);
        }
    }

    private static void ParsePrefix(ref System.IO.TextReader text)
    {
        if (text == null)
            return;
        string xml = text.ReadToEnd();
        Match m = Result.Match(xml);
        if (m.Success && unlocked.Contains(m.Groups[1].Value.Trim()))
            xml = Locked.Replace(xml, "");
        text = new System.IO.StringReader(xml);
    }
}
