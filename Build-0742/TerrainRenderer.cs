using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

[BepInPlugin("blockstory.terrain.renderer", "Block Story Terrain Renderer", "0.7.78")]
public sealed class TerrainRenderer : BaseUnityPlugin
{
    private readonly Dictionary<Material, Shader> originals = new Dictionary<Material, Shader>();
    private readonly Dictionary<Renderer, (ShadowCastingMode Casting, bool Receiving)> originalRenderers =
        new Dictionary<Renderer, (ShadowCastingMode, bool)>();
    private readonly List<Renderer> expiredRenderers = new List<Renderer>();
    private Light worldKeyLight;
    private bool moonActive;
    private Light heldSun;
    private int heldSunMask;
    private bool sunMasked;
    private static readonly int SkyLight = Shader.PropertyToID("_BSSkyLight");
    private Light previousSceneSun;
    private LightShadows previousKeyShadows;
    private int previousKeyResolution;
    private int previousCascadeCount;
    private Vector3 previousCascadeSplit;
    private ShadowProjection previousShadowProjection;
    private ShadowResolution previousShadowResolution;
    private ConfigEntry<float> sunShadowDistance;
    private ConfigEntry<int> sunMapResolution;
    private static readonly int SunShadowRange = Shader.PropertyToID("_BSSunShadowRange");
    private LightRenderMode previousKeyMode;
    private string status;
    private float statusUntil;
    private AssetBundle bundle;
    private Shader replacement;
    private Shader horizonShader;
    private Shader leaves;
    private Shader grass;
    private Shader glass;
    private Shader bloomShader;
    private Shader water;
    private Shader litModel;
    private Shader litModelTransparent;
    private readonly WaterView waterView = new WaterView();
    private TerrainBloom bloom;
    private PathTrace pathTrace;
    private readonly MeshAccel meshAccel = new MeshAccel();
    private ComputeShader pathShader;
    private ComputeShader screenShader;
    private ComputeShader traceShader;
    private ScreenLighting screenLight;
    private ConfigEntry<bool> screenLightOn;
    private ConfigEntry<bool> farRaysOn;
    private ConfigEntry<bool> glossOn;
    private int screenDebug;
    private ConfigEntry<bool> pathTraceOn;
    private ConfigEntry<string> dlssMode;
    private readonly DlssUpscaler dlss = new DlssUpscaler();
    private readonly HorizonLod horizon = new HorizonLod();
    private ConfigEntry<float> horizonDistance;
    private Shader motionVectors;
    private ConfigEntry<float> indirectStrength;
    private readonly WorldBounce worldBounce = new WorldBounce();
    private Material bounceTerrain;
    private readonly WorldEmitters worldEmitters = new WorldEmitters();
    private readonly CarriedLighting carriedLighting = new CarriedLighting();
    private const float TorchRadius = 12f;
    private static readonly int TorchPosition = Shader.PropertyToID("_BSTestTorch");
    private static readonly int ExtraDirect = Shader.PropertyToID("_BSExtraDirect");
    private readonly Vector4[] directLights = new Vector4[2];
    private Light torch;
    private BaseUnityPlugin previousLightingPlugin;
    private bool enabledRenderer;
    private float nextScan;
    private int previousPixelLights;
    private float previousShadowDistance;
    private ShadowQuality previousShadows;

