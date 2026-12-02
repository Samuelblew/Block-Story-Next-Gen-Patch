using UnityEngine;
using UnityEngine.Rendering;

// Ceu do mod: troca o shader da esfera do ceu do jogo (DayTimeManager.skyMaterial)
// pelo ceu atmosferico, esconde o plano de nuvens do jogo e desenha nuvens
// volumetricas na camera, guiadas pelo clima do jogo (WeatherController). Publica
// _BSCloudLayer/_BSCloudWind para a sombra das nuvens nos outros shaders.
// Realm (dimensao propria): fica tudo como o jogo.
internal sealed class SkySystem
{
    private static readonly int SkySunId = Shader.PropertyToID("_BSSkySun");
    private static readonly int SkyMoonId = Shader.PropertyToID("_BSSkyMoon");
    private static readonly int SkyStarsId = Shader.PropertyToID("_BSSkyStars");
    private static readonly int SkySpaceId = Shader.PropertyToID("_BSSkySpace");
    private static readonly int SkySpaceColorId = Shader.PropertyToID("_BSSkySpaceColor");
    private bool reportedSpace;
    private static readonly int LayerId = Shader.PropertyToID("_BSCloudLayer");
    private static readonly int WindId = Shader.PropertyToID("_BSCloudWind");
    private static readonly int InvViewProjId = Shader.PropertyToID("_BSCloudInvViewProj");
    private static readonly int CloudSunDirId = Shader.PropertyToID("_BSCloudSunDir");
    private static readonly int CloudSunId = Shader.PropertyToID("_BSCloudSun");
    private static readonly int CloudAmbientId = Shader.PropertyToID("_BSCloudAmbient");
    private static readonly int CloudFogId = Shader.PropertyToID("_BSCloudFog");
    private static readonly int ForwardId = Shader.PropertyToID("_BSCloudForward");
    private static readonly int FrameId = Shader.PropertyToID("_BSCloudFrame");
    private static readonly int ColorTexId = Shader.PropertyToID("_BSCloudColor");
    private static readonly int FrontTexId = Shader.PropertyToID("_BSCloudFront");

    private readonly Shader skyShader;
    private readonly Material cloudMaterial;
    private readonly System.Action<string> log;

    private Material gameSky;
    private Shader gameSkyShader;
    private Renderer[] gameCloudRenderers;
    private Camera camera;
    private CommandBuffer buffer;
    private RenderTexture cloudColor, cloudFront;
    private Vector2 windOffset;
    private float cloudTime;
    private float storm;
    private float coverage = 0.25f;
    private int frame;
    private bool reported;

    public float CloudBase { get; set; } = 150f;
    public float CloudThickness { get; set; } = 100f;
    public bool CloudsOn { get; set; } = true;
    public float SpaceSunElevation { get; set; } = 50f;

    // A spaceLight do jogo fica a pino. Inclinada, da luz nas paredes e sombra com
    // direcao. O jogo nunca gira essa luz; a rotacao original volta no Restore.
    private Light tiltedSpace;
    private Quaternion spaceOriginal;

    private void TiltSpaceSun(Light space)
    {
        if (space == null)
            return;
        if (tiltedSpace != space)
        {
            RestoreSpaceSun();
            tiltedSpace = space;
            spaceOriginal = space.transform.localRotation;
        }
        float elevation = Mathf.Clamp(SpaceSunElevation, 5f, 90f);
        space.transform.localRotation = elevation >= 89.9f ? spaceOriginal : Quaternion.Euler(elevation, 35f, 0f);
    }

    private void RestoreSpaceSun()
    {
        if (tiltedSpace != null)
            tiltedSpace.transform.localRotation = spaceOriginal;
        tiltedSpace = null;
    }

    public SkySystem(Shader sky, Shader clouds, System.Action<string> log)
    {
        skyShader = sky != null && sky.isSupported ? sky : null;
        cloudMaterial = clouds != null && clouds.isSupported ? new Material(clouds) { hideFlags = HideFlags.HideAndDontSave } : null;
        this.log = log;
        Camera.onPreRender += OnPreRender;
    }

    public bool Ready => skyShader != null;

