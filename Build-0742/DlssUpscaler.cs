using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

public sealed class DlssUpscaler
{
    public static DlssUpscaler Active { get; private set; }
    public bool FlipJitterY { get; set; }
    public bool FlipJitterX { get; set; }
    // F12: desliga o DLSS so durante a medicao, sem mexer no modo escolhido.
    public bool Bypass { get; set; }
    // F12: caminho do DLSS sem a reconstrucao (mundo em resolucao menor, ampliado simples).
    public bool SkipEvaluate { get; set; }
    // F12: sem o deslocamento de subpixel por quadro.
    public bool NoJitter { get; set; }
    // Modelo leve (CNN, preset E) no lugar do transformer (K): bem mais barato na GPU.
    public bool LightModel { get; set; }

    private ConfigEntry<string> mode;
    private Action<string> log;
    private Shader motionShader;
    private Material motionMaterial;
    private CommandBuffer motionBuffer;
    private RenderTexture motionTarget;
    private RenderTexture depthTarget;
    private Camera world;
    private Camera present;
    private RenderTexture color;
    private RenderTexture motion;
    private RenderTexture output;
    private RenderTexture display;
    // Copia propria da profundidade: o _CameraDepthTexture do Unity muda de textura.
    private RenderTexture depthCopy;
    // Enderecos nativos guardados ao criar as texturas. GetNativeTexturePtr espera a
    // thread de renderizacao: chamado a cada quadro, travava o processador (~17 ms).
    private IntPtr colorPtr, motionPtr, outputPtr, depthPtr;
    private static readonly int CameraDepth = Shader.PropertyToID("_CameraDepthTexture");
    private Matrix4x4 gpuClean = Matrix4x4.identity;
    private Matrix4x4 view = Matrix4x4.identity;
    private Matrix4x4 previousGpu = Matrix4x4.identity;
    private Matrix4x4 previousView = Matrix4x4.identity;
    private Matrix4x4 jitteredVp = Matrix4x4.identity;
    private Matrix4x4 previousJitteredVp = Matrix4x4.identity;
    private Matrix4x4 cleanVp = Matrix4x4.identity;
    private Matrix4x4 previousCleanVp = Matrix4x4.identity;
    private Vector3 previousPosition;
    private bool havePrevious;
    private Transform inGameContent;
    private float nextMenuScan;
    private bool menuWarned;
    private int reportedMode = -1;
    private int reportedW;
    private int reportedH;
    private bool started;
    private int nativeBytes;
    private BsFrame frame;
    private readonly byte[] messageBytes = new byte[512];
    private static readonly int InvVp = Shader.PropertyToID("_BSInvVP");
    private static readonly int PrevVp = Shader.PropertyToID("_BSPrevVP");
    private static readonly int MotionSize = Shader.PropertyToID("_BSMotionSize");
    private static readonly string[] Modes =
    {
        "Desligado", "Desempenho", "Equilibrado", "Qualidade", "Ultra desempenho", "Ultra qualidade", "DLAA"
    };

    public void Bind(ConfigEntry<string> mode, string directory, Action<string> log)
    {
        this.mode = mode;
        this.log = log;
        Active = this;
        try
        {
            // O Unity so entrega a interface D3D12 (UnityPluginLoad) a DLL que ele mesmo
            // carrega da pasta Plugins do jogo: a ponte e copiada para la antes do primeiro uso.
            string deployed = DlssNative.Deploy(directory, out string deployError);
            if (deployed == null)
            {
                Report("DLSS não instalou BsDlss.dll em Plugins: " + deployError);
                return;
            }
            nativeBytes = DlssNative.FrameBytes();
            int managed = Marshal.SizeOf<BsFrame>();
            if (nativeBytes != managed)
            {
                Report("DLSS recusou o quadro: nativo " + nativeBytes + ", gerenciado " + managed + ".");
                return;
            }
            frame.viewToClip = new float[16];
            frame.clipToView = new float[16];
            frame.clipToPrev = new float[16];
            frame.prevToClip = new float[16];
            frame.camPos = new float[3];
            frame.camUp = new float[3];
            frame.camRight = new float[3];
            frame.camFwd = new float[3];
            int code = DlssNative.Startup(directory);
            started = code == 0;
            Report(ReadMessage());
            Report(DlssNative.UnityReady() != 0
                ? "DLSS recebeu a interface D3D12 do Unity (" + deployed + ")."
                : "DLSS sem a interface D3D12 do Unity: o Unity não chamou UnityPluginLoad (" + deployed + ").");
        }
        catch (Exception error)
        {
            Report("DLSS não carregou: " + error.Message);
        }
    }

    public void SetShader(Shader shader)
    {
        motionShader = shader;
        if (motionMaterial != null)
            UnityEngine.Object.Destroy(motionMaterial);
        motionMaterial = shader != null ? new Material(shader) { hideFlags = HideFlags.HideAndDontSave } : null;
    }

