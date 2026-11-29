using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

[BepInPlugin("blockstory.terrain.renderer", "Block Story Terrain Renderer", "0.2.4")]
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
    private TerrainBloom bloom;
    private ConfigEntry<float> indirectStrength;
    private readonly WorldEmitters worldEmitters = new WorldEmitters();
    private const float TorchRadius = 10f;
    private static readonly int TorchPosition = Shader.PropertyToID("_BSTestTorch");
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
            new ConfigDescription("Color bleeding em espaço de tela. Zero desliga o passe.",
                new AcceptableValueRange<float>(0f, 2f)));
        sunShadowDistance = Config.Bind("Sombras solares", "Alcance", 176f,
            new ConfigDescription("Distancia das sombras solares, em blocos.",
                new AcceptableValueRange<float>(48f, 224f)));
        if (sunShadowDistance.Value == 112f)
            sunShadowDistance.Value = 176f;
        sunMapResolution = Config.Bind("Sombras solares", "Resolucao", 4096,
            new ConfigDescription("Resolucao maxima do mapa de sombras do sol.",
                new AcceptableValueList<int>(2048, 4096)));
    }

    private void Update()
    {
        var keyboard = Keyboard.current;
        if (keyboard == null)
            return;
        if (keyboard.f10Key.wasPressedThisFrame)
        {
            if (enabledRenderer)
                Restore();
            else
                EnableRenderer();
        }

        if (keyboard.f7Key.wasPressedThisFrame || keyboard.f11Key.wasPressedThisFrame)
        {
            if (enabledRenderer)
                PlaceTorch();
            else
                ShowStatus("Ative o renderizador com F10 para posicionar a luz");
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
        QualitySettings.pixelLightCount = Mathf.Max(previousPixelLights, 7);
        QualitySettings.shadowDistance = sunShadowDistance.Value;
        QualitySettings.shadowProjection = ShadowProjection.StableFit;
        QualitySettings.shadowResolution = ShadowResolution.VeryHigh;
        QualitySettings.shadowCascades = 4;
        QualitySettings.shadowCascade4Split = new Vector3(0.075f, 0.22f, 0.50f);
        Shader.SetGlobalFloat(SunShadowRange, sunShadowDistance.Value);
        Logger.LogInfo($"Sombras solares: {sunShadowDistance.Value} blocos, quatro cascatas estaveis, mapa solicitado {sunMapResolution.Value}.");
        QualitySettings.shadows = ShadowQuality.All;
        enabledRenderer = true;
        ReplaceTerrainMaterials();
        ConfigureChunkShadows();
        nextScan = Time.unscaledTime + 0.5f;
        ShowStatus("F10: renderizador por pixel ativo");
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
                "UBuild/Earth_Transparent" => glass,
                "UBuild/Earth_Transparent_Far" => glass,
                _ => null
            };
            if (target == null || !target.isSupported)
                continue;
            originals.Add(material, material.shader);
            Vector2 scale = material.GetTextureScale("_MainTex");
            Vector2 offset = material.GetTextureOffset("_MainTex");
            material.shader = target;
            material.SetTextureScale("_MainTex", scale);
            material.SetTextureOffset("_MainTex", offset);
            Logger.LogInfo($"Atlas {material.name}: escala {scale}, deslocamento {offset}");
        }
    }

    private bool IsReplacement(Shader shader) =>
        shader != null && (shader == replacement || shader == leaves || shader == grass || shader == glass);

    private void LateUpdate()
    {
        if (!enabledRenderer)
            return;
        UpdateSkyLight();
        var manager = DayTimeManager.instance;
        Camera camera = manager != null && manager.isActiveAndEnabled ? Camera.main : null;
        UpdateBloom(camera);
        worldEmitters.Update(camera, message => Logger.LogInfo(message));
    }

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
            bloom.SetShader(bloomShader, indirectStrength.Value);
            Logger.LogInfo("Bloom ativo na camera: " + camera.name);
        }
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
        worldKeyLight.shadows = LightShadows.Soft;
        worldKeyLight.shadowCustomResolution = sunMapResolution.Value;
        worldKeyLight.renderMode = LightRenderMode.ForcePixel;

        Vector3 direction = -worldKeyLight.transform.forward;
        float fadeByElevation = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.005f, 0.13f, direction.y));
        float fadeByIntensity = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.001f, 0.16f, worldKeyLight.intensity));
        float strength = fadeByElevation * fadeByIntensity * (moonActive ? -1f : 1f);
        Shader.SetGlobalVector(SkyLight, new Vector4(direction.x, direction.y, direction.z, strength));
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
            GUI.Box(new Rect(20, Screen.height - 150, 370, 30), status);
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
            torch.range = 32f;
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
            if (entry.Key != null && IsReplacement(entry.Key.shader))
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
        RestoreSkyLight();
        worldEmitters.Clear();
        UpdateBloom(null);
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

    private void OnDisable() => Restore();

    private void OnDestroy()
    {
        if (bundle != null)
            bundle.Unload(true);
    }
}