    private void Awake()
    {
        // Replicador de blocos: remove a lista de blocos que nao podem ser copiados
        // fora do Criativo (minerios, spawners, cristais, maquinas...).
        try { Blocksters.Terrain.chunk.BlockTypes.NonCreativeReplicationBlacklist.Clear(); }
        catch (System.Exception e) { Logger.LogWarning("Replicador: " + e.Message); }
        FastTimers.Install(Logger);
        if (Config.Bind("Liquidos", "Agua e lava finitas", true,
            "Agua/lava/pantano com volume: escorrem, nivelam e nao se multiplicam. Desligado: logica original do jogo.").Value)
            FiniteLiquids.Install(Logger);
        if (Config.Bind("Mobs", "Ativo", true, "Ajustes de comportamento dos mobs (estilo Minecraft). Desligado: tudo original.").Value)
            MobTweaks.Install(Logger,
                Config.Bind("Mobs", "Simular fora da tela", true,
                    "Mobs perto do jogador (48 blocos) continuam se mexendo mesmo fora da tela (o jogo os congelava, ate no ar).").Value,
                Config.Bind("Mobs", "Cerebro (Hz)", 10, "Quantas vezes por segundo a IA decide (jogo: 2).").Value,
                Config.Bind("Mobs", "Giro (graus/s)", 540f, "Velocidade de giro dos mobs no chao. 0 = original (curvas largas).").Value,
                Config.Bind("Mobs", "Passeio estilo Minecraft", true,
                    "Ficam parados olhando em volta/para o jogador e andam curtas distancias (jogo: andam 10-30 s sem parar).").Value,
                Config.Bind("Mobs", "Knockback por tempo", true, "Empurrao igual em qualquer FPS (o jogo aplicava por frame).").Value,
                Config.Bind("Mobs", "Distancia minima do spawn", 24f,
                    "Spawn natural nao acontece mais perto que isso do jogador nem dentro de blocos. 0 = original.").Value);
        CombatBalance.WeaponScale = Mathf.Clamp(Config.Bind("Combate", "Dano das armas", 1.5f,
            "Multiplica o dano de todas as armas (espadas, machados, magias, arcos, flechas, armas de fogo). 1 = valores do balanceamento.").Value, 0.1f, 10f);
        if (Config.Bind("Combate", "Ativo", true,
                "Rebalanceamento (fundacao): armadura percentual e valores de BepInEx/config/BlockStory/balanceamento.json.").Value)
            CombatBalance.Install(Logger,
                Config.Bind("Combate", "Armadura percentual", true,
                    "Dano x 100/(100+armadura) em todo dano de combate (o jogo subtraia a armadura so no dano Normal, com minimo de 5).").Value,
                Config.Bind("Combate", "Escala da armadura", 1f,
                    "Multiplica a armadura na formula percentual (1 = valor do item).").Value);
        if (Config.Bind("Baus", "Tabela por tier", true,
                "Baus novos do mundo sorteiam da tabela baus do balanceamento.json pelo tier do lugar, sem lixo e com durabilidade cheia. Desligado: original.").Value)
            ChestRules.Install(Logger);
        if (Config.Bind("Receitas", "Liberar receitas de quest diaria", true,
                "Receitas que so saiam de quest diaria liberam ao concluir o pre-requisito dela (lista receitas no balanceamento.json).").Value)
            RecipeUnlocks.Install(Logger, CombatBalance.Recipes);
        if (Config.Bind("Receitas", "Receitas trocadas", true,
                "Receitas reescritas pelo mod (secao receitasNovas do balanceamento.json), ex.: Heavy Metal Swords com materiais do espaco.").Value)
            RecipeOverrides.Install(Logger, CombatBalance.NewRecipes);
        SpawnerRecipes.Install(Logger,
            Config.Bind("Receitas", "Spawners de mob liberados", true,
                "Receitas que fazem spawner de boss/monstro (Antique Spawner) ficam liberadas desde o inicio, sem conquista. Desligado: original.").Value,
            Config.Bind("Receitas", "Armaduras e espadas liberadas", true,
                "Receitas de armadura (capacete, peitoral, calca, bota) e de espadas ficam liberadas desde o inicio, sem conquista nem quest. Desligado: original.").Value);
        if (Config.Bind("Pets", "Rebalancear pets", true,
                "Vida/dano dos pets pela curva do balanceamento.json (secao pets) e armadura de pet percentual. Desligado: original.").Value)
            PetRules.Install(Logger, CombatBalance.Pets, Config.Bind("Pets", "Armadura percentual", true,
                "Armadura do pet reduz dano x 100/(100+armadura) em todo dano de combate (o jogo subtraia so no dano Normal).").Value);
        if (Config.Bind("Diarias", "Sem presente diario de login", true,
                "O presente diario de login nao aparece (as receitas das conquistas de presente liberam pela progressao).").Value)
            NoDailies.Install(Logger);
        if (Config.Bind("Quests", "Retrabalhar quests diarias", true,
                "Quests diarias repetem por dia do jogo (nao do calendario) e dao o melhor mais cedo (secao quests do balanceamento.json).").Value)
            QuestRework.Install(Logger, CombatBalance.Quests, Config.Bind("Quests", "Minutos de jogo para repetir", 12f,
                "Tempo de jogo ate uma quest repetivel voltar (12 = um dia do jogo).").Value);
        CustomMobs.Install(Path.GetDirectoryName(Info.Location), Logger);
        SpiffoContent.Install(Logger);
        BlobShadows.Install(Logger);
        CloudBlocks.Install(Logger);
        if (Config.Bind("Mobs", "Drop sem o jogador", true,
                "Mob que morre sem o jogador solta os itens dele, sem XP nem conquista. Desligado: original.").Value)
            NaturalDrops.Install(Logger);
        if (Config.Bind("Mobs", "Criaturas marinhas grandes", true,
                "Tentaclon, Megalodon e os pre-historicos do espaco maiores; equivalentes deles nos oceanos da Terra. Desligado: original.").Value)
            MobVariants.Install(Logger,
                Config.Bind("Mobs", "Escala das criaturas grandes", 2f, "Tamanho do Tentaclon, Megalodon, Tylosaurus, Liopleurodon e Dunkleosteus (1 = original).").Value,
                Config.Bind("Mobs", "Pre-historicos nos oceanos da Terra", true,
                    "Mossassauro, Pliossauro e Placodermo nos mares fundos e medios da Terra (forca e loot do nivel da Terra).").Value);
        if (Config.Bind("Interface", "Nomes so de perto", true,
                "Nome e vida em cima de mobs e NPCs so aparecem ao mirar o mob de perto ou logo depois de ele levar dano. Desligado: original.").Value)
            NamePlates.Install(Logger,
                Config.Bind("Interface", "Distancia dos nomes", 12f, "Ate quantos blocos o nome aparece ao mirar o mob.").Value,
                Config.Bind("Interface", "Segundos apos dano", 4f, "Quanto tempo o nome e a vida ficam visiveis depois de o mob levar dano (0 = nunca).").Value);
        if (Config.Bind("Mobs", "Drop especial pelo balanceamento", true,
                "Boss sempre solta o drop especial; mob comum nunca pede nivel acima do proprio maximo. Desligado: original.").Value)
            SpecialLoot.Install(Logger);
        if (Config.Bind("Debug", "Painel de balanceamento", true,
                "Painel temporario de teste: jogador, mobs perto e pets com os numeros aplicados.").Value)
            DebugPanel.Install(Config.Bind("Debug", "Tecla do painel de testes", "Insert",
                "Nome da tecla (Input System). F9 e do DynamicLighting.").Value, Logger);
        if (Config.Bind("Progressao", "Dano so da arma", true,
                "Pontos de nivel nao somam dano de espada/magia/arco/arma; os ja gastos voltam como pontos livres. Desligado: original.").Value)
            ProgressionRules.Install(Logger,
                Config.Bind("Progressao", "Teto de pontos em vida", 40,
                    "Cada ponto da +10 de vida (base 100). 40 pontos = 500 de vida pelos niveis; o resto vem do conjunto de armadura do tier.").Value,
                Config.Bind("Progressao", "Teto de pontos em mana", 60,
                    "Cada ponto da +10 de mana (base 100). 60 pontos = 700 de mana.").Value,
                Config.Bind("Progressao", "Teto de pontos em folego", 20,
                    "Cada ponto da +5 s de folego (base 30). 20 pontos = 130 s.").Value);
        if (Config.Bind("Bosses", "Diretor de boss", true,
                "Pet caido em vez de morto para boss (e o alcance simetrico, se ligado abaixo). Desligado: original.").Value)
        {
            BossRules.SymmetricReach = Config.Bind("Bosses", "Alcance simetrico", false,
                "Anti-abuso: boss que nao te alcanca (pilar, dentro de bloco, terreno entre) nao leva dano seu. Desligado: pode lutar de onde quiser.").Value;
            BossRules.Install(Logger,
                Config.Bind("Pets", "Segundos de pet abatido", 30f,
                    "Em vez de morrer, o pet fica abatido (invulneravel, deitado, nenhum inimigo o mira) e levanta depois desse tempo com 35% da vida.").Value,
                Config.Bind("Pets", "Pet cai em vez de morrer (qualquer dano)", true,
                    "Qualquer golpe fatal deixa o pet caido. Desligado: so contra boss.").Value,
                Config.Bind("Pets", "Minutos para reviver pet morto", 2f,
                    "Se o pet morrer por algum caminho especial: espera de relogio (o jogo usava 1 h ou diamante).").Value);
        }
        if (Config.Bind("Itens", "Ativo", true, "Ajustes de seguranca dos itens (estilo Minecraft). Desligado: tudo original.").Value)
            ItemTweaks.Install(Logger,
                Config.Bind("Itens", "Devolver item do cursor", true,
                    "Fechar o inventario com item na mao devolve o item (o jogo o jogava no chao).").Value,
                Config.Bind("Itens", "Tempo no chao (s)", 300f,
                    "Quanto um item dura no chao (jogo: 60 s; itens da morte 3x). 0 = original.").Value,
                Config.Bind("Itens", "Fisica fora da tela", true,
                    "Itens continuam caindo/parando fora da tela (o jogo os congelava no ar).").Value,
                Config.Bind("Itens", "Juntar itens iguais", true, "Itens iguais proximos no chao viram um monte so.").Value,
                Config.Bind("Itens", "Comer ao pegar", false,
                    "Comida encostada e comida na hora quando ha fome/ferimento (jogo). Desligado: vai para o inventario.").Value,
                Config.Bind("Itens", "Salvar itens do chao", true,
                    "Itens no chao sao salvos com o inventario e voltam ao entrar no mundo.").Value,
                Config.Bind("Itens", "Inventario sincronizado com o mundo", true,
                    "Grava o inventario logo depois que o mundo grava chunks (o jogo: so no autosave de 5 min).").Value,
                Config.Bind("Itens", "Itens 3D girando", true,
                    "Itens no chao em 3D (icone extrudado), girando e flutuando, com copias para montes (como no Minecraft).").Value,
                Config.Bind("Itens", "Empurrar para fora de blocos", true,
                    "Item dentro de um bloco sai pelo lado livre mais proximo (como no Minecraft).").Value);
        LevelTweaks.Install(Logger, Config.Bind("Nivel", "XP maximo por nivel", 169,
            "Teto de XP para subir um nivel (a curva do jogo segue ate esse valor).").Value);

        // Instalacao nova: ainda nao existe .cfg. So entao o perfil por hardware vale
        // (quem ja tem o mod configurado nao perde os ajustes).
        bool freshInstall = !System.IO.File.Exists(Config.ConfigFilePath);
        indirectStrength = Config.Bind("Luz indireta", "Intensidade", 1f,
            new ConfigDescription("Intensidade da luz difusa rebatida pelos blocos. Zero desliga o efeito.",
                new AcceptableValueRange<float>(0f, 2f)));
        sunShadowDistance = Config.Bind("Sombras solares", "Alcance", 176f,
            new ConfigDescription("Distancia das sombras solares, em blocos. O mapa de sombra vai no maximo a 64 (alem disso a sombra vem dos raios e da luz de tela).",
                new AcceptableValueRange<float>(48f, 224f)));
        if (sunShadowDistance.Value == 112f)
            sunShadowDistance.Value = 176f;
        sunMapResolution = Config.Bind("Sombras solares", "Resolucao", 2048,
            new ConfigDescription("Resolucao maxima do mapa de sombras do sol. Hoje o mod usa no maximo 2048 (4096 nao muda nada).",
                new AcceptableValueList<int>(2048, 4096)));
        pathTraceOn = Config.Bind("Ray tracing", "Ativo", false,
            "Path tracing do terreno: sombra, luz rebatida e reflexo no volume de blocos. F8 alterna.");
        grassBladesOn = Config.Bind("Grama", "Grama 3D", true,
            "Fios de grama 3D sobre os blocos de grama perto do jogador (menu F11).");
        grassTrampleOn = Config.Bind("Grama", "Pisar na grama", true,
            "Grama e plantas dobram quando o jogador ou mobs passam e voltam devagar.");
        grassStrength = Config.Bind("Grama", "Forca da pisada", 1f, "0 a 1.");
        grassDensity = Config.Bind("Grama", "Tufos por bloco", 6, "Tufos de grama por bloco perto do jogador (1 a 16); longe menos tufos e maiores.");
        grassHeight = Config.Bind("Grama", "Altura da grama", 0.8f, "Altura dos fios, em blocos (0.1 a 1.5).");
        grassRadius = Config.Bind("Grama", "Alcance da grama", 96, "Raio em blocos em volta do jogador (16 a 128), com detalhe caindo com a distancia.");
        screenLightScale = Config.Bind("Desempenho", "Divisor da luz de tela", 2,
            "1 = resolucao cheia (pesado em 4K), 2 = metade (padrao), 3 = um terco.");
        optimizedOn = Config.Bind("Desempenho", "Otimizado", false,
            "Modo otimizado (menu de graficos do jogo, abaixo do DLSS): mesmo visual com menos custo. "
            + "No maximo 4 luzes por pixel, grama ate 64 blocos e 8 tufos. Nao muda as outras opcoes; desligado volta tudo como esta.");
        // Chave nova: a antiga ficou gravada como true, o sinal errado (imagem tremendo).
        dlssFlipY = Config.Bind("DLSS", "Jitter vertical invertido", true,
            "Sinal do jitter informado ao DLSS. Testado: X e Y invertidos (true/true) deixam a imagem parada; Shift+F5 troca no jogo.");
        dlssFlipX = Config.Bind("DLSS", "Jitter horizontal invertido", true,
            "Junto com o vertical: Shift+F5 testa as 4 combinacoes no jogo. A certa deixa a imagem parada.");
        dlssLight = Config.Bind("DLSS", "Modelo leve", false,
            "false = modelo transformer (K, melhor imagem). true = modelo CNN (E), bem mais leve na GPU, imagem um pouco mais mole.");
        keyMod = Config.Bind("Teclas", "Mod grafico", "F10", "Nome da tecla (Input System) ou None.");
        keyRays = Config.Bind("Teclas", "Ray tracing", "F8", "Nome da tecla ou None.");
        keyDlss = Config.Bind("Teclas", "Modo DLSS", "F5", "Nome da tecla ou None.");
        keyDebug = Config.Bind("Teclas", "Depuracao da luz", "F6", "Nome da tecla ou None.");
        keyRain = Config.Bind("Teclas", "Chuva de teste", "F7", "Nome da tecla ou None.");
        keyMenu = Config.Bind("Teclas", "Janela do horizonte", "F11", "Nome da tecla ou None.");
        keyBench = Config.Bind("Teclas", "Medir desempenho", "F12", "Nome da tecla ou None.");
        keysOn = Config.Bind("Geral", "Atalhos de teclado", true,
            "F5-F12 como atalhos. Tudo tambem esta no menu ESC > Graficos.");
        skyOn = Config.Bind("Ceu", "Ceu do mod", true,
            "Ceu atmosferico, sol, lua com fases e estrelas no lugar da textura do jogo.");
        spaceSunElevation = Config.Bind("Ceu", "Altura do sol no espaco", 50f,
            "Elevacao (graus) do sol do espaco. O jogo o deixa a pino (90): sem luz nas paredes e sombras retas. 90 = como o jogo.");
        cloudsOn = Config.Bind("Ceu", "Nuvens volumetricas", true,
            "Nuvens em volume guiadas pelo clima do jogo, com sombra no chao.");
        cloudThickness = Config.Bind("Ceu", "Espessura das nuvens", 100f,
            "Altura das nuvens da base ao topo (blocos). Na tempestade crescem ate 70% mais.");
        cloudBase = Config.Bind("Ceu", "Altura das nuvens (base)", 130f,
            "Base da camada de nuvens (y). O topo fica 60 blocos acima. As ilhas do ceu comecam em ~192.");
        farRaysOn = Config.Bind("Ray tracing", "Horizonte nos raios", true,
            "Montanhas do horizonte fazem sombra e aparecem nos reflexos (F8).");
        glossOn = Config.Bind("Ray tracing", "Reflexos brilhantes", true,
            "Blocos polidos e metais refletem a cena por raios (F8).");
        screenLightOn = Config.Bind("Luz de tela", "Ativa", true,
            "Passe de luz depois da profundidade. Com F8: sombra suave e luz indireta por raios, com acumulo e filtro. Sem F8: oclusao de ambiente e sombra de contato.");
        dlssMode = Config.Bind("DLSS", "Modo", "Desligado",
            new ConfigDescription("Super Resolution da NVIDIA. O mundo renderiza menor e o DLSS reconstrói a imagem cheia.",
                new AcceptableValueList<string>("Desligado", "Desempenho", "Equilibrado", "Qualidade",
                    "Ultra desempenho", "Ultra qualidade", "DLAA")));
        dlss.Bind(dlssMode, Path.GetDirectoryName(Info.Location), message => Logger.LogInfo(message));
        dlss.BindOptimized(optimizedOn, SetOptimized);
        horizonDistance = Config.Bind("Horizonte", "Distancia", 2000f,
            new ConfigDescription("Alcance da malha grosseira do terreno já visto, em chunks. Zero desliga. A geração de terreno novo entra neste mesmo controle.",
                new AcceptableValueRange<float>(0f, 10000f)));
        horizon.Bind(Config, horizonDistance, message => Logger.LogInfo(message));
        Logger.LogInfo(
            "Grafico: " + SystemInfo.graphicsDeviceType + ", " + SystemInfo.graphicsDeviceVersion +
            ", ray tracing " + (SystemInfo.supportsRayTracing ? "ativo" : "indisponivel") +
            ", compute " + (SystemInfo.supportsComputeShaders ? "sim" : "nao") + ".");
        Logger.LogInfo(WaterFaces.Install());
        ApplyHardwareProfile(freshInstall);
    }

