using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Xml.Serialization;
using Blocksters.MathLib;
using HarmonyLib;
using UnityEngine;

// O Spiffo no mundo: um so, sempre perto do jogador (como o feiticeiro), com falas
// aleatorias e a missao das 150 carnes que da o "Spiffo Soul".
internal static class SpiffoStory
{
    public const string Title = "Spiffo";

    // Textos em ingles; PT tem a versao em portugues (a lingua escolhida no jogo decide).
    private const string QuestText = @"<quest npc=""Spiffo"" title=""Spiffo"">
	<step id=""#start"">
		<desc>I came from a world full of ""zomboids"" and ended up here, could you help me? I'm hungry.</desc>
		<option text=""Yes"" to=""carne"">
			<journal/>
		</option>
		<option text=""No"" to=""recusa""/>
	</step>
	<step id=""recusa"">
		<desc>That's okay... If you change your mind, I'll be around. Hungry.</desc>
		<option text=""Ok"" to=""#start"">
			<close/>
		</option>
	</step>
	<removestep id=""carne"">
		<intro>Thank you, if you feed me, I will fight by your side. I need 150 pieces of raw meat.</intro>
		<desc>My belly is growling... Did you get the 150 pieces of meat yet?</desc>
		<finish>Delicious! A promise is a promise: from now on, I fight by your side.<append>
				<info>
					<label>Bring the meat to Spiffo.</label>
				</info>
			</append>
		</finish>
		<remove item=""Meat"" count=""150""/>
		<rewards>
			<reward item=""Spiffo Soul""/>
		</rewards>
		<option text=""Ok"" to=""#end""/>
	</removestep>
</quest>";

    public static readonly string[] Falas =
    {
        "Damn zomboids...",
        "Have you ever smelled a zombie?",
        "Got any food? Any food at all?",
        "At least nobody moans all night around here.",
        "I haven't slept well since the end of the world began.",
        "Never open a door without listening first.",
        "Always have two ways out. Always.",
        "If you hear a helicopter, hide.",
        "Everything here is square... or is it just me?",
        "A good axe is worth more than a bad friend.",
        "This place is weird, but I like it.",
        "You look like someone who hasn't been bitten. Great.",
        "I miss a good can of beans."
    };

    public static readonly string[] FalasDeLuta =
    {
        "I've fought worse zomboids than you!",
        "You messed with the wrong survivor!",
        "I survived the end of the world!"
    };

    private static readonly Dictionary<string, string> PT = new Dictionary<string, string>
    {
        ["Damn zomboids..."] = "Malditos zomboids...",
        ["Have you ever smelled a zombie?"] = "Você já sentiu o cheiro de um zumbi?",
        ["Got any food? Any food at all?"] = "Aqui tem comida? Qualquer comida?",
        ["At least nobody moans all night around here."] = "Pelo menos aqui ninguém geme a noite inteira.",
        ["I haven't slept well since the end of the world began."] = "Eu não durmo direito desde o começo do fim do mundo.",
        ["Never open a door without listening first."] = "Nunca abra uma porta sem escutar antes.",
        ["Always have two ways out. Always."] = "Sempre tenha duas saídas. Sempre.",
        ["If you hear a helicopter, hide."] = "Se ouvir um helicóptero, se esconda.",
        ["Everything here is square... or is it just me?"] = "Aqui tudo é quadrado... ou sou só eu?",
        ["A good axe is worth more than a bad friend."] = "Um machado bom vale mais que um amigo ruim.",
        ["This place is weird, but I like it."] = "Esse lugar é estranho, mas eu gostei.",
        ["You look like someone who hasn't been bitten. Great."] = "Você tem cara de quem não foi mordido. Ótimo.",
        ["I miss a good can of beans."] = "Saudades de uma boa lata de feijão.",
        ["I've fought worse zomboids than you!"] = "Já enfrentei zomboids piores que você!",
        ["You messed with the wrong survivor!"] = "Você mexeu com o sobrevivente errado!",
        ["I survived the end of the world!"] = "Eu sobrevivi ao fim do mundo!",
        ["I came from a world full of \"zomboids\" and ended up here, could you help me? I'm hungry."] = "Eu saí de um mundo cheio de \"zomboids\" e apareci aqui, poderia me ajudar? Estou com fome.",
        ["That's okay... If you change your mind, I'll be around. Hungry."] = "Tudo bem... Se mudar de ideia, eu vou estar por perto. Com fome.",
        ["Thank you, if you feed me, I will fight by your side. I need 150 pieces of raw meat."] = "Obrigado, se você me alimentar, lutarei ao seu lado. Preciso de 150 carnes comuns.",
        ["My belly is growling... Did you get the 150 pieces of meat yet?"] = "Minha barriga está roncando... Já conseguiu as 150 carnes?",
        ["Delicious! A promise is a promise: from now on, I fight by your side."] = "Que delícia! Promessa é promessa: a partir de agora, eu luto ao seu lado.",
        ["Bring the meat to Spiffo."] = "Leve as carnes para o Spiffo."
    };