    // sunColor/ambient: as mesmas cores com que o mod ilumina o terreno.
    public void Update(Camera target, Color sunColor, Color ambient)
    {
        var day = DayTimeManager.instance;
        if (day == null || skyShader == null || target == null)
        {
            Restore();
            return;
        }
        bool realm = RealmDimensionManager.IsInRealm;
        if (realm)
        {
            Restore();
            return;
        }

        // 1. Esfera do ceu.
        if (gameSky != day.skyMaterial)
        {
            RestoreSkyMaterial();
            gameSky = day.skyMaterial;
            if (gameSky != null)
            {
                gameSkyShader = gameSky.shader;
                gameSky.shader = skyShader;
                if (!reported)
                    log?.Invoke("Ceu do mod ativo (era " + (gameSkyShader != null ? gameSkyShader.name : "?") + ").");
            }
        }
        else if (gameSky != null && gameSky.shader != skyShader)
            gameSky.shader = skyShader;

        // Sol e lua como as luzes do jogo: sol em Euler(t*360-90), lua oposta.
        float time = day.time;
        Quaternion parent = day.sunLight != null && day.sunLight.transform.parent != null
            ? day.sunLight.transform.parent.rotation : Quaternion.identity;
        Vector3 sunDir = -(parent * Quaternion.Euler(time * 360f - 90f, 0f, 0f) * Vector3.forward);
        Vector3 moonDir = -sunDir;
        // Fase da lua: um ciclo a cada 8 dias do jogo (0.5 = cheia).
        float phase = Mathf.Repeat(time / 8f + 0.5f, 1f);
        Shader.SetGlobalVector(SkySunId, new Vector4(sunDir.x, sunDir.y, sunDir.z, 1f));
        Shader.SetGlobalVector(SkyMoonId, new Vector4(moonDir.x, moonDir.y, moonDir.z, phase));
        Shader.SetGlobalVector(SkyStarsId, new Vector4(-time * Mathf.PI * 2f, 1.15f, 1f, 0f));
        // Espaco: o sol de la e a spaceLight do jogo (fixa, sem ciclo de dia).
        Light space = day.spaceLight;
        TiltSpaceSun(space);
        if (space != null && space.isActiveAndEnabled && space.intensity > 0.001f)
        {
            Vector3 spaceDir = -space.transform.forward;
            Shader.SetGlobalVector(SkySpaceId, new Vector4(spaceDir.x, spaceDir.y, spaceDir.z, Mathf.Clamp01(space.intensity)));
            Shader.SetGlobalColor(SkySpaceColorId, space.color);
            if (!reportedSpace)
            {
                reportedSpace = true;
                log?.Invoke("Ceu do espaco: sol na direcao " + spaceDir.ToString("F2") + ", cor " + space.color + ".");
            }
        }
        else
            Shader.SetGlobalVector(SkySpaceId, Vector4.zero);

        // 2. Nuvens: clima do jogo.
        var weather = day.weather;
        float cloudiness = weather != null ? weather.finalCloudiness : 0.3f;
        float rain = 0f;
        if (day.cloudsMaterial != null && day.cloudsMaterial.HasProperty("_Alpha"))
            rain = day.cloudsMaterial.GetFloat("_Alpha");
        Vector3 wind = weather != null ? weather.wind : new Vector3(1f, 0f, 0.4f);
        float dt = Mathf.Min(Time.deltaTime, 0.1f);
        // Tempestade: chuva ou ceu muito nublado. Suavizada para nao saltar.
        // O jogo chove acima de weatherThreshold (0.65). Abaixo e tempo bom.
        float threshold = weather != null ? weather.weatherThreshold : 0.65f;
        float stormTarget = Mathf.Max(Mathf.Clamp01(rain), Mathf.InverseLerp(threshold, 1f, cloudiness));
        storm = Mathf.MoveTowards(storm, stormTarget, dt * 0.05f);
        // Tempo bom: cumulos espalhados (15-45% do ceu); tempestade: quase tudo coberto.
        float fair = Mathf.InverseLerp(0f, threshold, cloudiness);
        coverage = Mathf.MoveTowards(coverage, Mathf.Clamp01(Mathf.Lerp(0.2f, 0.5f, fair) + storm * 0.5f), dt * 0.05f);
        // Vento mais forte na chuva: as nuvens correm.
        windOffset += new Vector2(wind.x, wind.z) * (dt * (6f + storm * 14f)) + new Vector2(1.2f, 0.5f) * (dt * (1f + storm * 2f));
        cloudTime += dt;
        if (windOffset.sqrMagnitude > 1e10f)
            windOffset = Vector2.zero;
        // Nuvens aparecem quando o jogo mostraria as dele (fora do espaco e do Realm).
        bool visible = CloudsOn && cloudMaterial != null && day.CloudsVisible();
        // Na tempestade a base desce e as torres sobem (sem passar das ilhas do ceu).
        float baseY = CloudBase - storm * 25f;
        // Tempo bom: cumulos baixos (55% da espessura); tempestade: torres (170%).
        float topY = Mathf.Min(baseY + CloudThickness * Mathf.Lerp(0.7f, 1.7f, storm), 245f);
        Shader.SetGlobalVector(LayerId, new Vector4(baseY, Mathf.Max(topY, baseY + 20f), coverage, visible ? 1f : 0f));
        Shader.SetGlobalVector(WindId, new Vector4(windOffset.x, windOffset.y, cloudTime, storm));

        UpdatePrecipitation(weather, wind, dt, visible, ambient);
        HideGameClouds(day, visible);
        if (visible)
            Attach(target, sunDir, moonDir, sunColor, ambient);
        else
            Detach();
    }