    private void Update()
    {
        dlss.InstallInGameMenu(gameObject);
        UpdateModMenu();
        WarnDx12();
        // Chuva de teste: o clima do jogo reescreve a nebulosidade todo quadro, entao
        // ela e reaplicada enquanto estiver ligada.
        if (testRain && DayTimeManager.instance != null && DayTimeManager.instance.weather != null)
        {
            var held = DayTimeManager.instance.weather;
            Vector3 w = held.wind.sqrMagnitude > 0.01f ? held.wind.normalized : new Vector3(0.8f, 0f, 0.6f);
            held.ApplyNetworkWeather(1f, 1f, w.x * 0.8f, w.z * 0.8f);
            held.cloudiness = 1f;
            held.humidity = 1f;
        }
        bench?.Update();
        var keyboard = Keyboard.current;
        // Atalhos de teclado: opcionais (tudo esta no menu ESC > Graficos).
        if (keyboard != null && keysOn.Value)
        {
            if (Pressed(keyboard, keyRays))
                SetRays(!pathTraceOn.Value);
            if (Pressed(keyboard, keyRain))
                SetTestRain(!testRain);
            if (Pressed(keyboard, keyBench))
                StartBench();
            if (Pressed(keyboard, keyMenu))
                horizon.ToggleScreen();
            if (Pressed(keyboard, keyDlss) && (keyboard.leftShiftKey.isPressed || keyboard.rightShiftKey.isPressed))
            {
                // Shift+F5: proxima combinacao de sinais do jitter (X+Y+, X+Y-, X-Y+, X-Y-).
                int combo = ((dlssFlipX.Value ? 2 : 0) + (dlssFlipY.Value ? 1 : 0) + 1) % 4;
                dlssFlipX.Value = (combo & 2) != 0;
                dlssFlipY.Value = (combo & 1) != 0;
                ShowStatus("Shift+F5: jitter do DLSS X" + (dlssFlipX.Value ? "-" : "+") + " Y" + (dlssFlipY.Value ? "-" : "+") +
                    " (" + (combo + 1) + "/4)");
                Logger.LogInfo(status);
            }
            else if (Pressed(keyboard, keyDlss))
            {
                string next = dlss.CycleMode();
                ShowStatus("F5: DLSS " + (next ?? "indisponivel"));
                Logger.LogInfo(status);
            }
            if (Pressed(keyboard, keyDebug))
                SetDebugView((screenDebug + 1) % 4);
            if (Pressed(keyboard, keyMod))
                SetRenderer(!enabledRenderer);
        }

        if (!enabledRenderer)
            return;
        if (Time.unscaledTime >= nextScan)
        {
            // Varredura da cena inteira (materiais, renderers): pesada. Rapida enquanto
            // o mundo carrega, depois a cada 8 s.
            nextScan = Time.unscaledTime + (Time.unscaledTime - enabledAt < 30f ? 2f : 8f);
            ReplaceTerrainMaterials();
            ConfigureChunkShadows();
            RefreshCharacters();
        }
    }

    // Personagens, mobs e NPCs usam shaders do Unity (Legacy Diffuse, Standard) e o
    // jogo os troca para Transparent/DiffuseCullOff ao surgir/sumir: transparentes,
    // ficam fora da profundidade (sem luz de tela, sem sombra) e parecem fantasmas.
    // Aqui eles passam para o shader de personagem do mod; como o jogo reatribui o
    // shader, a troca e conferida a cada quadro nos materiais ja vistos.
    private Shader character;
    private SkySystem skySystem;
    private PerfBench bench;
    private float enabledAt;
    private ConfigEntry<bool> dlssFlipY;
    private ConfigEntry<bool> dlssLight;
    private ConfigEntry<bool> dlssFlipX;
    private ConfigEntry<int> screenLightScale;
    private ConfigEntry<bool> optimizedOn;

    // ------------------------------------------------------------------ modo otimizado
    // Camada por cima da configuracao: so vale com o mod ligado e nao grava nada no .cfg.
    private bool Optimized => optimizedOn.Value && enabledRenderer;
    private const int OptimizedPixelLights = 4;     // cada luz por pixel redesenha o terreno (com raio por pixel)
    private const int OptimizedGrassRadius = 64, OptimizedGrassDensity = 8;

    private void SetOptimized(bool on)
    {
        optimizedOn.Value = on;
        ShowStatus(ModText.T("optimized") + ": " + ModText.T(on ? "on" : "off"));
        Logger.LogInfo(status);
    }

    public void OptimizedMode(string value) => SetOptimized(value == "on");

    // DLSS escolhido pelo modo otimizado quando o jogador deixou o DLSS desligado:
    // a imagem interna fica perto de 1080p em 4K e 1440p, e em 1080p so um pouco menor.
    private static string AutoDlss(int height) =>
        height >= 2000 ? "Desempenho" : height >= 1300 ? "Equilibrado" : "Qualidade";

    private void ApplyOptimized()
    {
        bool opt = Optimized;
        // DLSS automatico desligado: a saida do DLSS sai preta (a ponte nativa grava fora da ordem do Unity).
        dlss.AutoMode = null;
        int lights = opt ? OptimizedPixelLights : Mathf.Max(previousPixelLights, 14);
        if (QualitySettings.pixelLightCount != lights)
            QualitySettings.pixelLightCount = lights;
    }
    private GrassField grassField;
    private ConfigEntry<bool> grassBladesOn;
    private ConfigEntry<bool> grassTrampleOn;
    private ConfigEntry<float> grassStrength;
    private ConfigEntry<int> grassDensity;
    private ConfigEntry<float> grassHeight;
    private ConfigEntry<int> grassRadius;
    private bool testRain;
    private ConfigEntry<bool> skyOn;
    private ConfigEntry<bool> cloudsOn;
    private ConfigEntry<float> spaceSunElevation;
    private ConfigEntry<float> cloudBase;
    private ConfigEntry<float> cloudThickness;
    private readonly List<Material> characterMaterials = new List<Material>();
    private readonly Dictionary<Material, Shader> characterOriginals = new Dictionary<Material, Shader>();
    private readonly HashSet<Material> characterSeen = new HashSet<Material>();

    private static bool CharacterShader(string name) =>
        name == "Legacy Shaders/Diffuse" || name == "Standard" || name == "Transparent/DiffuseCullOff"
        || name == "Legacy Shaders/Transparent/Cutout/Diffuse" || name == "Legacy Shaders/Bumped Diffuse"
        || name == "Mobile/Diffuse" || name == "Legacy Shaders/Transparent/Diffuse";

