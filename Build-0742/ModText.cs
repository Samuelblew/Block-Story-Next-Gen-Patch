using System.Collections.Generic;
using UnityEngine;

// Textos do mod no idioma do jogo (Localization.currentLanguage, o nome do arquivo de
// idioma do jogo). Portugues, ingles e espanhol; outros idiomas usam o ingles.
internal static class ModText
{
    private static readonly Dictionary<string, string[]> Table = new Dictionary<string, string[]>
    {
        // chave                 portugues                         ingles                        espanhol
        ["header"]    = new[] { "MOD GRAFICO",                  "GRAPHICS MOD",               "MOD GRAFICO" },
        ["on"]        = new[] { "Ligado",                       "On",                         "Activado" },
        ["off"]       = new[] { "Desligado",                    "Off",                        "Desactivado" },
        ["mod"]       = new[] { "Mod grafico",                  "Graphics mod",               "Mod grafico" },
        ["rays"]      = new[] { "Ray tracing",                  "Ray tracing",                "Ray tracing" },
        ["optimized"] = new[] { "Otimizado",                    "Optimized",                  "Optimizado" },
        ["screen"]    = new[] { "Luz de tela",                  "Screen lighting",            "Luz de pantalla" },
        ["scale"]     = new[] { "Resolucao da luz",             "Lighting resolution",        "Resolucion de la luz" },
        ["full"]      = new[] { "Cheia",                        "Full",                       "Completa" },
        ["half"]      = new[] { "Metade",                       "Half",                       "Mitad" },
        ["third"]     = new[] { "Terco",                        "Third",                      "Tercio" },
        ["gloss"]     = new[] { "Reflexos brilhantes",          "Glossy reflections",         "Reflejos brillantes" },
        ["horizon"]   = new[] { "Horizonte",                    "Horizon",                    "Horizonte" },
        ["sky"]       = new[] { "Ceu do mod",                   "Mod sky",                    "Cielo del mod" },
        ["clouds"]    = new[] { "Nuvens volumetricas",          "Volumetric clouds",          "Nubes volumetricas" },
        ["cloudBase"] = new[] { "Altura das nuvens",            "Cloud height",               "Altura de las nubes" },
        ["cloudThick"]= new[] { "Espessura das nuvens",         "Cloud thickness",            "Grosor de las nubes" },
        ["grass"]     = new[] { "Grama 3D",                     "3D grass",                   "Hierba 3D" },
        ["trample"]   = new[] { "Grama dobra ao pisar",         "Grass bends when stepped",   "Hierba se dobla al pisar" },
        ["tufts"]     = new[] { "Tufos por bloco",              "Tufts per block",            "Matas por bloque" },
        ["grassH"]    = new[] { "Altura da grama",              "Grass height",               "Altura de la hierba" },
        ["grassR"]    = new[] { "Alcance da grama",             "Grass range",                "Alcance de la hierba" },
        ["dlssFix"]   = new[] { "DLSS: inverter jitter vertical", "DLSS: flip vertical jitter", "DLSS: invertir jitter vertical" },
        ["dlssFixX"]  = new[] { "DLSS: inverter jitter horizontal", "DLSS: flip horizontal jitter", "DLSS: invertir jitter horizontal" },
        ["dlssLight"] = new[] { "DLSS: modelo leve",            "DLSS: light model",          "DLSS: modelo ligero" },
        ["rain"]      = new[] { "Chuva de teste",               "Test rain",                  "Lluvia de prueba" },
        ["debug"]     = new[] { "Depuracao da luz",             "Lighting debug",             "Depuracion de la luz" },
        ["normal"]    = new[] { "Normal",                       "Normal",                     "Normal" },
        ["valid"]     = new[] { "Validade",                     "Validity",                   "Validez" },
        ["light"]     = new[] { "Luz",                          "Light",                      "Luz" },
        ["shadow"]    = new[] { "Sombra",                       "Shadow",                     "Sombra" },
        ["bench"]     = new[] { "Medir desempenho",             "Benchmark",                  "Medir rendimiento" },
        ["idle"]      = new[] { "Parado",                       "Idle",                       "Detenido" },
        ["measure"]   = new[] { "Medir agora",                  "Run now",                    "Medir ahora" },
        ["keys"]      = new[] { "Atalhos de teclado",           "Keyboard shortcuts",         "Atajos de teclado" },
        ["dx12"]      = new[] { "Ray tracing e DLSS precisam de DirectX 12: na Steam use -force-d3d12", "Ray tracing and DLSS need DirectX 12: add -force-d3d12 to the Steam launch options", "Ray tracing y DLSS necesitan DirectX 12: en Steam usa -force-d3d12" },
        ["rebind"]    = new[] { "Mudar",                        "Change",                     "Cambiar" },
        ["none"]      = new[] { "Nenhuma",                      "None",                       "Ninguna" },
        ["press"]     = new[] { "Aperte uma tecla...",          "Press a key...",             "Pulsa una tecla..." },
        ["keyMod"]    = new[] { "Tecla: mod grafico",           "Key: graphics mod",          "Tecla: mod grafico" },
        ["keyRays"]   = new[] { "Tecla: ray tracing",           "Key: ray tracing",           "Tecla: ray tracing" },
        ["keyDlss"]   = new[] { "Tecla: modo DLSS",             "Key: DLSS mode",             "Tecla: modo DLSS" },
        ["keyDebug"]  = new[] { "Tecla: depuracao da luz",      "Key: lighting debug",        "Tecla: depuracion de la luz" },
        ["keyRain"]   = new[] { "Tecla: chuva de teste",        "Key: test rain",             "Tecla: lluvia de prueba" },
        ["keyMenu"]   = new[] { "Tecla: janela do horizonte",   "Key: horizon window",        "Tecla: ventana del horizonte" },
        ["keyBench"]  = new[] { "Tecla: medir desempenho",      "Key: benchmark",             "Tecla: medir rendimiento" },
    };

    // 0 portugues, 1 ingles, 2 espanhol.
    public static int Language
    {
        get
        {
            string name = CurrentName();
            if (name.IndexOf("portug", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("brasil", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("brazil", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return 0;
            if (name.IndexOf("span", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("espa", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return 2;
            return 1;
        }
    }

    public static string CurrentName()
    {
        try
        {
            if (Localization.isActive && Localization.instance != null && !string.IsNullOrEmpty(Localization.instance.currentLanguage))
                return Localization.instance.currentLanguage;
        }
        catch (System.Exception)
        {
        }
        return PlayerPrefs.GetString("Language", "English");
    }

    public static string T(string key)
    {
        if (!Table.TryGetValue(key, out var row))
            return key;
        int i = Language;
        return row[Mathf.Clamp(i, 0, row.Length - 1)];
    }
}