    // Chuva e neve do mod (passe 2 do Clouds.shader) no lugar das particulas do
    // jogo. Quantidade e tipo seguem o WeatherController: chove quando isWeather,
    // intensidade pela umidade, neve onde o efeito de neve do jogo estiver ativo.
    private static readonly int PrecipId = Shader.PropertyToID("_BSPrecip");
    private static readonly int PrecipLightId = Shader.PropertyToID("_BSPrecipLight");
    private static readonly int PrecipWindId = Shader.PropertyToID("_BSPrecipWind");
    private float precipAmount, precipSnow, shelter, precipTime, nextShelter;
    private Renderer[] gamePrecip;
    public bool PrecipOn { get; set; } = true;

    private void UpdatePrecipitation(WeatherController weather, Vector3 wind, float dt, bool visible, Color ambient)
    {
        bool raining = weather != null && WeatherController.isWeather;
        bool snowing = raining && weather.snow != null && weather.snow.effect != null && weather.snow.effect.activeInHierarchy;
        // Chuva vale sempre que o jogo diz isWeather (o objeto de particulas do jogo nem
        // sempre fica ativo); so a areia do deserto fica com o jogo.
        bool desert = weather != null && weather.sand != null && weather.sand.effect != null && weather.sand.effect.activeInHierarchy && !snowing;
        bool wet = raining && !desert;
        float target = 0f;
        if (wet)
        {
            float t = Mathf.InverseLerp(weather.weatherThreshold, 1f, weather.finalHumidity);
            target = Mathf.Clamp01(0.25f + t * t * 0.75f);
        }
        precipAmount = Mathf.MoveTowards(precipAmount, target, dt * 0.25f);
        if ((target > 0f) != loggedRain)
        {
            loggedRain = target > 0f;
            log?.Invoke(loggedRain ? "Chuva do mod: " + (snowing ? "neve" : "chuva") + ", intensidade " + target.ToString("0.00") : "Chuva do mod: parou.");
        }
        precipSnow = Mathf.MoveTowards(precipSnow, snowing ? 1f : 0f, dt * 0.5f);
        if (weather != null && Time.unscaledTime >= nextShelter)
        {
            nextShelter = Time.unscaledTime + 0.25f;
            shelterTarget = Mathf.Clamp01(weather.ShelterCoverage());
        }
        shelter = Mathf.MoveTowards(shelter, shelterTarget, dt * 2f);
        if (target > 0f && Time.unscaledTime >= nextRainLog)
        {
            nextRainLog = Time.unscaledTime + 10f;
            log?.Invoke("Chuva do mod: quantidade " + precipAmount.ToString("0.00") + ", abrigo " + shelter.ToString("0.00") + ", neve " + precipSnow.ToString("0.00") + ", nuvens visiveis " + visible);
        }
        precipTime += dt;
        if (precipTime > 3600f)
            precipTime -= 3600f;
        bool ours = PrecipOn && visible && cloudMaterial != null && precipAmount > 0.001f;
        // Chao molhado: sobe em ~1 min de chuva, seca em ~4 min. Neve nao molha.
        float rainNow = precipAmount * (1f - precipSnow) * (visible ? 1f : 0f);
        wetness = rainNow > 0.05f ? Mathf.MoveTowards(wetness, 1f, dt / 60f * (0.4f + rainNow)) : Mathf.MoveTowards(wetness, 0f, dt / 240f);
        Shader.SetGlobalVector(WetnessId, new Vector4(wetness, precipTime, rainNow, 0f));
        Shader.SetGlobalVector(PrecipId, new Vector4(ours ? precipAmount : 0f, precipSnow, shelter, precipTime));
        Color glow = Color.Lerp(ambient * 1.6f, RenderSettings.fogColor, 0.5f);
        Shader.SetGlobalVector(PrecipLightId, glow);
        // Inclinacao leve (ate ~15 graus): chuva cai quase reta.
        Vector2 slant = new Vector2(wind.x, wind.z) * 0.35f;
        Shader.SetGlobalVector(PrecipWindId, new Vector4(slant.x, 0f, slant.y, 0f));
        // Particulas do jogo escondidas enquanto as nossas valem.
        if (weather != null && gamePrecip == null)
        {
            var list = new System.Collections.Generic.List<Renderer>();
            if (weather.rain != null && weather.rain.effect != null)
                list.AddRange(weather.rain.effect.GetComponentsInChildren<Renderer>(true));
            if (weather.snow != null && weather.snow.effect != null)
                list.AddRange(weather.snow.effect.GetComponentsInChildren<Renderer>(true));
            gamePrecip = list.ToArray();
        }
        if (gamePrecip != null)
            foreach (var r in gamePrecip)
                if (r != null)
                    r.enabled = !ours;
    }