    private void RefreshCharacters()
    {
        if (character == null || !character.isSupported)
            return;
        characterMaterials.RemoveAll(m => m == null);
        foreach (var renderer in FindObjectsByType<SkinnedMeshRenderer>())
        {
            if (renderer == null)
                continue;
            foreach (var material in renderer.sharedMaterials)
            {
                if (material == null || material.shader == null || !characterSeen.Add(material))
                    continue;
                if (material.shader != character && !CharacterShader(material.shader.name))
                    continue;
                characterMaterials.Add(material);
            }
            if (renderer.shadowCastingMode == ShadowCastingMode.Off)
                renderer.shadowCastingMode = ShadowCastingMode.On;
            renderer.receiveShadows = true;
        }
    }

    private void UpdateCharacters()
    {
        if (character == null || !character.isSupported)
            return;
        foreach (var material in characterMaterials)
        {
            if (material == null || material.shader == character)
                continue;
            Shader game = material.shader;
            if (game == null || !CharacterShader(game.name))
                continue;
            if (!characterOriginals.ContainsKey(material))
                characterOriginals[material] = game;
            bool cutout = game.name.Contains("Cutout");
            Vector2 scale = material.HasProperty("_MainTex") ? material.GetTextureScale("_MainTex") : Vector2.one;
            Vector2 offset = material.HasProperty("_MainTex") ? material.GetTextureOffset("_MainTex") : Vector2.zero;
            material.shader = character;
            material.renderQueue = -1;
            material.SetTextureScale("_MainTex", scale);
            material.SetTextureOffset("_MainTex", offset);
            material.SetFloat("_BSCutout", cutout ? 1f : 0f);
        }
    }

    // Vento: o WeatherController do jogo escreve _WindDirection/_WindStrength/_WindSpeed
    // so no material do terreno (Earth), no de cruz (grama) e no transparente, e so
    // quando _InteractiveLeaves/_InteractiveGrass > 0.5. O material das folhas
    // (Earth_Leaves) nao recebe nada: aqui ele copia do terreno a cada quadro.
    private static readonly string[] WindProps = { "_WindStrength", "_WindSpeed" };
    private float nextWindLog;
    private void SyncWind()
    {
        Material leafSource = null, grassSource = null;
        foreach (var entry in originals)
        {
            Material m = entry.Key;
            if (m == null)
                continue;
            if (m.shader == replacement && m.HasProperty("_InteractiveLeaves") && leafSource == null)
                leafSource = m;
            else if (m.shader == grass && grassSource == null)
                grassSource = m;
        }
        foreach (var entry in originals)
        {
            Material m = entry.Key;
            if (m == null || m == leafSource || m == grassSource)
                continue;
            Material source = m.shader == leaves || m.shader == glass ? leafSource : (m.shader == grass ? grassSource : null);
            if (source == null)
                continue;
            string flag = m.shader == grass ? "_InteractiveGrass" : "_InteractiveLeaves";
            string sourceFlag = source.shader == grass ? "_InteractiveGrass" : "_InteractiveLeaves";
            m.SetFloat(flag, source.GetFloat(sourceFlag));
            foreach (string p in WindProps)
                m.SetFloat(p, source.GetFloat(p));
            m.SetVector("_WindDirection", source.GetVector("_WindDirection"));
        }
        if (Time.unscaledTime >= nextWindLog)
        {
            nextWindLog = Time.unscaledTime + 60f;
            foreach (var entry in originals)
            {
                Material m = entry.Key;
                if (m == null || !(m.shader == leaves || m.shader == grass || m.shader == replacement))
                    continue;
                Logger.LogInfo("Vento " + m.name + " (" + m.shader.name + "): folhas " + m.GetFloat("_InteractiveLeaves")
                    + " grama " + m.GetFloat("_InteractiveGrass") + " forca " + m.GetFloat("_WindStrength")
                    + " velocidade " + m.GetFloat("_WindSpeed") + " direcao " + m.GetVector("_WindDirection")
                    + " balanco " + m.GetFloat("_SwayHorizontal") + "/" + m.GetFloat("_SwayVertical"));
            }
        }
    }

    private void RestoreCharacters()
    {
        foreach (var entry in characterOriginals)
        {
            if (entry.Key != null && entry.Key.shader == character)
                entry.Key.shader = entry.Value;
        }
        characterOriginals.Clear();
        characterMaterials.Clear();
        characterSeen.Clear();
    }

    private void EnableRenderer()
    {
        if (GraphicsSettings.currentRenderPipeline != null)
        {
            Logger.LogWarning("O prototipo requer o pipeline Built-in.");
            return;
        }

        if (bundle == null)
        {
            string path = Path.Combine(Path.GetDirectoryName(Info.Location), "blockstory-terrain");
            if (!File.Exists(path))
            {
                Logger.LogWarning("AssetBundle blockstory-terrain ausente.");
                return;
            }
            bundle = AssetBundle.LoadFromFile(path);
            if (bundle != null)
            {
                replacement = bundle.LoadAsset<Shader>("Assets/OpaqueTerrain.shader");
                leaves = bundle.LoadAsset<Shader>("Assets/Leaves.shader");
                grass = bundle.LoadAsset<Shader>("Assets/Grass.shader");
                glass = bundle.LoadAsset<Shader>("Assets/Glass.shader");
                bloomShader = bundle.LoadAsset<Shader>("Assets/TerrainBloom.shader");
                water = bundle.LoadAsset<Shader>("Assets/WaterSurface.shader");
                litModel = bundle.LoadAsset<Shader>("Assets/Model.shader");
                litModelTransparent = bundle.LoadAsset<Shader>("Assets/ModelTransparent.shader");
                character = bundle.LoadAsset<Shader>("Assets/Character.shader");
                grassField = new GrassField(bundle.LoadAsset<Shader>("Assets/GrassBlades.shader"),
                    bundle.LoadAsset<ComputeShader>("Assets/GrassBlades.compute"),
                    bundle.LoadAsset<ComputeShader>("Assets/GrassBladesRT.compute"), message => Logger.LogInfo(message));
                grassField.RaysReady = () => pathTraceOn.Value && meshAccel.ComputeReady && Shader.GetGlobalFloat("_BSMeshRt") > 0.5f;
                grassField.BindRays = (cmd, cs, k) => meshAccel.BindCompute(cmd, cs, k);
                skySystem = new SkySystem(bundle.LoadAsset<Shader>("Assets/Sky.shader"),
                    bundle.LoadAsset<Shader>("Assets/Clouds.shader"), message => Logger.LogInfo(message));
                motionVectors = bundle.LoadAsset<Shader>("Assets/MotionVectors.shader");
                horizonShader = bundle.LoadAsset<Shader>("Assets/Horizon.shader");
                ItemVisuals.Shader = bundle.LoadAsset<Shader>("Assets/ItemDrop.shader");
                horizon.SetShader(horizonShader);
                pathShader = bundle.LoadAsset<ComputeShader>("Assets/PathTrace.compute");
                screenShader = bundle.LoadAsset<ComputeShader>("Assets/ScreenLight.compute");
                traceShader = bundle.LoadAsset<ComputeShader>("Assets/RtTrace.compute");
                dlss.SetSanitizer(screenShader);
                dlss.SetShader(motionVectors);
            }
        }

        if (leaves == null || !leaves.isSupported || grass == null || !grass.isSupported ||
            glass == null || !glass.isSupported)
            Logger.LogWarning($"Shaders de vegetacao/vidro: folhas={leaves != null && leaves.isSupported}, " +
                $"grama={grass != null && grass.isSupported}, vidro={glass != null && glass.isSupported}");

        if (replacement == null || !replacement.isSupported)
        {
            Logger.LogWarning("Shader do terreno ausente ou incompativel.");
            return;
        }

        if (Chainloader.PluginInfos.TryGetValue("blockstory.lighting.prototype", out var previous) &&
            previous.Instance != null && previous.Instance.enabled)
        {
            previousLightingPlugin = previous.Instance;
            previousLightingPlugin.enabled = false;
        }

        previousPixelLights = QualitySettings.pixelLightCount;
        previousShadowDistance = QualitySettings.shadowDistance;
        previousShadows = QualitySettings.shadows;
        previousCascadeCount = QualitySettings.shadowCascades;
        previousCascadeSplit = QualitySettings.shadowCascade4Split;
        previousShadowProjection = QualitySettings.shadowProjection;
        previousShadowResolution = QualitySettings.shadowResolution;
        QualitySettings.pixelLightCount = Mathf.Max(previousPixelLights, 14);
        QualitySettings.shadowDistance = ActiveShadowDistance();
        QualitySettings.shadowProjection = ShadowProjection.StableFit;
        QualitySettings.shadowResolution = ShadowResolution.High;
        QualitySettings.shadowCascades = 2;
        QualitySettings.shadowCascade2Split = 0.33f;
        Shader.SetGlobalFloat(SunShadowRange, ActiveShadowDistance());
        Logger.LogInfo("Sombras solares: " + ActiveShadowDistance() + " blocos, duas cascatas, mapa " + ShadowMapSize() + ".");
        QualitySettings.shadows = ShadowQuality.All;
        enabledRenderer = true;
        BlobShadows.Set(true);
        CloudBlocks.Set(true);
        ReplaceTerrainMaterials();
        ConfigureChunkShadows();
        nextScan = Time.unscaledTime + 0.5f;
        enabledAt = Time.unscaledTime;
        ShowStatus("F10: renderizador ativo. F8 liga raios. O DLSS fica nos gráficos do jogo");
        Logger.LogInfo("Renderizador por pixel ativado; materiais: " + originals.Count);
    }