    // Toda fala/texto do jogo passa pela traducao; as do Spiffo so existem aqui.
    private static void TranslatePostfix(string str, ref string __result)
    {
        if (str != null && PT.TryGetValue(str, out string pt)
            && com.mindblocks.i18n.BaseTranslation.currentLanguage.ToString().StartsWith("PT"))
            __result = pt;
    }

    private static BepInEx.Logging.ManualLogSource log;

    public static void Install(BepInEx.Logging.ManualLogSource logger, Harmony h)
    {
        log = logger;
        // A pagina de traducao da missao e escolhida pelo nome do NPC; o Spiffo nao tem uma.
        h.Patch(AccessTools.Method(typeof(Helper), "ParseEnum").MakeGenericMethod(typeof(com.mindblocks.i18n.SheetTitle)),
            prefix: new HarmonyMethod(typeof(SpiffoStory), nameof(SheetPrefix)));
        h.Patch(AccessTools.Method(typeof(QuestManager), "AddBuiltinQuests"), postfix: new HarmonyMethod(typeof(SpiffoStory), nameof(AddQuest)));
        h.Patch(AccessTools.Method(typeof(QuestManager), "AddOldQuests"), postfix: new HarmonyMethod(typeof(SpiffoStory), nameof(AddQuest)));
        h.Patch(AccessTools.PropertySetter(typeof(UISprite), "spriteName"), prefix: new HarmonyMethod(typeof(SpiffoStory), nameof(SpritePrefix)));
        h.Patch(AccessTools.Method(typeof(com.mindblocks.i18n.BaseTranslation), "translate"), postfix: new HarmonyMethod(typeof(SpiffoStory), nameof(TranslatePostfix)));
        var go = new GameObject("Spiffo no mundo");
        UnityEngine.Object.DontDestroyOnLoad(go);
        go.hideFlags = HideFlags.HideAndDontSave;
        go.AddComponent<SpiffoKeeper>();
    }

    private static bool SheetPrefix(string value, ref com.mindblocks.i18n.SheetTitle __result)
    {
        if (value != SpiffoContent.Art)
            return true;
        __result = com.mindblocks.i18n.SheetTitle.UI;
        return false;
    }

    private static void AddQuest(QuestManager __instance, XmlSerializer serial)
    {
        try
        {
            __instance.AddQuest((QuestXml)serial.Deserialize(new StringReader(QuestText)));
            log.LogInfo("Spiffo: missao registrada (passo " + __instance.questsTitle[Title].StepID + ").");
        }
        catch (Exception e)
        {
            log.LogWarning("Spiffo: missao: " + e);
        }
    }

    // O retrato da conversa usa o atlas do jogo, que nao tem o Spiffo: troca e depois devolve.
    private static readonly ConditionalWeakTable<UISprite, UIAtlas> originals = new ConditionalWeakTable<UISprite, UIAtlas>();

    private static void SpritePrefix(UISprite __instance, string value)
    {
        UIAtlas mine = SpiffoContent.IconAtlas;
        if (mine == null)
            return;
        if (value == SpiffoContent.Art)
        {
            UIAtlas now = __instance.atlas;
            if (now == mine)
                return;
            originals.Remove(__instance);
            if (now != null)
                originals.Add(__instance, now);
            __instance.atlas = mine;
        }
        else if (!string.IsNullOrEmpty(value) && __instance.atlas == mine && originals.TryGetValue(__instance, out UIAtlas old) && old != null)
            __instance.atlas = old;
    }