    private float shelterTarget;

    // Diagnostico: particulas ativas perto da camera durante a chuva (para achar
    // efeitos do jogo que ainda desenham por cima da chuva do mod).
    private readonly System.Collections.Generic.HashSet<string> reportedParticles = new System.Collections.Generic.HashSet<string>();
    private void ReportNearParticles()
    {
        Camera cam = camera != null ? camera : Camera.main;
        if (cam == null)
            return;
        foreach (var r in Object.FindObjectsByType<ParticleSystemRenderer>(FindObjectsSortMode.None))
        {
            if (r == null || !r.enabled || !r.gameObject.activeInHierarchy)
                continue;
            var ps = r.GetComponent<ParticleSystem>();
            if (ps == null || ps.particleCount == 0)
                continue;
            if ((r.bounds.center - cam.transform.position).sqrMagnitude > 40f * 40f)
                continue;
            string path = r.transform.name;
            for (Transform t = r.transform.parent; t != null; t = t.parent)
                path = t.name + "/" + path;
            if (!reportedParticles.Add(path))
                continue;
            log?.Invoke("Particulas perto da camera: " + path + " (" + ps.particleCount + ", material " + (r.sharedMaterial != null ? r.sharedMaterial.name : "-") + ")");
        }
    }
    private float wetness;
    private bool loggedRain;
    private float nextRainLog;
    private static readonly int WetnessId = Shader.PropertyToID("_BSWetness");

    private void HideGameClouds(DayTimeManager day, bool hide)
    {
        if (day.clouds == null)
            return;
        if (gameCloudRenderers == null)
            gameCloudRenderers = day.clouds.GetComponentsInChildren<Renderer>(true);
        foreach (var r in gameCloudRenderers)
            if (r != null)
                r.enabled = !hide;
    }