    private void ReplaceTerrainMaterials()
    {
        foreach (var material in Resources.FindObjectsOfTypeAll<Material>())
        {
            if (material == null || material.shader == null || originals.ContainsKey(material))
                continue;
            Shader target = material.shader.name switch
            {
                "UBuild/Earth" => replacement,
                "UBuild/Earth_Leaves" => leaves,
                "UBuild/Cross" => grass,
                "UBuild/Water" => water,
                "UBuild/Earth_Transparent" => glass,
                "UBuild/Earth_Transparent_Far" => glass,
                "UBuild/Model" => IsParticle(material) ? null : litModel,
                "UBuild/ModelTransparent" => IsParticle(material) ? null : litModelTransparent,
                _ => null
            };
            if (target == null || !target.isSupported)
                continue;
            originals.Add(material, material.shader);
            if (target == replacement && (bounceTerrain == null || material.name == "TerrainMobile"))
                bounceTerrain = material;
            if (material.HasProperty("_MainTex") && target != water)
            {
                Vector2 scale = material.GetTextureScale("_MainTex");
                Vector2 offset = material.GetTextureOffset("_MainTex");
                material.shader = target;
                material.SetTextureScale("_MainTex", scale);
                material.SetTextureOffset("_MainTex", offset);
                Logger.LogInfo($"Atlas {material.name}: escala {scale}, deslocamento {offset}");
            }
            else
            {
                material.shader = target;
                Logger.LogInfo($"Material de agua: {material.name} usa {target.name}");
            }
        }
    }

    private bool IsReplacement(Shader shader) =>
        shader != null && (shader == replacement || shader == leaves || shader == grass || shader == glass);

    private bool IsSwapped(Shader shader) =>
        IsReplacement(shader) || shader == water || shader == litModel || shader == litModelTransparent;

    private static bool IsParticle(Material material) =>
        material.name.IndexOf("Particle", System.StringComparison.OrdinalIgnoreCase) >= 0;

    private void LateUpdate()
    {
        if (!enabledRenderer)
            return;
        ApplyOptimized();
        UpdateCharacters();
        SyncWind();
        UpdateSkyLight();
        var manager = DayTimeManager.instance;
        Camera camera = manager != null && manager.isActiveAndEnabled ? Camera.main : null;
        UpdateBloom(camera);
        Transform player = carriedLighting.Update(manager, out Vector3 bodyPosition);
        bool rays = false;
        if (pathTraceOn.Value)
            rays = meshAccel.Update(camera, message => Logger.LogInfo(message));
        else
            meshAccel.Suspend();
        if (rays)
        {
            if (pathTrace != null)
            {
                pathTrace.enabled = false;
                pathTrace.Disable();
            }
        }
        else
            UpdatePathTrace(camera);
        if (rays)
            Shader.EnableKeyword("BS_MESH_RT");
        else
            Shader.DisableKeyword("BS_MESH_RT");
        ApplyShadowMode(rays);
        UpdateScreenLight(camera, rays);
        UpdateSky(camera);
        UpdateGrass(camera, player);
        worldEmitters.Update(player, bodyPosition, message => Logger.LogInfo(message));
        worldBounce.Update(camera, bounceTerrain, worldKeyLight, Shader.GetGlobalVector(SkyLight),
            null, carriedLighting.Emitter, indirectStrength.Value, LogWater);
        PublishDirectLights();
        waterView.Update(water != null && water.isSupported ? camera : null, LogWater);
        // Estrutura de raios do horizonte desligada: suspeita dos crashes (device
        // removed) desde que entrou. Os shaders recebem a cena proxima no lugar e o
        // parametro zerado, entao nenhum raio vai ao horizonte.
        horizon.RaysWanted = false;
        if (!horizon.RaysWanted && rays && meshAccel.Scene != null)
        {
            Shader.SetGlobalRayTracingAccelerationStructure("_BSFarAccel", meshAccel.Scene);
            Shader.SetGlobalVector("_BSFarParams", Vector4.zero);
        }
        Shader.SetGlobalVector("_BSRtFeatures", new Vector4(farRaysOn.Value ? 1f : 0f, glossOn.Value ? 1f : 0f, 0f, 0f));
        horizon.Update(camera);
        Shader.SetGlobalVector(LayerSkyId, new Vector4(horizon.LayerSky / 16f, horizon.LayerSky / 15f, 0f, 0f));
        if (rays)
        {
            // Os shaders com raios sempre leem _BSFarAccel: sem horizonte pronto, a
            // cena proxima entra so para nao ficar vazia (parametro desligado).
            if (horizon.FarAccel == null && meshAccel.Scene == null)
                Shader.DisableKeyword("BS_MESH_RT");   // nada valido para ligar
            if (horizon.FarAccel == null && meshAccel.Scene != null)
            {
                Shader.SetGlobalRayTracingAccelerationStructure("_BSFarAccel", meshAccel.Scene);
                Shader.SetGlobalVector("_BSFarParams", Vector4.zero);
            }
            if (screenLight != null)
            {
                screenLight.FarAccel = horizon.FarAccel;
                screenLight.FarParams = horizon.FarParams;
            }
        }
        dlss.FlipJitterY = dlssFlipY.Value;
        dlss.FlipJitterX = dlssFlipX.Value;
        dlss.LightModel = dlssLight.Value;
        dlss.Tick(camera);
    }

    private void LogWater(string message) => Logger.LogInfo(message);

    // Passe de luz de tela na camera do mundo: raios com F8, AO e contato sem.
    private void UpdateScreenLight(Camera camera, bool rays)
    {
        if (screenLight != null && (camera == null || screenLight.gameObject != camera.gameObject))
        {
            Destroy(screenLight);
            screenLight = null;
        }
        if (camera == null || screenShader == null || !SystemInfo.supportsComputeShaders)
            return;
        if (!screenLightOn.Value)
        {
            if (screenLight != null)
                screenLight.Wanted = ScreenLighting.Mode.Off;
            return;
        }
        if (screenLight == null)
        {
            screenLight = camera.gameObject.AddComponent<ScreenLighting>();
            if (!screenLight.SetShaders(screenShader, traceShader))
            {
                Logger.LogWarning("Luz de tela indisponivel: " + screenLight.Fault);
                Destroy(screenLight);
                screenLight = null;
                return;
            }
            Logger.LogInfo("Luz de tela na camera " + camera.name + (screenLight.CanTrace
                ? ": raios com F8, oclusao e contato sem."
                : ": so oclusao e contato (" + (screenLight.Fault ?? "sem ray tracing inline") + ")."));
        }
        Vector4 sky = Shader.GetGlobalVector(SkyLight);
        bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
        Color light = worldKeyLight != null
            ? (linear ? worldKeyLight.color.linear : worldKeyLight.color) * worldKeyLight.intensity
            : Color.black;
        Color sunLight = bounceTerrain != null && bounceTerrain.HasProperty("_SunLight")
            ? bounceTerrain.GetColor("_SunLight")
            : new Color(0.78f, 0.78f, 0.78f);
        if (linear)
            sunLight = sunLight.linear;
        screenLight.Wanted = rays ? ScreenLighting.Mode.Rays : ScreenLighting.Mode.Raster;
        screenLight.Resolution = screenLightScale.Value;
        screenLight.DebugView = screenDebug;
        screenLight.Report = message => Logger.LogInfo(message);
        screenLight.Accel = meshAccel;
        screenLight.SunDirection = sky;
        screenLight.SunColor = KeyColor(sky, light);
        // x1.3: mesmo ganho do ceu no TerrainForward (luz ambiente mais aberta).
        // Ceu da camada: na lua (espaco-1/2) o ar aberto grava ceu 4 e o ambiente do
        // terreno fica em 4/16; os raios usam o mesmo brilho (antes viam ceu cheio e o
        // terreno perto ficava ~4x mais claro que o de longe e o horizonte).
        float layerSky = horizon.LayerSky / 15f;
        screenLight.Sky = Multiply(Max0(sunLight), SkyTint(sky)) * (1.3f * layerSky);
    }

    private static readonly int LayerSkyId = Shader.PropertyToID("_BSLayerSky");

    // ------------------------------------------------------------------ acoes
    // Usadas pelos atalhos e pelo menu ESC > Graficos.
    private static readonly string[] DebugNames =
    {
        "imagem normal",
        "validade da luz de tela (verde usa, vermelho rejeita, roxo fora)",
        "luz do passe (raios: luz indireta; raster: oclusao)",
        "sombra do passe (raios: sol; raster: contato)"
    };

    private void SetRenderer(bool on)
    {
        if (on == enabledRenderer)
            return;
        if (on)
            EnableRenderer();
        else
            Restore();
    }

    private void SetRays(bool on)
    {
        if (!enabledRenderer)
        {
            ShowStatus("Ligue o mod grafico antes do ray tracing");
            return;
        }
        pathTraceOn.Value = on;
        ShowStatus(on ? "Raios na malha ligados" : "Rasterizacao, sem raios");
        Logger.LogInfo(status);
    }

    private void SetTestRain(bool on)
    {
        var weather = DayTimeManager.instance != null ? DayTimeManager.instance.weather : null;
        if (weather == null)
        {
            ShowStatus("Clima indisponivel");
            testRain = false;
            return;
        }
        testRain = on;
        if (!on)
            weather.ClearNetworkWeather();
        ShowStatus(on ? "Chuva de teste ligada" : "Clima normal");
        Logger.LogInfo(status);
    }

