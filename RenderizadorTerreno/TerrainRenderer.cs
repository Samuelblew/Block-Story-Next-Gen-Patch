using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

[BepInPlugin("blockstory.terrain.renderer", "Block Story Terrain Renderer", "0.7.45")]
public sealed class TerrainRenderer : BaseUnityPlugin
{
    private readonly Dictionary<Material, Shader> originals = new Dictionary<Material, Shader>();
    private readonly Dictionary<Renderer, (ShadowCastingMode Casting, bool Receiving)> originalRenderers =
        new Dictionary<Renderer, (ShadowCastingMode, bool)>();
    private readonly List<Renderer> expiredRenderers = new List<Renderer>();
    private Light worldKeyLight;
    private bool moonActive;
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
    private ConfigEntry<bool> pathTraceOn;
    private ConfigEntry<string> dlssMode;
    private readonly DlssUpscaler dlss = new DlssUpscaler();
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
        indirectStrength = Config.Bind("Luz indireta", "Intensidade", 1f,
            new ConfigDescription("Intensidade da luz difusa rebatida pelos blocos. Zero desliga o efeito.",
                new AcceptableValueRange<float>(0f, 2f)));
        sunShadowDistance = Config.Bind("Sombras solares", "Alcance", 176f,
            new ConfigDescription("Distancia das sombras solares, em blocos.",
                new AcceptableValueRange<float>(48f, 224f)));
        if (sunShadowDistance.Value == 112f)
            sunShadowDistance.Value = 176f;
        sunMapResolution = Config.Bind("Sombras solares", "Resolucao", 2048,
            new ConfigDescription("Resolucao maxima do mapa de sombras do sol.",
                new AcceptableValueList<int>(2048, 4096)));
        pathTraceOn = Config.Bind("Ray tracing", "Ativo", false,
            "Path tracing do terreno: sombra, luz rebatida e reflexo no volume de blocos. F8 alterna.");
        dlssMode = Config.Bind("DLSS", "Modo", "Desligado",
            new ConfigDescription("Super Resolution da NVIDIA. O mundo renderiza menor e o DLSS reconstrói a imagem cheia.",
                new AcceptableValueList<string>("Desligado", "Desempenho", "Equilibrado", "Qualidade",
                    "Ultra desempenho", "Ultra qualidade", "DLAA")));
        dlss.Bind(dlssMode, Path.GetDirectoryName(Info.Location), message => Logger.LogInfo(message));
        Logger.LogInfo(
            "Grafico: " + SystemInfo.graphicsDeviceType + ", " + SystemInfo.graphicsDeviceVersion +
            ", ray tracing " + (SystemInfo.supportsRayTracing ? "ativo" : "indisponivel") +
            ", compute " + (SystemInfo.supportsComputeShaders ? "sim" : "nao") + ".");
    }

    private void Update()
    {
        dlss.InstallInGameMenu(gameObject);
        var keyboard = Keyboard.current;
        if (keyboard == null)
            return;
        if (keyboard.f8Key.wasPressedThisFrame)
        {
            if (!enabledRenderer)
                ShowStatus("F10 liga o renderizador antes do ray tracing");
            else
            {
                pathTraceOn.Value = !pathTraceOn.Value;
                ShowStatus(pathTraceOn.Value ? "F8: raios na malha ligados" : "F8: rasterização, sem raios");
                Logger.LogInfo(status);
            }
        }
        if (keyboard.f10Key.wasPressedThisFrame)
        {
            if (enabledRenderer)
                Restore();
            else
                EnableRenderer();
        }

        if (!enabledRenderer)
            return;
        if (Time.unscaledTime >= nextScan)
        {
            nextScan = Time.unscaledTime + 0.5f;
            ReplaceTerrainMaterials();
            ConfigureChunkShadows();
        }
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
                motionVectors = bundle.LoadAsset<Shader>("Assets/MotionVectors.shader");
                pathShader = bundle.LoadAsset<ComputeShader>("Assets/PathTrace.compute");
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
        QualitySettings.shadowDistance = sunShadowDistance.Value;
        QualitySettings.shadowProjection = ShadowProjection.StableFit;
        QualitySettings.shadowResolution = ShadowResolution.High;
        QualitySettings.shadowCascades = 1;
        Shader.SetGlobalFloat(SunShadowRange, 512f);
        Logger.LogInfo("Sombras solares: uma cascata de 512 blocos, mapa solicitado " + sunMapResolution.Value + ".");
        Logger.LogInfo("Chunks alem de 32 blocos continuam na shader detalhada.");
        QualitySettings.shadows = ShadowQuality.All;
        enabledRenderer = true;
        ReplaceTerrainMaterials();
        ConfigureChunkShadows();
        nextScan = Time.unscaledTime + 0.5f;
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
        UpdateSkyLight();
        var manager = DayTimeManager.instance;
        Camera camera = manager != null && manager.isActiveAndEnabled ? Camera.main : null;
        UpdateBloom(camera);
        Transform player = carriedLighting.Update(manager, out Vector3 bodyPosition);
        UpdatePathTrace(camera);
        bool rays = false;
        if (pathTraceOn.Value)
            rays = meshAccel.Update(camera, message => Logger.LogInfo(message));
        else
            meshAccel.Suspend();
        if (rays)
            Shader.EnableKeyword("BS_MESH_RT");
        else
            Shader.DisableKeyword("BS_MESH_RT");
        ApplyShadowMode(rays);
        KeepDetailedChunks();
        worldEmitters.Update(player, bodyPosition, message => Logger.LogInfo(message));
        worldBounce.Update(camera, bounceTerrain, worldKeyLight, Shader.GetGlobalVector(SkyLight),
            null, carriedLighting.Emitter, indirectStrength.Value, LogWater);
        PublishDirectLights();
        waterView.Update(water != null && water.isSupported ? camera : null, LogWater);
        dlss.Tick(camera);
    }

    private void LogWater(string message) => Logger.LogInfo(message);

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
        }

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

    private void ApplyShadowMode(bool rays)
    {
        QualitySettings.shadows = ShadowQuality.All;
        QualitySettings.shadowCascades = 1;
        QualitySettings.shadowProjection = ShadowProjection.StableFit;
        QualitySettings.shadowDistance = 512f;
        Shader.SetGlobalFloat(SunShadowRange, 512f);
        if (worldKeyLight == null)
            return;
        worldKeyLight.shadows = LightShadows.Soft;
        worldKeyLight.shadowCustomResolution = sunMapResolution.Value;
        worldKeyLight.renderMode = LightRenderMode.ForcePixel;
    }

    private static FieldInfo chunkUsesFar;
    private static MethodInfo chunkApplyMaterials;

    private void KeepDetailedChunks()
    {
        if (chunkUsesFar == null)
        {
            var type = typeof(ChunkLoader);
            chunkUsesFar = type.GetField("usingFarMaterials", BindingFlags.Instance | BindingFlags.NonPublic);
            chunkApplyMaterials = type.GetMethod("ApplyMaterials", BindingFlags.Instance | BindingFlags.NonPublic);
        }
        if (chunkUsesFar == null || chunkApplyMaterials == null)
            return;

        // The game swaps in a lighter material past 32 blocks. That edge is the circle.
        foreach (var chunk in FindObjectsByType<ChunkLoader>())
        {
            if (chunk == null || !(bool)chunkUsesFar.GetValue(chunk))
                continue;
            chunkUsesFar.SetValue(chunk, false);
            chunkApplyMaterials.Invoke(chunk, null);
        }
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
    }

    public void DlssMode(string value)
    {
        dlss.SetMode(value);
        Logger.LogInfo("DLSS: " + value);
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
        foreach (var entry in originals)
        {
            if (entry.Key != null && IsSwapped(entry.Key.shader))
                entry.Key.shader = entry.Value;
        }
        originals.Clear();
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
        directLights[0] = PackLight(torch, TorchRadius);
        var equipment = carriedLighting.Emitter;
        directLights[1] = PackLight(equipment, equipment != null ? equipment.range : 0f);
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

