    public void Tick(Camera camera)
    {
        if (Bypass || !started || mode == null || ModeIndex() == 0 || camera == null || motionMaterial == null)
        {
            Restore();
            return;
        }
        if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12)
        {
            Report("DLSS exige DirectX 12.");
            Restore();
            return;
        }
        world = camera;
        DlssNative.Pump();
        DlssNative.Status(out int nativeReady, out _, out _, out _);
        if (nativeReady == 0)
        {
            if (present != null)
                present.enabled = false;
            if (camera.targetTexture == color)
                camera.targetTexture = null;
            return;
        }
        var hook = camera.GetComponent<DlssWorldHook>();
        if (hook == null)
            camera.gameObject.AddComponent<DlssWorldHook>();
        EnsurePresent(camera);
        EnsureTargets(camera);
        camera.targetTexture = color;
    }

    public void Suspend() => Restore();

    public void SetMode(string value)
    {
        if (mode == null || string.IsNullOrEmpty(value))
            return;
        for (int i = 0; i < Modes.Length; i++)
        {
            if (Modes[i] == value)
            {
                mode.Value = value;
                havePrevious = false;
                return;
            }
        }
    }

    // Atalho (F5): proximo modo. Controle garantido, independente do menu.
    public string CycleMode()
    {
        if (mode == null)
            return null;
        int index = System.Array.IndexOf(Modes, mode.Value);
        string next = Modes[(index + 1 + Modes.Length) % Modes.Length];
        SetMode(next);
        return next;
    }

    public string CurrentMode => mode != null ? mode.Value : Modes[0];

    // Modo usado quando o jogador deixou o DLSS desligado (o modo Otimizado escolhe um).
    private string autoMode;
    public string AutoMode
    {
        get => autoMode;
        set
        {
            if (value == autoMode)
                return;
            autoMode = value;
            havePrevious = false;
        }
    }

    // Linha "Otimizado" (Desligado/Ligado) logo abaixo do DLSS nos graficos do jogo.
    private ConfigEntry<bool> optimized;
    private Action<bool> setOptimized;
    private readonly List<UIRadios> optimizedLists = new List<UIRadios>();
    private const string OptimizedRow = "Otimizado";

    public void BindOptimized(ConfigEntry<bool> entry, Action<bool> set)
    {
        optimized = entry;
        setOptimized = set;
    }

    private readonly List<UIRadios> menuLists = new List<UIRadios>();
    private static FieldInfo optionsField;
    private static FieldInfo checkboxField;
    private static FieldInfo optionValueField;

    // O evento de clique da lista DLSS nao chegava ao plugin (nenhuma sessao
    // escolheu modo). Le direto qual opcao esta marcada.
    private void PollMenu()
    {
        PollOptimized();
        if (mode == null)
            return;
        for (int l = menuLists.Count - 1; l >= 0; l--)
        {
            UIRadios list = menuLists[l];
            if (list == null)
            {
                menuLists.RemoveAt(l);
                continue;
            }
            if (!list.gameObject.activeInHierarchy)
                continue;
            optionsField = optionsField ?? typeof(UIRadios).GetField("options");
            if (!(optionsField?.GetValue(list) is IList options))
                continue;
            foreach (var option in options)
            {
                if (option == null)
                    continue;
                var type = option.GetType();
                checkboxField = checkboxField ?? type.GetField("checkbox");
                optionValueField = optionValueField ?? type.GetField("value");
                if (!(checkboxField?.GetValue(option) is UICheckbox box) || box == null || !box.isChecked)
                    continue;
                string chosen = optionValueField?.GetValue(option) as string;
                if (!string.IsNullOrEmpty(chosen) && chosen != mode.Value)
                {
                    SetMode(chosen);
                    Report("DLSS: " + chosen + " (escolhido no menu).");
                }
                break;
            }
        }
    }

    // Cada lista so muda a opcao quando a marcacao dela muda (clique). Se a opcao mudou
    // por fora (menu do mod), a lista e remarcada; antes a lista atrasada desfazia a troca.
    private readonly Dictionary<UIRadios, string> optimizedShown = new Dictionary<UIRadios, string>();

    private void PollOptimized()
    {
        if (optimized == null)
            return;
        string want = optimized.Value ? "on" : "off";
        for (int l = optimizedLists.Count - 1; l >= 0; l--)
        {
            UIRadios list = optimizedLists[l];
            if (list == null)
            {
                optimizedLists.RemoveAt(l);
                continue;
            }
            if (!list.gameObject.activeInHierarchy)
                continue;
            string chosen = Checked(list);
            if (chosen == null)
                continue;
            optimizedShown.TryGetValue(list, out string shown);
            if (shown != null && chosen != shown)
            {
                optimizedShown[list] = chosen;
                if (chosen != want)
                {
                    setOptimized?.Invoke(chosen == "on");
                    want = chosen;
                }
                continue;
            }
            if (chosen != want)
                Mark(list, want);
            optimizedShown[list] = want;
        }
    }

    private static string Checked(UIRadios list)
    {
        optionsField = optionsField ?? typeof(UIRadios).GetField("options");
        if (!(optionsField?.GetValue(list) is IList options))
            return null;
        foreach (var option in options)
        {
            if (option == null)
                continue;
            var type = option.GetType();
            checkboxField = checkboxField ?? type.GetField("checkbox");
            optionValueField = optionValueField ?? type.GetField("value");
            if (checkboxField?.GetValue(option) is UICheckbox box && box != null && box.isChecked)
                return optionValueField?.GetValue(option) as string;
        }
        return null;
    }

    private static void Mark(UIRadios list, string value)
    {
        optionsField = optionsField ?? typeof(UIRadios).GetField("options");
        if (!(optionsField?.GetValue(list) is IList options))
            return;
        foreach (var option in options)
        {
            if (option == null)
                continue;
            var type = option.GetType();
            checkboxField = checkboxField ?? type.GetField("checkbox");
            optionValueField = optionValueField ?? type.GetField("value");
            if (checkboxField?.GetValue(option) is UICheckbox box && box != null)
                box.isChecked = (optionValueField?.GetValue(option) as string) == value;
        }
    }

    public void InstallInGameMenu(GameObject receiver)
    {
        PollMenu();
        if (receiver == null)
            return;
        if (Time.unscaledTime < nextMenuScan)
            return;
        nextMenuScan = Time.unscaledTime + (inGameContent != null ? 1.5f : 0.5f);
        RemoveMisplaced();
        var pages = new List<Transform>();
        var playingPages = new List<Transform>();
        foreach (var content in ContentsUnderPauseMenu())
        {
            if (content == null || Listed(pages, content))
                continue;
            pages.Add(content);
            playingPages.Add(content);
        }
        foreach (var content in ContentsBySliderName())
        {
            if (content != null && !Listed(pages, content))
                pages.Add(content);
        }
        UIRadios template = null;
        for (int i = 0; i < pages.Count; i++)
        {
            var content = pages[i];
            bool playing = Listed(playingPages, content) || InLoadedWorld(content);
            if (HasDlss(content))
            {
                if (optimized != null && !HasChild(content, OptimizedRow))
                    InstallOptimized(content, receiver);
                if (playing)
                    inGameContent = content;
                continue;
            }
            if (template == null)
                template = FindRadioTemplate();
            if (template == null || template.prefab == null)
                break;
            if (!InstallInto(content, receiver))
                continue;
            if (optimized != null)
                InstallOptimized(content, receiver);
            if (playing)
            {
                inGameContent = content;
                Report("DLSS entrou nos gráficos do jogo, abaixo das qualidades.");
            }
            else
                Report("DLSS entrou nos gráficos do menu principal, abaixo das qualidades.");
        }
        if (inGameContent == null && !menuWarned && Time.unscaledTime > 12f && PauseMenuExists())
        {
            menuWarned = true;
            Report("DLSS ainda não encontrou a página de gráficos do jogo.");
        }
    }

    private bool InstallInto(Transform content, GameObject receiver)
    {
        UIRadios template = FindRadioTemplate();
        if (template == null || template.prefab == null)
            return false;
        var holder = new GameObject("DLSS holder");
        holder.SetActive(false);
        var cloneObject = UnityEngine.Object.Instantiate(template.gameObject, holder.transform);
        foreach (var preference in cloneObject.GetComponents<RadiosPreference>())
            UnityEngine.Object.DestroyImmediate(preference);
        var clone = cloneObject.GetComponent<UIRadios>();
        if (!FillOptions(clone))
        {
            UnityEngine.Object.Destroy(holder);
            return false;
        }
        clone.colums = 1;
        clone.functionName = "DlssMode";
        clone.eventReceiver = receiver;
        clone.value = mode != null ? mode.Value : Modes[0];
        cloneObject.name = "DLSS";
        menuLists.Add(clone);

        float gap = RowGap(content);
        float lowest = LowestChild(content);
        float x = 0f;
        foreach (Transform child in content)
        {
            if (child.name.StartsWith("Slider", System.StringComparison.Ordinal))
            {
                x = child.localPosition.x;
                break;
            }
        }
        var title = CloneTitle(content, holder.transform);
        cloneObject.transform.SetParent(content, false);
        cloneObject.transform.localPosition = new Vector3(x, lowest - gap * 2f, 0f);
        if (title != null)
        {
            title.name = "DLSS titulo";
            title.transform.SetParent(content, false);
            title.text = "DLSS";
            title.transform.localPosition = new Vector3(x, lowest - gap, 0f);
        }
        UnityEngine.Object.Destroy(holder);
        cloneObject.SetActive(true);
        if (title != null)
            title.gameObject.SetActive(true);
        var scroll = content.GetComponentInParent<UIDraggablePanel>();
        if (scroll != null)
            scroll.UpdateScrollbars(true);
        return true;
    }

    private static bool HasChild(Transform content, string name)
    {
        for (int i = 0; i < content.childCount; i++)
            if (content.GetChild(i).name == name)
                return true;
        return false;
    }

    // Mesma montagem da linha do DLSS (copia da lista de resolucao), uma linha abaixo dela.
    private bool InstallOptimized(Transform content, GameObject receiver)
    {
        UIRadios template = FindRadioTemplate();
        if (template == null || template.prefab == null)
            return false;
        var holder = new GameObject("Otimizado holder");
        holder.SetActive(false);
        var cloneObject = UnityEngine.Object.Instantiate(template.gameObject, holder.transform);
        foreach (var preference in cloneObject.GetComponents<RadiosPreference>())
            UnityEngine.Object.DestroyImmediate(preference);
        var clone = cloneObject.GetComponent<UIRadios>();
        var field = typeof(UIRadios).GetField("options");
        var options = (IList)field.GetValue(clone);
        if (options == null)
        {
            UnityEngine.Object.Destroy(holder);
            return false;
        }
        var optionType = field.FieldType.GetGenericArguments()[0];
        options.Clear();
        foreach (string v in new[] { "off", "on" })
        {
            var option = Activator.CreateInstance(optionType);
            optionType.GetField("name").SetValue(option, ModText.T(v));
            optionType.GetField("value").SetValue(option, v);
            optionType.GetField("translate").SetValue(option, false);
            options.Add(option);
        }
        clone.colums = 2;
        clone.functionName = "OptimizedMode";
        clone.eventReceiver = receiver;
        clone.value = optimized.Value ? "on" : "off";
        cloneObject.name = OptimizedRow;
        optimizedLists.Add(clone);

        float gap = RowGap(content);
        float lowest = LowestChild(content);
        float x = 0f;
        foreach (Transform child in content)
        {
            if (child.name.StartsWith("Slider", System.StringComparison.Ordinal))
            {
                x = child.localPosition.x;
                break;
            }
        }
        var title = CloneTitle(content, holder.transform);
        cloneObject.transform.SetParent(content, false);
        cloneObject.transform.localPosition = new Vector3(x, lowest - gap * 2f, 0f);
        if (title != null)
        {
            title.name = OptimizedRow + " titulo";
            title.transform.SetParent(content, false);
            title.text = ModText.T("optimized");
            title.transform.localPosition = new Vector3(x, lowest - gap, 0f);
        }
        UnityEngine.Object.Destroy(holder);
        cloneObject.SetActive(true);
        if (title != null)
            title.gameObject.SetActive(true);
        var scroll = content.GetComponentInParent<UIDraggablePanel>();
        if (scroll != null)
            scroll.UpdateScrollbars(true);
        Report("Otimizado entrou nos gráficos do jogo, abaixo do DLSS.");
        return true;
    }

    private static void RemoveMisplaced()
    {
        var doomed = new List<GameObject>();
        foreach (var radios in Resources.FindObjectsOfTypeAll<UIRadios>())
        {
            if (radios != null && (radios.gameObject.name == "DLSS" || radios.gameObject.name == OptimizedRow) && !BesideQualitySliders(radios.transform))
                doomed.Add(radios.gameObject);
        }
        foreach (var label in Resources.FindObjectsOfTypeAll<UILabel>())
        {
            if (label != null && (label.gameObject.name == "DLSS titulo" || label.gameObject.name == OptimizedRow + " titulo") && !BesideQualitySliders(label.transform))
                doomed.Add(label.gameObject);
        }
        for (int i = 0; i < doomed.Count; i++)
        {
            if (doomed[i] != null)
                UnityEngine.Object.DestroyImmediate(doomed[i]);
        }
    }

    private static bool BesideQualitySliders(Transform transform)
    {
        var parent = transform.parent;
        if (parent == null)
            return false;
        foreach (Transform sibling in parent)
        {
            if (IsQualitySlider(sibling.name))
                return true;
        }
        return false;
    }

    private static bool HasDlss(Transform content)
    {
        for (int i = 0; i < content.childCount; i++)
        {
            if (content.GetChild(i).name == "DLSS")
                return true;
        }
        return false;
    }

    private static bool Listed(List<Transform> pages, Transform content)
    {
        for (int i = 0; i < pages.Count; i++)
        {
            if (ReferenceEquals(pages[i], content))
                return true;
        }
        return false;
    }

    private static IEnumerable<Transform> ContentsUnderPauseMenu()
    {
        var inventoryType = Type.GetType("Inventory, Assembly-CSharp");
        if (inventoryType == null)
            yield break;
        var cameraField = inventoryType.GetField("settingsCamera", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        var buttonField = inventoryType.GetField("mainSettingsButton", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        foreach (var inventory in Resources.FindObjectsOfTypeAll(inventoryType))
        {
            if (inventory == null)
                continue;
            if (cameraField != null && cameraField.GetValue(inventory) is Camera camera && camera != null)
            {
                var content = SliderParentUnder(camera.transform);
                if (content != null)
                    yield return content;
            }
            if (buttonField != null && buttonField.GetValue(inventory) is GameObject button && button != null)
            {
                var content = SliderParentUnder(button.transform.root);
                if (content != null)
                    yield return content;
            }
            if (inventory is Component host)
            {
                var content = SliderParentUnder(host.transform.root);
                if (content != null)
                    yield return content;
            }
        }
    }

    private static bool InLoadedWorld(Transform content)
    {
        var inventoryType = Type.GetType("Inventory, Assembly-CSharp");
        if (inventoryType == null || content == null)
            return false;
        foreach (var inventory in Resources.FindObjectsOfTypeAll(inventoryType))
        {
            if (inventory is Component host && host.gameObject.scene.IsValid() && host.gameObject.scene == content.gameObject.scene)
                return true;
        }
        return false;
    }

    private static bool PauseMenuExists()
    {
        var inventoryType = Type.GetType("Inventory, Assembly-CSharp");
        if (inventoryType == null)
            return false;
        var found = Resources.FindObjectsOfTypeAll(inventoryType);
        return found != null && found.Length > 0;
    }

    private static bool IsQualitySlider(string name)
    {
        return name == "Slider - Terrain Quality" || name == "Slider Terrain Quality" ||
            name == "Slider - Sky Quality" || name == "Slider Sky Quality";
    }

    private static Transform SliderParentUnder(Transform root)
    {
        if (root == null)
            return null;
        foreach (var transform in root.GetComponentsInChildren<Transform>(true))
        {
            if (IsQualitySlider(transform.name))
                return transform.parent;
        }
        return null;
    }

    private static IEnumerable<Transform> ContentsBySliderName()
    {
        foreach (var transform in Resources.FindObjectsOfTypeAll<Transform>())
        {
            if (transform == null || !transform.gameObject.scene.IsValid() || transform.parent == null)
                continue;
            if (!IsQualitySlider(transform.name))
                continue;
            yield return transform.parent;
        }
    }

    private static UIRadios FindRadioTemplate()
    {
        UIRadios fallback = null;
        foreach (var radios in Resources.FindObjectsOfTypeAll<UIRadios>())
        {
            if (radios == null || radios.prefab == null || !radios.gameObject.scene.IsValid())
                continue;
            if (radios.gameObject.name == "DLSS" || radios.gameObject.name == OptimizedRow)
                continue;
            if (fallback == null)
                fallback = radios;
            if (radios.gameObject.name.IndexOf("Resolution", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return radios;
        }
        return fallback;
    }

    private bool FillOptions(UIRadios radios)
    {
        var optionsField = typeof(UIRadios).GetField("options");
        var options = (IList)optionsField.GetValue(radios);
        if (options == null)
            return false;
        var optionType = optionsField.FieldType.GetGenericArguments()[0];
        options.Clear();
        for (int i = 0; i < Modes.Length; i++)
        {
            var option = Activator.CreateInstance(optionType);
            optionType.GetField("name").SetValue(option, Modes[i]);
            optionType.GetField("value").SetValue(option, Modes[i]);
            optionType.GetField("translate").SetValue(option, false);
            options.Add(option);
        }
        return true;
    }

    private static UILabel CloneTitle(Transform content, Transform holder)
    {
        foreach (var label in content.GetComponentsInChildren<UILabel>(true))
        {
            if (label.text == null)
                continue;
            if (label.text.IndexOf("Qual", System.StringComparison.OrdinalIgnoreCase) < 0 &&
                label.text.IndexOf("Quality", System.StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            var copy = UnityEngine.Object.Instantiate(label.gameObject, holder);
            return copy.GetComponent<UILabel>();
        }
        return null;
    }

    private static float LowestChild(Transform content)
    {
        float lowest = 0f;
        bool found = false;
        foreach (Transform child in content)
        {
            if (!found || child.localPosition.y < lowest)
            {
                lowest = child.localPosition.y;
                found = true;
            }
        }
        return lowest;
    }

    private static float RowGap(Transform content)
    {
        float previous = 0f;
        bool started = false;
        float gap = 48f;
        foreach (Transform child in content)
        {
            float y = child.localPosition.y;
            if (started)
            {
                float distance = Mathf.Abs(y - previous);
                if (distance > 12f && distance < gap)
                    gap = distance;
            }
            previous = y;
            started = true;
        }
        return gap;
    }

    public void BeforeRender(Camera camera)
    {
        if (camera != world || color == null || motion == null || output == null || depthCopy == null || motionMaterial == null)
            return;
        camera.depthTextureMode |= DepthTextureMode.Depth;
        camera.ResetProjectionMatrix();
        Matrix4x4 clean = camera.projectionMatrix;
        gpuClean = GL.GetGPUProjectionMatrix(clean, true);
        view = camera.worldToCameraMatrix;
        int phase = Time.frameCount % 8 + 1;
        float jitterX = NoJitter ? 0f : Halton(phase, 2) - 0.5f;
        float jitterY = NoJitter ? 0f : Halton(phase, 3) - 0.5f;
        Matrix4x4 jittered = clean;
        jittered.m02 += jitterX * 2f / color.width;
        jittered.m12 += jitterY * 2f / color.height;
        camera.projectionMatrix = jittered;
        camera.nonJitteredProjectionMatrix = clean;
        camera.useJitteredProjectionMatrixForTransparentRendering = true;
        camera.targetTexture = color;
        Matrix4x4 gpuJitter = GL.GetGPUProjectionMatrix(jittered, true);
        jitteredVp = gpuJitter * view;
        cleanVp = gpuClean * view;
        if (!havePrevious)
        {
            previousGpu = gpuClean;
            previousView = view;
            previousJitteredVp = jitteredVp;
            previousCleanVp = cleanVp;
            previousPosition = camera.transform.position;
        }
        // Vetores de movimento sem jitter (padrao recomendado pela NVIDIA): so o
        // deslocamento informado ao DLSS depende do sinal do jitter.
        motionMaterial.SetMatrix(InvVp, cleanVp.inverse);
        motionMaterial.SetMatrix(PrevVp, previousCleanVp);
        motionMaterial.SetVector(MotionSize, new Vector4(color.width, color.height, jitterX, jitterY));
        EnsureMotion(camera);
        frame.jitterX = FlipJitterX ? -jitterX : jitterX;
        // O DLSS le o jitter em pixels da textura de entrada (y para baixo). No
        // DirectX a camera desenha numa textura com o y invertido: o mesmo jitter
        // da projecao aparece com o sinal trocado na textura (imagem tremendo).
        frame.jitterY = FlipJitterY ? -jitterY : jitterY;
        frame.reset = !havePrevious || (camera.transform.position - previousPosition).sqrMagnitude > 64f ? 1 : 0;
    }

    public void AfterRender(Camera camera)
    {
        if (camera != world)
            return;
        previousGpu = gpuClean;
        previousView = view;
        previousJitteredVp = jitteredVp;
        previousCleanVp = cleanVp;
        previousPosition = camera.transform.position;
        havePrevious = true;
        if (camera != null)
        {
            if (camera.targetTexture == color)
                camera.targetTexture = null;
            camera.ResetProjectionMatrix();
        }
    }

    public bool Composite(RenderTexture destination)
    {
        if (color == null || output == null || destination == null)
            return false;
        if (world != null && world.targetTexture == color)
            world.targetTexture = null;
        // O bloom ja roda sozinho na camera do mundo (OnRenderImage grava em color):
        // aplicar de novo aqui dobrava brilho, feixes e agua (cores estouradas).
        if (SkipEvaluate)
        {
            Graphics.Blit(color, destination);
            return true;
        }
        Sanitize();
        Publish();
        IntPtr callback = DlssNative.Event();
        if (callback != IntPtr.Zero)
            GL.IssuePluginEvent(callback, 1);
        // A saida do DLSS e escrita na lista de comandos do Unity antes deste Blit.
        Texture image = DlssNative.Shown() != 0 ? output : color;
        Graphics.Blit(image, destination);
        ReportGpuTime();
        return true;
    }

    private float nextGpuReport;

    // Quanto o DLSS custa na GPU (carimbos de tempo na lista de comandos).
    private void ReportGpuTime()
    {
        if (Time.unscaledTime < nextGpuReport)
            return;
        nextGpuReport = Time.unscaledTime + 15f;
        float ms = DlssNative.GpuMs();
        if (ms > 0f)
            Report("DLSS na GPU: " + ms.ToString("0.00") + " ms por quadro (" + (LightModel ? "modelo leve E" : "modelo K") +
                ", " + color.width + "x" + color.height + " para " + output.width + "x" + output.height + "); quadro " +
                (Time.smoothDeltaTime * 1000f).ToString("0.0") + " ms, VSync " + QualitySettings.vSyncCount +
                ", limite " + Application.targetFrameRate + ", jitter X" + (FlipJitterX ? "-" : "+") + " Y" + (FlipJitterY ? "-" : "+") + ".");
    }

    private ComputeShader sanitizer;
    private int sanitizeKernel = -1;
    private bool sanitizeReported;

    public void SetSanitizer(ComputeShader shader)
    {
        sanitizer = shader;
        try
        {
            sanitizeKernel = shader != null ? shader.FindKernel("Sanitize") : -1;
        }
        catch (Exception)
        {
            sanitizeKernel = -1;
            sanitizer = null;
        }
    }

    // Troca NaN/Inf por preto e limita o brilho antes do DLSS: um pixel invalido
    // contamina o historico do DLSS e a tela inteira fica preta.
    private void Sanitize()
    {
        if (sanitizer == null || sanitizeKernel < 0 || color == null || !color.enableRandomWrite)
            return;
        sanitizer.SetTexture(sanitizeKernel, "_Image", color);
        sanitizer.SetVector("_ImageSize", new Vector4(color.width, color.height, 0f, 0f));
        sanitizer.Dispatch(sanitizeKernel, (color.width + 7) / 8, (color.height + 7) / 8, 1);
        if (!sanitizeReported)
        {
            sanitizeReported = true;
            Report("DLSS: imagem saneada (NaN/Inf) antes da reconstrucao.");
        }
    }

    private void Publish()
    {
        frame.color = colorPtr;
        frame.depth = depthPtr;
        frame.depthIsTexture = 1;
        frame.motion = motionPtr;
        frame.output = outputPtr;
        frame.display = IntPtr.Zero;
        frame.renderW = color.width;
        frame.renderH = color.height;
        frame.outW = output.width;
        frame.outH = output.height;
        frame.mode = ModeIndex();
        frame.hdr = world != null && world.allowHDR ? 1 : 0;
        frame.motionJittered = 0;
        frame.preset = LightModel ? 1 : 0;
        frame.depthInverted = 1;
        frame.orthographic = world != null && world.orthographic ? 1 : 0;
        frame.nearPlane = world != null ? world.nearClipPlane : 0.05f;
        frame.farPlane = world != null ? world.farClipPlane : 500f;
        frame.fov = world != null ? world.fieldOfView * Mathf.Deg2Rad : 1f;
        frame.aspect = color.width / (float)color.height;
        Store(gpuClean, frame.viewToClip);
        Store(gpuClean.inverse, frame.clipToView);
        Matrix4x4 clipToPrev = previousGpu * previousView * view.inverse * gpuClean.inverse;
        Store(clipToPrev, frame.clipToPrev);
        Store(clipToPrev.inverse, frame.prevToClip);
        if (world != null)
        {
            Store(world.transform.position, frame.camPos);
            Store(world.transform.up, frame.camUp);
            Store(world.transform.right, frame.camRight);
            Store(world.transform.forward, frame.camFwd);
        }
        DlssNative.SetFrame(ref frame);
    }

    private void EnsurePresent(Camera camera)
    {
        if (present == null)
        {
            var host = new GameObject("Block Story DLSS");
            host.hideFlags = HideFlags.HideAndDontSave;
            present = host.AddComponent<Camera>();
            present.cullingMask = 0;
            present.clearFlags = CameraClearFlags.Nothing;
            present.allowHDR = true;
            present.allowMSAA = false;
            present.useOcclusionCulling = false;
            host.AddComponent<DlssPresent>();
        }
        float nextDepth = float.MaxValue;
        foreach (var candidate in Camera.allCameras)
        {
            if (candidate == null || candidate == camera || candidate == present)
                continue;
            if (candidate.depth > camera.depth && candidate.depth < nextDepth)
                nextDepth = candidate.depth;
        }
        present.depth = nextDepth < float.MaxValue
            ? camera.depth + (nextDepth - camera.depth) * 0.5f
            : camera.depth + 0.1f;
        present.allowHDR = camera.allowHDR;
        present.enabled = true;
    }

    private void EnsureTargets(Camera camera)
    {
        int outW = Math.Max(16, Screen.width);
        int outH = Math.Max(16, Screen.height);
        DlssNative.Status(out int nativeReady, out int recommendedW, out int recommendedH, out _);
        float scale = Scale(ModeIndex());
        int renderW = Math.Max(16, (int)(outW * scale));
        int renderH = Math.Max(16, (int)(outH * scale));
        if (nativeReady != 0 && recommendedW >= 16 && recommendedH >= 16 && outW > 0)
        {
            float recommendedScale = recommendedW / (float)outW;
            if (Math.Abs(recommendedScale - scale) <= 0.12f)
            {
                renderW = recommendedW;
                renderH = recommendedH;
            }
        }
        renderW &= ~1;
        renderH &= ~1;
        if (renderW < 16)
            renderW = 16;
        if (renderH < 16)
            renderH = 16;
        int modeIndex = ModeIndex();
        if (modeIndex != reportedMode || renderW != reportedW || renderH != reportedH)
        {
            reportedMode = modeIndex;
            reportedW = renderW;
            reportedH = renderH;
            Report("DLSS " + Modes[modeIndex] + ": o mundo é desenhado em " + renderW + "x" + renderH +
                " e ampliado para " + outW + "x" + outH + ".");
        }
        var format = camera.allowHDR && SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.DefaultHDR)
            ? RenderTextureFormat.DefaultHDR
            : RenderTextureFormat.Default;
        bool resized = color == null || color.width != renderW || color.height != renderH;
        // Escrita por compute: a imagem e saneada (NaN/Inf) antes do DLSS.
        bool changed = Replace(ref color, renderW, renderH, 24, format, sanitizer != null);
        changed |= Replace(ref motion, renderW, renderH, 0, RenderTextureFormat.RGHalf, false);
        changed |= Replace(ref output, outW, outH, 0, format, true);
        changed |= Replace(ref depthCopy, renderW, renderH, 0, RenderTextureFormat.RFloat, false);
        if (changed || colorPtr == IntPtr.Zero)
        {
            depthCopy.filterMode = FilterMode.Point;
            colorPtr = color.GetNativeTexturePtr();
            motionPtr = motion.GetNativeTexturePtr();
            outputPtr = output.GetNativeTexturePtr();
            depthPtr = depthCopy.GetNativeTexturePtr();
        }
        if (display != null)
        {
            display.Release();
            display = null;
        }
        if (resized)
            havePrevious = false;
        motion.filterMode = FilterMode.Point;
    }

    private static bool Replace(ref RenderTexture target, int width, int height, int depth, RenderTextureFormat format, bool randomWrite)
    {
        if (target != null && target.IsCreated() && target.width == width && target.height == height && target.format == format &&
            (!randomWrite || target.enableRandomWrite))
            return false;
        if (target != null)
            target.Release();
        target = new RenderTexture(width, height, depth, format)
        {
            hideFlags = HideFlags.HideAndDontSave,
            antiAliasing = 1,
            enableRandomWrite = randomWrite,
            useMipMap = false,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };
        target.Create();
        return true;
    }

    private void EnsureMotion(Camera camera)
    {
        if (motionBuffer != null && motionTarget == motion && depthTarget == depthCopy)
            return;
        if (motionBuffer != null)
            camera.RemoveCommandBuffer(CameraEvent.AfterEverything, motionBuffer);
        motionBuffer = new CommandBuffer { name = "Block Story DLSS motion" };
        motionBuffer.Blit(BuiltinRenderTextureType.CameraTarget, motion, motionMaterial);
        motionBuffer.Blit(new RenderTargetIdentifier(CameraDepth), depthCopy);
        camera.AddCommandBuffer(CameraEvent.AfterEverything, motionBuffer);
        motionTarget = motion;
        depthTarget = depthCopy;
    }

    private void Restore()
    {
        if (world != null)
        {
            if (motionBuffer != null)
                world.RemoveCommandBuffer(CameraEvent.AfterEverything, motionBuffer);
            if (world.targetTexture == color)
                world.targetTexture = null;
            world.ResetProjectionMatrix();
        }
        motionBuffer = null;
        motionTarget = null;
        if (present != null)
            present.enabled = false;
        havePrevious = false;
        world = null;
    }

    private void Report(string message)
    {
        if (!string.IsNullOrEmpty(message))
            log?.Invoke(message);
    }

    private string ReadMessage()
    {
        if (!started && messageBytes[0] == 0)
            return "DLSS não iniciou.";
        try
        {
            DlssNative.CopyMessage(messageBytes, messageBytes.Length);
            int length = Array.IndexOf(messageBytes, (byte)0);
            if (length < 0)
                length = messageBytes.Length;
            return Encoding.UTF8.GetString(messageBytes, 0, length);
        }
        catch (Exception)
        {
            return "DLSS sem mensagem.";
        }
    }

    private int ModeIndex()
    {
        string value = mode != null ? mode.Value : Modes[0];
        if (value == Modes[0] && !string.IsNullOrEmpty(autoMode))
            value = autoMode;
        for (int i = 0; i < Modes.Length; i++)
        {
            if (Modes[i] == value)
                return i;
        }
        return 0;
    }

    private static float Scale(int index)
    {
        switch (index)
        {
            case 1: return 0.5f;
            case 2: return 0.58f;
            case 3: return 0.67f;
            case 4: return 1f / 3f;
            case 5: return 0.77f;
            case 6: return 1f;
            default: return 1f;
        }
    }

    private static float Halton(int index, int baseValue)
    {
        float result = 0f;
        float fraction = 1f;
        while (index > 0)
        {
            fraction /= baseValue;
            result += fraction * (index % baseValue);
            index /= baseValue;
        }
        return result;
    }

    private static void Store(Matrix4x4 matrix, float[] dest)
    {
        for (int row = 0; row < 4; row++)
        {
            for (int col = 0; col < 4; col++)
                dest[row * 4 + col] = matrix[row, col];
        }
    }

    private static void Store(Vector3 value, float[] dest)
    {
        dest[0] = value.x;
        dest[1] = value.y;
        dest[2] = value.z;
    }
}

public sealed class DlssWorldHook : MonoBehaviour
{
    private void OnPreCull()
    {
        if (DlssUpscaler.Active != null)
            DlssUpscaler.Active.BeforeRender(GetComponent<Camera>());
    }

    private void OnPostRender()
    {
        if (DlssUpscaler.Active != null)
            DlssUpscaler.Active.AfterRender(GetComponent<Camera>());
    }
}

public sealed class DlssPresent : MonoBehaviour
{
    private void OnRenderImage(RenderTexture source, RenderTexture destination)
    {
        if (DlssUpscaler.Active == null || !DlssUpscaler.Active.Composite(destination))
            Graphics.Blit(source, destination);
    }
}

[StructLayout(LayoutKind.Sequential)]
public struct BsFrame
{
    public IntPtr color;
    public IntPtr depth;
    public IntPtr motion;
    public IntPtr output;
    public int renderW;
    public int renderH;
    public int outW;
    public int outH;
    public float jitterX;
    public float jitterY;
    public int reset;
    public int depthIsTexture;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public float[] viewToClip;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public float[] clipToView;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public float[] clipToPrev;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public float[] prevToClip;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public float[] camPos;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public float[] camUp;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public float[] camRight;
    [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public float[] camFwd;
    public float nearPlane;
    public float farPlane;
    public float fov;
    public float aspect;
    public int depthInverted;
    public int orthographic;
    public int mode;
    public int hdr;
    public int motionJittered;
    public int preset;
    public IntPtr display;
}

static class DlssNative
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string path);

    [DllImport("BsDlss", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BsDlss_FrameBytes();

    [DllImport("BsDlss", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int BsDlss_Startup(string directory);

    [DllImport("BsDlss", CallingConvention = CallingConvention.Cdecl)]
    private static extern void BsDlss_CopyMessage(byte[] buffer, int capacity);

    [DllImport("BsDlss", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BsDlss_Pump();

    [DllImport("BsDlss", CallingConvention = CallingConvention.Cdecl)]
    private static extern void BsDlss_Status(out int ready, out int width, out int height, out int result);

    [DllImport("BsDlss", CallingConvention = CallingConvention.Cdecl)]
    private static extern void BsDlss_SetFrame(ref BsFrame frame);

    [DllImport("BsDlss", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr BsDlss_Event();

    [DllImport("BsDlss", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BsDlss_Frames();

    [DllImport("BsDlss", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BsDlss_Shown();

    [DllImport("BsDlss", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BsDlss_UnityReady();

    [DllImport("BsDlss", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BsDlss_GpuMicros();

    // Tempo medio do DLSS na GPU, em milissegundos (0 sem medida).
    public static float GpuMs()
    {
        try { return BsDlss_GpuMicros() / 1000f; }
        catch (EntryPointNotFoundException) { return 0f; }
    }

    public static int UnityReady()
    {
        try { return BsDlss_UnityReady(); }
        catch (EntryPointNotFoundException) { return 0; }
    }

    // Copia a BsDlss.dll do mod para <jogo>_Data/Plugins/x86_64 (so se mudou). O Unity
    // carrega dali no primeiro DllImport e chama UnityPluginLoad. Devolve o caminho ou null.
    public static string Deploy(string directory, out string error)
    {
        error = null;
        string source = System.IO.Path.Combine(directory, "BsDlss.dll");
        string folder = System.IO.Path.Combine(UnityEngine.Application.dataPath, "Plugins", "x86_64");
        string target = System.IO.Path.Combine(folder, "BsDlss.dll");
        try
        {
            if (!System.IO.File.Exists(source))
            {
                error = "BsDlss.dll ausente na pasta do mod";
                return null;
            }
            System.IO.Directory.CreateDirectory(folder);
            bool same = System.IO.File.Exists(target) && SameBytes(source, target);
            if (!same)
                System.IO.File.Copy(source, target, true);
            return target;
        }
        catch (Exception e)
        {
            error = e.Message;
            return System.IO.File.Exists(target) ? target : null;
        }
    }

    private static bool SameBytes(string a, string b)
    {
        var x = System.IO.File.ReadAllBytes(a);
        var y = System.IO.File.ReadAllBytes(b);
        if (x.Length != y.Length)
            return false;
        for (int i = 0; i < x.Length; i++)
            if (x[i] != y[i])
                return false;
        return true;
    }

    public static int FrameBytes() => BsDlss_FrameBytes();

    public static int Startup(string directory) => BsDlss_Startup(directory);

    public static int Pump() => BsDlss_Pump();

    public static void CopyMessage(byte[] buffer, int capacity) => BsDlss_CopyMessage(buffer, capacity);

    public static void Status(out int ready, out int width, out int height, out int result) =>
        BsDlss_Status(out ready, out width, out height, out result);

    public static void SetFrame(ref BsFrame frame) => BsDlss_SetFrame(ref frame);

    public static IntPtr Event() => BsDlss_Event();

    public static int Frames() => BsDlss_Frames();

    public static int Shown() => BsDlss_Shown();
}