    private void StartBench()
    {
        if (!enabledRenderer)
            return;
        if (bench == null)
            bench = CreateBench();
        if (!bench.Running)
        {
            ShowStatus("Medindo desempenho, fique parado ~40 s");
            bench.Start();
        }
    }

    private void SetDebugView(int view)
    {
        screenDebug = Mathf.Clamp(view, 0, 3);
        ShowStatus("Depuracao: " + DebugNames[screenDebug]);
        Logger.LogInfo(status + (screenLight != null ? " - modo " + screenLight.Active : " - passe ausente"));
    }

    // ------------------------------------------------------------------ menu ESC
    private ModMenu modMenu;
    private ConfigEntry<bool> keysOn;
    private ConfigEntry<string> keyMod, keyRays, keyDlss, keyDebug, keyRain, keyMenu, keyBench;

    // Tecla configurada (nome do Key do Input System, "None" desliga).
    private static bool Pressed(Keyboard keyboard, ConfigEntry<string> entry)
    {
        if (entry == null || string.IsNullOrEmpty(entry.Value) || entry.Value == "None")
            return false;
        if (!System.Enum.TryParse(entry.Value, true, out Key key) || key == Key.None)
            return false;
        try
        {
            return keyboard[key].wasPressedThisFrame;
        }
        catch (System.ArgumentException)
        {
            return false;
        }
    }
    private static readonly string[] LightScales = { "Cheia", "Metade", "Um terco" };

    private void UpdateModMenu()
    {
        if (modMenu == null)
            modMenu = BuildModMenu();
        modMenu.Update();
    }

    // ------------------------------------------------------------------ primeira execucao
    // Perfil por hardware: sem ray tracing (ou fora do DirectX 12) comeca sem raios;
    // pouca memoria de video baixa grama, horizonte e luz de tela. So na instalacao
    // nova; depois tudo fica no menu ESC > Graficos.
    private ConfigEntry<bool> profileApplied;
    private bool dx12Warned;

    private void ApplyHardwareProfile(bool freshInstall)
    {
        profileApplied = Config.Bind("Geral", "Perfil automatico aplicado", false,
            "true depois que o mod ajustou as opcoes ao hardware na primeira execucao.");
        bool dx12 = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12;
        if (!dx12)
            Logger.LogWarning("O jogo nao esta em DirectX 12 (" + SystemInfo.graphicsDeviceType + "): ray tracing e DLSS ficam desligados. "
                + "Na Steam: Propriedades > Opcoes de inicializacao > -force-d3d12");
        if (profileApplied.Value)
            return;
        profileApplied.Value = true;
        if (!freshInstall)
            return;
        bool rays = dx12 && SystemInfo.supportsRayTracing && SystemInfo.supportsInlineRayTracing;
        int vram = SystemInfo.graphicsMemorySize;
        int tier = vram >= 10000 ? 2 : (vram >= 6000 ? 1 : 0);
        pathTraceOn.Value = rays && tier >= 1;
        glossOn.Value = rays;
        screenLightScale.Value = tier == 0 ? 3 : 2;
        grassRadius.Value = tier == 2 ? 96 : (tier == 1 ? 64 : 32);
        grassDensity.Value = tier == 2 ? 6 : (tier == 1 ? 4 : 3);
        horizonDistance.Value = tier == 2 ? 600f : (tier == 1 ? 300f : 120f);
        cloudsOn.Value = tier >= 1;
        Logger.LogInfo("Perfil automatico: " + SystemInfo.graphicsDeviceName + ", " + vram + " MB, "
            + (tier == 2 ? "alto" : tier == 1 ? "medio" : "leve") + (rays ? ", ray tracing disponivel." : ", sem ray tracing."));
    }

    // Aviso na tela (uma vez) quando o jogo nao esta em DirectX 12.
    private void WarnDx12()
    {
        if (dx12Warned || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D12 || !enabledRenderer)
            return;
        dx12Warned = true;
        ShowStatus(ModText.T("dx12"));
    }

    private ModMenu BuildModMenu() => new ModMenu(DefineModMenu, message => Logger.LogInfo(message));

    // Linhas do menu, com os textos no idioma do jogo (ModText).
    private void DefineModMenu(ModMenu m)
    {
        string T(string key) => ModText.T(key);
        m.Toggle(T("mod"), () => enabledRenderer, SetRenderer);
        m.Toggle(T("rays"), () => pathTraceOn.Value, SetRays);
        m.Toggle(T("optimized"), () => optimizedOn.Value, SetOptimized);
        m.Toggle(T("screen"), () => screenLightOn.Value, v => screenLightOn.Value = v);
        m.Choice(T("scale"), new[] { "1", "2", "3" }, new[] { T("full"), T("half"), T("third") },
            () => Mathf.Clamp(screenLightScale.Value, 1, 3).ToString(),
            v => screenLightScale.Value = int.Parse(v));
        m.Toggle(T("gloss"), () => glossOn.Value, v => glossOn.Value = v);
        m.Slider(T("horizon"), 0f, 2000f, 10f, "0", () => horizonDistance.Value, v => horizon.SetDistance(v));
        m.Toggle(T("sky"), () => skyOn.Value, v => skyOn.Value = v);
        m.Toggle(T("clouds"), () => cloudsOn.Value, v => cloudsOn.Value = v);
        m.Slider(T("cloudBase"), 80f, 190f, 5f, "0", () => cloudBase.Value, v => cloudBase.Value = v);
        m.Slider(T("cloudThick"), 40f, 160f, 5f, "0", () => cloudThickness.Value, v => cloudThickness.Value = v);
        m.Toggle(T("grass"), () => grassBladesOn.Value, v => grassBladesOn.Value = v);
        m.Toggle(T("trample"), () => grassTrampleOn.Value, v => grassTrampleOn.Value = v);
        m.Slider(T("tufts"), 1f, 16f, 1f, "0", () => grassDensity.Value, v => grassDensity.Value = Mathf.RoundToInt(v));
        m.Slider(T("grassH"), 0.2f, 1.5f, 0.05f, "0.00", () => grassHeight.Value, v => grassHeight.Value = v);
        m.Slider(T("grassR"), 16f, 128f, 4f, "0", () => grassRadius.Value, v => grassRadius.Value = Mathf.RoundToInt(v));
        m.Toggle(T("dlssFixX"), () => dlssFlipX.Value, v => dlssFlipX.Value = v);
        m.Toggle(T("dlssFix"), () => dlssFlipY.Value, v => dlssFlipY.Value = v);
        m.Toggle(T("dlssLight"), () => dlssLight.Value, v => dlssLight.Value = v);
        m.Toggle(T("rain"), () => testRain, SetTestRain);
        m.Choice(T("debug"), new[] { "0", "1", "2", "3" }, new[] { T("normal"), T("valid"), T("light"), T("shadow") },
            () => screenDebug.ToString(), v => SetDebugView(int.Parse(v)));
        m.Choice(T("bench"), new[] { "idle", "run" }, new[] { T("idle"), T("measure") },
            () => bench != null && bench.Running ? "run" : "idle",
            v => { if (v == "run") StartBench(); });
        m.Toggle(T("keys"), () => keysOn.Value, v => keysOn.Value = v);
        m.Key(T("keyMod"), () => keyMod.Value, v => keyMod.Value = v);
        m.Key(T("keyRays"), () => keyRays.Value, v => keyRays.Value = v);
        m.Key(T("keyDlss"), () => keyDlss.Value, v => keyDlss.Value = v);
        m.Key(T("keyRain"), () => keyRain.Value, v => keyRain.Value = v);
        m.Key(T("keyDebug"), () => keyDebug.Value, v => keyDebug.Value = v);
        m.Key(T("keyMenu"), () => keyMenu.Value, v => keyMenu.Value = v);
        m.Key(T("keyBench"), () => keyBench.Value, v => keyBench.Value = v);
    }
    private PerfBench CreateBench()
    {
        var b = new PerfBench(message => Logger.LogInfo(message));
        b.Context = () => "DLSS " + dlssMode.Value + (dlss.AutoMode != null && dlssMode.Value == "Desligado" ? " (auto " + dlss.AutoMode + ")" : "")
            + ", raios " + pathTraceOn.Value + ", otimizado " + optimizedOn.Value;
        b.Saving = on => { Config.SaveOnConfigSet = on; if (on) Config.Reload(); };
        b.Add("raios (F8)", () => pathTraceOn.Value, v => pathTraceOn.Value = v);
        b.Add("luz de tela", () => screenLightOn.Value, v => screenLightOn.Value = v);
        b.Add("nuvens", () => cloudsOn.Value, v => cloudsOn.Value = v);
        b.Add("ceu do mod", () => skyOn.Value, v => skyOn.Value = v);
        b.Add("grama 3D", () => grassBladesOn.Value, v => grassBladesOn.Value = v);
        b.Add("pisar na grama", () => grassTrampleOn.Value, v => grassTrampleOn.Value = v);
        b.Add("horizonte (DH)", () => !horizon.Suppressed, v => horizon.Suppressed = !v);
        b.Add("DLSS (4K nativo)", () => !dlss.Bypass && dlss.CurrentMode != "Desligado", v => dlss.Bypass = !v);
        // Com DLSS ligado, separam o custo: reconstrucao, jitter e modelo.
        b.Add("avaliacao do DLSS", () => dlss.CurrentMode != "Desligado" && !dlss.SkipEvaluate, v => dlss.SkipEvaluate = !v);
        b.Add("jitter do DLSS", () => dlss.CurrentMode != "Desligado" && !dlss.NoJitter, v => dlss.NoJitter = !v);
        b.Add("modelo K (usa E)", () => dlss.CurrentMode != "Desligado" && !dlss.LightModel, v => { dlss.LightModel = !v; dlssLight.Value = !v; });
        b.Add("bloom e feixes", () => bloom == null || bloom.enabled, v => { if (bloom != null) bloom.enabled = v; });
        return b;
    }