    // Ele aparece enquanto a missao nao acaba; em Criativo e Sandbox (sem missoes), sempre.
    public static bool ShouldAppear()
    {
        QuestManager q = QuestManager.instance;
        if (q == null || !q.AreQuestsLoaded)
            return false;
        if (!QuestModeSupport.QuestsEnabled)
            return true;
        return q.questsTitle.TryGetValue(Title, out Quest quest) && !quest.IsComplete();
    }

    // O Spiffo que acompanha o jogador, se houver (os dos blocos nao contam).
    public static GameObject Find(MOBManagement mm)
    {
        for (int i = 0; i < mm.transform.childCount; i++)
        {
            Transform t = mm.transform.GetChild(i);
            var h = t.GetComponent<Health>();
            if (h != null && h.mobID == SpiffoContent.NpcId && !h.IsDead() && t.GetComponent<SpiffoFromBlock>() == null)
                return t.gameObject;
        }
        return null;
    }
}

// Encontros calmos: nunca se teleporta. Fica onde esta; quando o jogador vai embora e nao o
// ve mais, some sem efeito. Minutos depois outro chega, longe e fora da vista.
internal sealed class SpiffoKeeper : MonoBehaviour
{
    private const float Far = 64f;         // longe e fora da vista: vai embora
    private const float TooFar = 128f;     // longe demais: vai embora de qualquer jeito
    private const float SpawnMin = 26f, SpawnMax = 38f;

    private float next, arrival;
    private bool active, present;
    private QuestManager world;

    private void Update()
    {
        if (Time.time < next)
            return;
        next = Time.time + 3f;
        try
        {
            Tick();
        }
        catch (Exception e)
        {
            next = Time.time + 60f;
            Debug.LogWarning("Spiffo: " + e);
        }
    }

    private void Wait(float min, float max) => arrival = Time.time + UnityEngine.Random.Range(min, max);

    private void Tick()
    {
        QuestManager q = QuestManager.instance;
        if (!SpiffoStory.ShouldAppear() || MultiplayerSessionSettings.IsMultiplayer || q.player == null || q.mobManager == null || q.motor == null || q.motor.InSpace())
        {
            active = false;
            return;
        }
        if (!active || world != q)
        {
            // Entrou no mundo ou voltou do espaco.
            active = true;
            world = q;
            present = false;
            Wait(60f, 120f);
        }
        GameObject npc = SpiffoStory.Find(q.mobManager);
        if (npc != null)
        {
            present = true;
            if (!npc.activeInHierarchy)
                return;
            float d = (q.player.position - npc.transform.position).magnitude;
            if (d > TooFar || (d > Far && !InView(npc.transform.position)))
            {
                Destroy(npc);
                present = false;
                Wait(180f, 300f);
            }
            return;
        }
        if (present)
        {
            // Morreu, foi capturado ou o jogo o limpou.
            present = false;
            Wait(180f, 300f);
            return;
        }
        if (Time.time < arrival)
            return;
        for (int i = 0; i < 8; i++)
        {
            Vector2 dir = UnityEngine.Random.insideUnitCircle.normalized * UnityEngine.Random.Range(SpawnMin, SpawnMax);
            Vector3 at = q.player.position + new Vector3(dir.x, 1f, dir.y);
            if (InView(at) || !SpiffoContent.Spot(q.mobManager, at, out Vector3i spot)
                || InView(new Vector3(spot.X, spot.Y + 1f, spot.Z)))
                continue;
            SpiffoContent.SpawnQuiet(q.mobManager, spot);
            arrival = Time.time + 15f;         // da tempo de nascer; se falhar, tenta de novo
            return;
        }
    }

    private static bool InView(Vector3 p)
    {
        Camera c = Camera.main;
        if (c == null)
            return false;
        Vector3 v = c.WorldToViewportPoint(p);
        return v.z > 0f && v.x > -0.15f && v.x < 1.15f && v.y > -0.25f && v.y < 1.25f;
    }
}