    private void Attach(Camera target, Vector3 sunDir, Vector3 moonDir, Color sunColor, Color ambient)
    {
        if (camera != target)
        {
            Detach();
            camera = target;
            buffer = new CommandBuffer { name = "Block Story nuvens" };
            camera.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, buffer);
            camera.depthTextureMode |= DepthTextureMode.Depth;
        }
        int w = Mathf.Max(8, camera.pixelWidth / 2), h = Mathf.Max(8, camera.pixelHeight / 2);
        if (cloudColor == null || cloudColor.width != w || cloudColor.height != h)
        {
            Free();
            cloudColor = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf) { name = "Nuvens cor", filterMode = FilterMode.Bilinear };
            cloudFront = new RenderTexture(w, h, 0, RenderTextureFormat.RFloat) { name = "Nuvens frente", filterMode = FilterMode.Bilinear };
            cloudColor.Create();
            cloudFront.Create();
        }

        Vector3 lightDir = sunDir.y > -0.05f ? sunDir : moonDir;
        SetCameraRays(camera);
        cloudMaterial.SetVector(CloudSunDirId, lightDir);
        cloudMaterial.SetVector(CloudSunId, sunColor * 1.6f);
        // Luz do ceu nas nuvens: a do terreno e a cor da neblina (o horizonte claro).
        Color fogSky = RenderSettings.fogColor;
        cloudMaterial.SetVector(CloudAmbientId, Color.Lerp(ambient * 1.6f, fogSky, 0.5f));
        Color fog = RenderSettings.fogColor;
        cloudMaterial.SetVector(CloudFogId, new Vector4(fog.r, fog.g, fog.b, 5200f));
        // w: no DirectX o alvo intermediario da camera guarda a linha 0 no pe da tela.
        cloudMaterial.SetVector(FrameId, new Vector4(frame++ & 1023, w, h, SystemInfo.graphicsUVStartsAtTop ? 1f : 0f));

        buffer.Clear();
        var targets = new RenderTargetIdentifier[] { cloudColor, cloudFront };
        buffer.SetRenderTarget(targets, cloudColor.depthBuffer);
        buffer.DrawProcedural(Matrix4x4.identity, cloudMaterial, 0, MeshTopology.Triangles, 3);
        buffer.SetGlobalTexture(ColorTexId, cloudColor);
        buffer.SetGlobalTexture(FrontTexId, cloudFront);
        buffer.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
        buffer.DrawProcedural(Matrix4x4.identity, cloudMaterial, 1, MeshTopology.Triangles, 3);
        if (precipAmount > 0.001f && PrecipOn)
            buffer.DrawProcedural(Matrix4x4.identity, cloudMaterial, 2, MeshTopology.Triangles, 3);
        if (!reported)
        {
            reported = true;
            log?.Invoke("Nuvens volumetricas: base " + CloudBase + ", espessura " + CloudThickness + ", " + w + "x" + h + ".");
        }
    }

    // Direcao dos raios das nuvens com a camera exatamente como sera desenhada: no
    // LateUpdate a rotacao ainda podia mudar depois (nuvens presas a tela).
    private void SetCameraRays(Camera cam)
    {
        Matrix4x4 view = cam.worldToCameraMatrix;
        view.SetColumn(3, new Vector4(0, 0, 0, 1));
        Matrix4x4 proj = GL.GetGPUProjectionMatrix(cam.projectionMatrix, false);
        cloudMaterial.SetMatrix(InvViewProjId, (proj * view).inverse);
        cloudMaterial.SetVector(ForwardId, cam.transform.forward);
    }

    private void OnPreRender(Camera cam)
    {
        if (cam != null && cam == camera && cloudMaterial != null)
            SetCameraRays(cam);
    }

    private void Detach()
    {
        if (camera != null && buffer != null)
            camera.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, buffer);
        buffer?.Release();
        buffer = null;
        camera = null;
    }

    private void Free()
    {
        if (cloudColor != null) { cloudColor.Release(); Object.Destroy(cloudColor); }
        if (cloudFront != null) { cloudFront.Release(); Object.Destroy(cloudFront); }
        cloudColor = null;
        cloudFront = null;
    }

    private void RestoreSkyMaterial()
    {
        if (gameSky != null && gameSkyShader != null && gameSky.shader == skyShader)
            gameSky.shader = gameSkyShader;
        gameSky = null;
        gameSkyShader = null;
    }

    public void Restore()
    {
        RestoreSkyMaterial();
        RestoreSpaceSun();
        Shader.SetGlobalVector(SkySpaceId, Vector4.zero);
        if (gameCloudRenderers != null)
            foreach (var r in gameCloudRenderers)
                if (r != null)
                    r.enabled = true;
        gameCloudRenderers = null;
        if (gamePrecip != null)
            foreach (var r in gamePrecip)
                if (r != null)
                    r.enabled = true;
        gamePrecip = null;
        Shader.SetGlobalVector(PrecipId, Vector4.zero);
        Shader.SetGlobalVector(WetnessId, Vector4.zero);
        wetness = 0f;
        Detach();
        Free();
        Shader.SetGlobalVector(LayerId, Vector4.zero);
    }
}