    private void UpdateGrass(Camera camera, Transform player)
    {
        if (grassField == null)
            return;
        if (horizon.ExtraGui == null)
            horizon.ExtraGui = DrawGrassMenu;
        grassField.BladesOn = grassBladesOn.Value;
        grassField.TrampleOn = grassTrampleOn.Value;
        grassField.Strength = grassStrength.Value;
        grassField.BladesPerBlock = Optimized ? Mathf.Min(grassDensity.Value, OptimizedGrassDensity) : grassDensity.Value;
        grassField.Height = grassHeight.Value;
        grassField.Radius = Optimized ? Mathf.Min(grassRadius.Value, OptimizedGrassRadius) : grassRadius.Value;
        Material plants = null;
        foreach (var entry in originals)
            if (entry.Key != null && entry.Key.shader == grass)
            {
                plants = entry.Key;
                break;
            }
        Vector4 sky = Shader.GetGlobalVector(SkyLight);
        bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
        Color light = worldKeyLight != null
            ? (linear ? worldKeyLight.color.linear : worldKeyLight.color) * worldKeyLight.intensity
            : Color.black;
        Color sunLight = bounceTerrain != null && bounceTerrain.HasProperty("_SunLight")
            ? bounceTerrain.GetColor("_SunLight")
            : new Color(0.78f, 0.78f, 0.78f);
        if (linear)
            sunLight = sunLight.linear;
        grassField.Update(camera, player, bounceTerrain, plants,
            Multiply(Max0(sunLight), SkyTint(sky)) * 1.3f, KeyColor(sky, light));
    }

    // Secao da grama no menu F11.
    private void DrawGrassMenu()
    {
        GUILayout.Label("Grama dinamica");
        grassBladesOn.Value = GUILayout.Toggle(grassBladesOn.Value, " Grama 3D (tufos) sobre os blocos de grama");
        grassTrampleOn.Value = GUILayout.Toggle(grassTrampleOn.Value, " Grama dobra ao pisar (jogador e mobs)");
        GUILayout.Label("Forca da pisada: " + grassStrength.Value.ToString("0.00"));
        float strength = GUILayout.HorizontalSlider(grassStrength.Value, 0f, 1f);
        if (Mathf.Abs(strength - grassStrength.Value) > 0.01f)
            grassStrength.Value = Mathf.Round(strength * 20f) / 20f;
        GUILayout.Label("Tufos por bloco: " + grassDensity.Value);
        int density = Mathf.RoundToInt(GUILayout.HorizontalSlider(grassDensity.Value, 1f, 16f));
        if (density != grassDensity.Value)
            grassDensity.Value = density;
        GUILayout.Label("Altura da grama: " + grassHeight.Value.ToString("0.00") + " bloco");
        float height = GUILayout.HorizontalSlider(grassHeight.Value, 0.1f, 1.5f);
        if (Mathf.Abs(height - grassHeight.Value) > 0.01f)
            grassHeight.Value = Mathf.Round(height * 20f) / 20f;
        GUILayout.Label("Alcance: " + grassRadius.Value + " blocos");
        int radius = Mathf.RoundToInt(GUILayout.HorizontalSlider(grassRadius.Value, 16f, 128f));
        if (radius != grassRadius.Value)
            grassRadius.Value = radius;
    }

    private void UpdateSky(Camera camera)
    {
        if (skySystem == null || !skySystem.Ready)
            return;
        if (!skyOn.Value || camera == null)
        {
            skySystem.Restore();
            return;
        }
        Vector4 sky = Shader.GetGlobalVector(SkyLight);
        bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
        Color light = worldKeyLight != null
            ? (linear ? worldKeyLight.color.linear : worldKeyLight.color) * worldKeyLight.intensity
            : Color.black;
        Color sunLight = bounceTerrain != null && bounceTerrain.HasProperty("_SunLight")
            ? bounceTerrain.GetColor("_SunLight")
            : new Color(0.78f, 0.78f, 0.78f);
        if (linear)
            sunLight = sunLight.linear;
        skySystem.CloudsOn = cloudsOn.Value;
        skySystem.SpaceSunElevation = spaceSunElevation.Value;
        skySystem.CloudBase = cloudBase.Value;
        skySystem.CloudThickness = cloudThickness.Value;
        skySystem.Update(camera, KeyColor(sky, light), Multiply(Max0(sunLight), SkyTint(sky)) * 1.3f);
    }

    // Copias das formulas do TerrainForward/TerrainLight, para o passe de tela
    // iluminar exatamente como o terreno.
    private static float Smooth(float a, float b, float x) => Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(a, b, x));

    private static Color KeyColor(Vector4 sky, Color light)
    {
        float daylight = Smooth(0.08f, 0.72f, Mathf.Clamp01(sky.y));
        Color temperature = Color.Lerp(new Color(1.18f, 0.69f, 0.41f), new Color(1.05f, 0.98f, 0.89f), daylight);
        Color sun = Multiply(Max0(light), temperature) * 1.42f;
        if (sky.w < 0f)
        {
            Color moon = new Color(Mathf.Max(light.r, 0.18f), Mathf.Max(light.g, 0.23f), Mathf.Max(light.b, 0.34f));
            sun = Multiply(moon, new Color(0.56f, 0.79f, 1.06f));
        }
        sun.a = 1f;
        return sun;
    }

    private static Color SkyTint(Vector4 sky)
    {
        float night = Mathf.Clamp01(-sky.w);
        float lowSun = Mathf.Clamp01(sky.w) * (1f - Smooth(0.08f, 0.62f, sky.y));
        Color tint = Color.Lerp(new Color(0.48f, 0.55f, 0.66f), new Color(0.56f, 0.51f, 0.58f), lowSun);
        return Color.Lerp(tint, new Color(0.34f, 0.50f, 0.73f), night);
    }

    private static Color Multiply(Color a, Color b) => new Color(a.r * b.r, a.g * b.g, a.b * b.b, 1f);
    private static Color Max0(Color c) => new Color(Mathf.Max(c.r, 0f), Mathf.Max(c.g, 0f), Mathf.Max(c.b, 0f), 1f);

    private void UpdateBloom(Camera camera)
    {
        if (bloom != null && bloom.gameObject != (camera != null ? camera.gameObject : null))
        {
            bloom.enabled = false;
            Destroy(bloom);
            bloom = null;
        }

        if (bloom == null && camera != null && bloomShader != null && bloomShader.isSupported)
        {
            bloom = camera.gameObject.AddComponent<TerrainBloom>();
            bloom.SetShader(bloomShader, water != null && water.isSupported);
            Logger.LogInfo("Bloom ativo na camera: " + camera.name);
        }
    }

    private void UpdatePathTrace(Camera camera)
    {
        if (pathTrace != null && (camera == null || pathTrace.gameObject != camera.gameObject))
        {
            pathTrace.enabled = false;
            Destroy(pathTrace);
            pathTrace = null;
        }
        if (pathTrace == null && camera != null && pathShader != null && SystemInfo.supportsComputeShaders)
        {
            pathTrace = camera.gameObject.AddComponent<PathTrace>();
            pathTrace.SetShader(pathShader);
            Logger.LogInfo("Raios de luz e sombra disponiveis. F8 liga e desliga.");
        }
        if (pathTrace == null)
            return;
        pathTrace.enabled = pathTraceOn.Value;
        if (!pathTrace.enabled)
        {
            pathTrace.Disable();
            return;
        }
        Light player = carriedLighting.Emitter;
        pathTrace.Tick(Shader.GetGlobalVector(SkyLight), worldKeyLight, player, LogWater);
    }

    private void UpdateSkyLight()
    {
        var manager = DayTimeManager.instance;
        Light key = null;
        bool useMoon = false;
        if (manager != null && manager.isActiveAndEnabled)
        {
            if (CanLightTerrain(manager.sunLight))
                key = manager.sunLight;
            else if (CanLightTerrain(manager.moonLight))
            {
                key = manager.moonLight;
                useMoon = true;
            }
            // Espaco: o jogo apaga sol e lua e acende uma luz fixa (spaceLight). Ela
            // e o sol de la: luz direta, sombra, brilho na agua e raios.
            else if (CanLightTerrain(manager.spaceLight))
                key = manager.spaceLight;
            if (useMoon)
                HoldSun(manager.sunLight);
            else
                ReleaseSun();
        }
        else
            ReleaseSun();

        if (key != worldKeyLight)
        {
            RestoreSkyLight();
            if (key == null)
                Logger.LogInfo("Sombras do mundo: transicao para luz ambiente.");
            if (key != null)
            {
                worldKeyLight = key;
                moonActive = useMoon;
                previousSceneSun = RenderSettings.sun;
                previousKeyShadows = key.shadows;
                previousKeyResolution = key.shadowCustomResolution;
                previousKeyMode = key.renderMode;
                Logger.LogInfo($"Sombras do mundo: {(moonActive ? "lua" : "sol")} ({key.name})");
            }
        }

        if (worldKeyLight == null)
        {
            Shader.SetGlobalVector(SkyLight, Vector4.zero);
            return;
        }
        RenderSettings.sun = worldKeyLight;

        Vector3 direction = -worldKeyLight.transform.forward;
        float fadeByElevation = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.005f, 0.13f, direction.y));
        float fadeByIntensity = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.001f, 0.16f, worldKeyLight.intensity));
        float strength = fadeByElevation * fadeByIntensity * (moonActive ? -1f : 1f);
        Shader.SetGlobalVector(SkyLight, new Vector4(direction.x, direction.y, direction.z, strength));
    }

    private float ActiveShadowDistance()
    {
        return Mathf.Min(sunShadowDistance.Value, 64f);
    }

    private int ShadowMapSize()
    {
        return Mathf.Min(2048, sunMapResolution.Value);
    }

    private void ApplyShadowMode(bool rays)
    {
        QualitySettings.shadows = ShadowQuality.All;
        QualitySettings.shadowCascades = 2;
        QualitySettings.shadowCascade2Split = 0.33f;
        QualitySettings.shadowProjection = ShadowProjection.StableFit;
        QualitySettings.shadowDistance = ActiveShadowDistance();
        Shader.SetGlobalFloat(SunShadowRange, ActiveShadowDistance());
        if (worldKeyLight == null)
            return;
        worldKeyLight.shadows = LightShadows.Soft;
        worldKeyLight.shadowCustomResolution = ShadowMapSize();
        worldKeyLight.cullingMask = -1;
        worldKeyLight.renderMode = LightRenderMode.ForcePixel;
    }

    private void ConfigureChunkShadows()
    {
        expiredRenderers.Clear();
        foreach (var entry in originalRenderers)
            if (entry.Key == null)
                expiredRenderers.Add(entry.Key);
        foreach (var renderer in expiredRenderers)
            originalRenderers.Remove(renderer);

        foreach (var chunk in FindObjectsByType<ChunkLoader>())
        {
            var renderer = chunk.GetComponent<Renderer>();
            if (renderer == null || originalRenderers.ContainsKey(renderer))
                continue;
            foreach (var material in renderer.sharedMaterials)
            {
                if (material == null || !IsReplacement(material.shader))
                    continue;
                originalRenderers.Add(renderer, (renderer.shadowCastingMode, renderer.receiveShadows));
                if (renderer.shadowCastingMode == ShadowCastingMode.Off)
                    renderer.shadowCastingMode = ShadowCastingMode.On;
                renderer.receiveShadows = true;
                break;
            }
        }

        if (litModel == null && litModelTransparent == null)
            return;
        foreach (var renderer in FindObjectsByType<Renderer>())
        {
            if (renderer == null || renderer is ParticleSystemRenderer || originalRenderers.ContainsKey(renderer))
                continue;
            bool lit = false;
            foreach (var material in renderer.sharedMaterials)
            {
                if (material != null && (material.shader == litModel || material.shader == litModelTransparent))
                {
                    lit = true;
                    break;
                }
            }
            if (!lit)
                continue;
            originalRenderers.Add(renderer, (renderer.shadowCastingMode, renderer.receiveShadows));
            if (renderer.shadowCastingMode == ShadowCastingMode.Off)
                renderer.shadowCastingMode = ShadowCastingMode.On;
            renderer.receiveShadows = true;
        }
    }

    private void HoldSun(Light sun)
    {
        if (sun == null || sun == worldKeyLight)
        {
            ReleaseSun();
            return;
        }
        if (!sunMasked)
        {
            heldSun = sun;
            heldSunMask = sun.cullingMask;
            sunMasked = true;
        }
        sun.cullingMask = 0;
    }

    private void ReleaseSun()
    {
        if (!sunMasked)
            return;
        if (heldSun != null)
            heldSun.cullingMask = heldSunMask;
        heldSun = null;
        sunMasked = false;
    }

    private static bool CanLightTerrain(Light light) =>
        light != null && light.isActiveAndEnabled && light.type == LightType.Directional &&
        light.intensity > 0.001f && -light.transform.forward.y > 0.005f;

    private void RestoreSkyLight()
    {
        if (worldKeyLight != null)
        {
            if (RenderSettings.sun == worldKeyLight)
                RenderSettings.sun = previousSceneSun;
            worldKeyLight.shadows = previousKeyShadows;
            worldKeyLight.shadowCustomResolution = previousKeyResolution;
            worldKeyLight.renderMode = previousKeyMode;
        }
        worldKeyLight = null;
        moonActive = false;
        ReleaseSun();
        Shader.SetGlobalVector(SkyLight, Vector4.zero);
        previousSceneSun = null;
    }

    private void ShowStatus(string message)
    {
        status = message;
        statusUntil = Time.unscaledTime + 4f;
    }

    private void OnGUI()
    {
        if (Time.unscaledTime < statusUntil)
            GUI.Box(new Rect(20, Screen.height - 150, 640, 30), status);
        horizon.DrawScreen();
    }

    public void DlssMode(string value)
    {
        dlss.SetMode(value);
        Logger.LogInfo("DLSS: " + value);
    }

    public void HorizonDistance(float value)
    {
        horizon.SetDistance(value);
        Logger.LogInfo("Horizonte: " + value.ToString("0"));
    }

    private void PlaceTorch()
    {
        var camera = Camera.main;
        if (camera == null)
        {
            foreach (var candidate in Camera.allCameras)
            {
                if (candidate.cameraType == CameraType.Game && candidate.targetTexture == null &&
                    (camera == null || candidate.farClipPlane > camera.farClipPlane))
                    camera = candidate;
            }
        }
        if (camera == null)
        {
            ShowStatus("F11: camera do mundo indisponivel");
            Logger.LogWarning("F11 recebido sem Camera.main.");
            return;
        }

        if (torch == null)
        {
            torch = new GameObject("Block Story test torch").AddComponent<Light>();
            torch.type = LightType.Point;
            torch.renderMode = LightRenderMode.ForcePixel;
            torch.color = new Color(1f, 0.76f, 0.45f);
            torch.intensity = 1.2f;
            torch.range = TorchRadius;
            torch.shadows = LightShadows.Soft;
            torch.shadowNearPlane = 0.12f;
        }

        Vector3 start = camera.transform.position;
        Vector3 direction = camera.transform.forward;
        float distance = Physics.Raycast(start, direction, out var hit, 3f,
            Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)
            ? Mathf.Max(0.15f, hit.distance - 0.4f) : 3f;
        torch.transform.position = start + direction * distance;
        Vector3 point = torch.transform.position;
        Shader.SetGlobalVector(TorchPosition, new Vector4(point.x, point.y, point.z, TorchRadius));
        ShowStatus("Luz de teste posicionada no mundo");
        Logger.LogInfo("Tocha fixa em " + point);
    }

    private void Restore()
    {
        if (!enabledRenderer)
            return;
        horizon.Hide();
        if (screenLight != null)
        {
            Destroy(screenLight);
            screenLight = null;
        }
        foreach (var entry in originals)
        {
            if (entry.Key != null && IsSwapped(entry.Key.shader))
                entry.Key.shader = entry.Value;
        }
        originals.Clear();
        RestoreCharacters();
        skySystem?.Restore();
        grassField?.Clear();
        foreach (var entry in originalRenderers)
        {
            if (entry.Key == null)
                continue;
            entry.Key.shadowCastingMode = entry.Value.Casting;
            entry.Key.receiveShadows = entry.Value.Receiving;
        }
        originalRenderers.Clear();
        worldBounce.Clear();
        bounceTerrain = null;
        RestoreSkyLight();
        worldEmitters.Clear();
        carriedLighting.Clear();
        UpdateBloom(null);
        UpdatePathTrace(null);
        meshAccel.Clear();
        Shader.DisableKeyword("BS_MESH_RT");
        waterView.Clear();
        dlss.Suspend();
        directLights[0] = Vector4.zero;
        directLights[1] = Vector4.zero;
        Shader.SetGlobalVectorArray(ExtraDirect, directLights);
        Shader.SetGlobalVector(TorchPosition, Vector4.zero);
        if (torch != null)
        {
            torch.enabled = false;
            Destroy(torch.gameObject);
            torch = null;
        }
        QualitySettings.pixelLightCount = previousPixelLights;
        QualitySettings.shadowDistance = previousShadowDistance;
        QualitySettings.shadows = previousShadows;
        QualitySettings.shadowCascades = previousCascadeCount;
        QualitySettings.shadowCascade4Split = previousCascadeSplit;
        QualitySettings.shadowProjection = previousShadowProjection;
        QualitySettings.shadowResolution = previousShadowResolution;
        Shader.SetGlobalFloat(SunShadowRange, 0f);
        enabledRenderer = false;
        dlss.AutoMode = null;
        BlobShadows.Set(false);
        CloudBlocks.Set(false);
        if (previousLightingPlugin != null)
        {
            previousLightingPlugin.enabled = true;
            previousLightingPlugin = null;
        }
        ShowStatus("F10: renderizador original");
        Logger.LogInfo("Renderizador original restaurado.");
    }

    private static Vector4 PackLight(Light light, float range)
    {
        if (light == null || !light.enabled || light.intensity <= 0.001f || range <= 0f)
            return Vector4.zero;
        Vector3 position = light.transform.position;
        return new Vector4(position.x, position.y, position.z, range);
    }

    private void PublishDirectLights()
    {
        directLights[0] = Vector4.zero;
        directLights[1] = Vector4.zero;
        Shader.SetGlobalVectorArray(ExtraDirect, directLights);
        if (torch != null && torch.enabled)
            Shader.SetGlobalVector(TorchPosition, directLights[0]);
    }

    private void OnDisable() => Restore();

    private void OnDestroy()
    {
        if (bundle != null)
            bundle.Unload(true);
    }
}

























