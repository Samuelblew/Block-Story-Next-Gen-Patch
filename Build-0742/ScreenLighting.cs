using UnityEngine;
using UnityEngine.Rendering;

// Passe de luz em espaco de tela, na camera do mundo, logo depois do depth prepass:
//  - modo raios: sombra do sol suave e luz indireta de 1 rebote, tracadas na cena
//    do MeshAccel (RtTrace.compute);
//  - modo raster: oclusao de ambiente e sombra de contato pela profundidade.
// Os dois passam pelo acumulo temporal e pelo filtro a-trous (ScreenLight.compute)
// e o resultado sai em _BSRtLight, que o terreno le pela posicao do proprio pixel.
public sealed class ScreenLighting : MonoBehaviour
{
    public enum Mode { Off = 0, Rays = 1, Raster = 2 }

    private static readonly int DepthTextureId = Shader.PropertyToID("_CameraDepthTexture");
    private static readonly int LightId = Shader.PropertyToID("_BSRtLight");
    private static readonly int PosId = Shader.PropertyToID("_BSRtPos");
    private static readonly int NrmId = Shader.PropertyToID("_BSRtNrm");
    private static readonly int ViewProjGlobalId = Shader.PropertyToID("_BSRtViewProj");
    private static readonly int CamPosGlobalId = Shader.PropertyToID("_BSRtCamPos");
    private static readonly int ParamsId = Shader.PropertyToID("_BSRtParams");
    private static readonly int SceneSkyId = Shader.PropertyToID("_BSSceneSky");
    private static readonly int SceneSunId = Shader.PropertyToID("_BSSceneSun");

    // Horizonte na cena de raios (HorizonLod) e seus parametros (ativo, inicio, alcance).
    public UnityEngine.Rendering.RayTracingAccelerationStructure FarAccel { get; set; }
    public Vector4 FarParams { get; set; }

    private ComputeShader screen;
    private ComputeShader trace;
    private int prepareKernel = -1, rasterKernel = -1, temporalKernel = -1, filterKernel = -1, traceKernel = -1;
    private Camera view;
    private CommandBuffer buffer;
    private bool attached;
    private int width, height;
    private int depthScale = 1;
    public int Resolution { get; set; } = 2;   // 1 cheia, 2 metade
    private readonly RenderTexture[] positions = new RenderTexture[2];
    private readonly RenderTexture[] normals = new RenderTexture[2];
    private readonly RenderTexture[] histories = new RenderTexture[2];
    private readonly RenderTexture[] lengths = new RenderTexture[2];
    private RenderTexture raw, filterA, filterB;
    private int parity;
    private int frame;
    private bool hasHistory;
    private Mode lastMode = Mode.Off;
    private Matrix4x4 previousViewProj;
    private Vector3 previousCamera;

    // Entrada vinda do TerrainRenderer a cada quadro.
    public Mode Wanted { get; set; }
    public MeshAccel Accel { get; set; }
    public Vector4 SunDirection { get; set; }
    public Color SunColor { get; set; }
    public Color Sky { get; set; }
    public float RayReach { get; set; } = 150f;
    public float LocalLight { get; set; } = 1f;
    public float AmbientOcclusion { get; set; } = 0.75f;
    public string Fault { get; private set; }

    public Mode Active { get; private set; }

    public bool SetShaders(ComputeShader screenShader, ComputeShader traceShader)
    {
        screen = screenShader;
        trace = traceShader;
        try
        {
            prepareKernel = screen.FindKernel("Prepare");
            rasterKernel = screen.FindKernel("Raster");
            temporalKernel = screen.FindKernel("Temporal");
            filterKernel = screen.FindKernel("Filter");
        }
        catch (System.Exception error)
        {
            Fault = "ScreenLight.compute: " + error.Message;
            screen = null;
            return false;
        }
        try
        {
            traceKernel = trace != null && SystemInfo.supportsInlineRayTracing ? trace.FindKernel("Trace") : -1;
        }
        catch (System.Exception error)
        {
            Fault = "RtTrace.compute: " + error.Message;
            traceKernel = -1;
        }
        return true;
    }

    public bool CanTrace => traceKernel >= 0;

    private void OnEnable()
    {
        view = GetComponent<Camera>();
        buffer = new CommandBuffer { name = "Block Story luz de tela" };
        Camera.onPreRender += Record;
    }

    private void OnDisable()
    {
        Camera.onPreRender -= Record;
        Detach();
        Release();
        buffer?.Release();
        buffer = null;
        Shader.SetGlobalVector(ParamsId, Vector4.zero);
    }

    // Antes do terreno opaco a textura de profundidade da camera ja existe.
    private const CameraEvent PassEvent = CameraEvent.BeforeForwardOpaque;

    // Formas de chegar na textura de profundidade da camera dentro do command
    // buffer. Se a leitura de volta mostra tudo vazio, tenta a proxima.
    private int depthSource;
    private int emptyProbes;
    private bool depthConfirmed;
    private static readonly string[] DepthSourceNames = { "textura de profundidade da camera", "global _CameraDepthTexture", "profundidade resolvida" };

    private RenderTargetIdentifier DepthSource()
    {
        switch (depthSource)
        {
            case 1: return new RenderTargetIdentifier(DepthTextureId);
            case 2: return new RenderTargetIdentifier(BuiltinRenderTextureType.ResolvedDepth);
            default: return new RenderTargetIdentifier(BuiltinRenderTextureType.Depth);
        }
    }

    private void Detach()
    {
        if (attached && view != null && buffer != null)
            view.RemoveCommandBuffer(PassEvent, buffer);
        attached = false;
    }

    private void Record(Camera camera)
    {
        if (camera != view || buffer == null || screen == null)
            return;
        Mode mode = Wanted;
        if (mode == Mode.Rays && (traceKernel < 0 || Accel == null || !Accel.ComputeReady))
            mode = Mode.Raster;
        Active = mode;
        buffer.Clear();
        if (mode == Mode.Off)
        {
            Shader.SetGlobalVector(ParamsId, Vector4.zero);
            hasHistory = false;
            return;
        }
        if (!attached)
        {
            view.AddCommandBuffer(PassEvent, buffer);
            attached = true;
        }
        view.depthTextureMode |= DepthTextureMode.Depth;

        // Meia resolucao: a luz indireta e a sombra suave nao precisam de 4K (o passe
        // em resolucao cheia custava ~19 ms). A profundidade e lida a cada 2 pixels.
        int scale = Mathf.Clamp(Resolution, 1, 4);
        int w = Mathf.Max(1, view.pixelWidth / scale);
        int h = Mathf.Max(1, view.pixelHeight / scale);
        depthScale = scale;
        if (w != width || h != height || raw == null)
            Allocate(w, h);
        if (mode != lastMode)
            hasHistory = false;
        lastMode = mode;

        int current = parity, previous = parity ^ 1;
        Vector3 camera3 = view.transform.position;
        Matrix4x4 projection = GL.GetGPUProjectionMatrix(view.projectionMatrix, true);
        Matrix4x4 viewRelative = view.worldToCameraMatrix * Matrix4x4.Translate(camera3);
        Matrix4x4 viewProj = projection * viewRelative;
        Matrix4x4 inverse = viewProj.inverse;
        frame++;

        var cmd = buffer;
        cmd.SetComputeMatrixParam(screen, "_InvViewProj", inverse);
        cmd.SetComputeMatrixParam(screen, "_ViewProj", viewProj);
        cmd.SetComputeMatrixParam(screen, "_PrevViewProj", hasHistory ? previousViewProj : viewProj);
        SetCommon(cmd, screen, camera3, w, h);
        if (mode == Mode.Rays)
        {
            cmd.SetComputeMatrixParam(trace, "_InvViewProj", inverse);
            cmd.SetComputeMatrixParam(trace, "_ViewProj", viewProj);
            SetCommon(cmd, trace, camera3, w, h);
        }
        int gx = (w + 7) / 8, gy = (h + 7) / 8;

        // 1. Posicao e normal pela profundidade.
        cmd.SetComputeTextureParam(screen, prepareKernel, "_Depth", DepthSource());
        cmd.SetComputeTextureParam(screen, prepareKernel, "_PosOut", positions[current]);
        cmd.SetComputeTextureParam(screen, prepareKernel, "_NrmOut", normals[current]);
        cmd.DispatchCompute(screen, prepareKernel, gx, gy, 1);

        // 2. Luz bruta (1 amostra por pixel).
        if (mode == Mode.Rays)
        {
            Accel.BindCompute(cmd, trace, traceKernel);
            cmd.SetComputeTextureParam(trace, traceKernel, "_Pos", positions[current]);
            cmd.SetComputeTextureParam(trace, traceKernel, "_Nrm", normals[current]);
            cmd.SetComputeTextureParam(trace, traceKernel, "_RawOut", raw);
            // Cache de rebotes: a luz ja filtrada do quadro anterior (filterA ainda
            // nao foi reescrito neste quadro) e as posicoes dele.
            cmd.SetComputeTextureParam(trace, traceKernel, "_PrevHistory", hasHistory ? (Texture)filterA : Texture2D.blackTexture);
            // (Antes era o proprio "raw", que este kernel escreve: leitura e escrita da
            // mesma textura no mesmo dispatch derruba o dispositivo D3D12.)
            cmd.SetComputeTextureParam(trace, traceKernel, "_PrevPos", positions[previous]);
            cmd.SetComputeMatrixParam(trace, "_PrevViewProj", hasHistory ? previousViewProj : viewProj);
            // Horizonte: sem estrutura propria, a da cena entra so para nao ficar
            // vazio (o shader nao a usa com o parametro desligado).
            bool far = FarAccel != null && FarParams.x > 0.5f;
            cmd.SetRayTracingAccelerationStructure(trace, traceKernel, "_BSFarAccel", far ? FarAccel : Accel.Scene);
            cmd.SetComputeVectorParam(trace, "_BSFarParams", far ? FarParams : Vector4.zero);
            cmd.DispatchCompute(trace, traceKernel, gx, gy, 1);
        }
        else
        {
            cmd.SetComputeTextureParam(screen, rasterKernel, "_Pos", positions[current]);
            cmd.SetComputeTextureParam(screen, rasterKernel, "_Nrm", normals[current]);
            cmd.SetComputeTextureParam(screen, rasterKernel, "_RawOut", raw);
            cmd.DispatchCompute(screen, rasterKernel, gx, gy, 1);
        }

        // 3. Acumulo temporal com reprojecao e rejeicao de oclusao.
        cmd.SetComputeTextureParam(screen, temporalKernel, "_Pos", positions[current]);
        cmd.SetComputeTextureParam(screen, temporalKernel, "_Nrm", normals[current]);
        cmd.SetComputeTextureParam(screen, temporalKernel, "_PrevPos", positions[previous]);
        cmd.SetComputeTextureParam(screen, temporalKernel, "_PrevNrm", normals[previous]);
        cmd.SetComputeTextureParam(screen, temporalKernel, "_Raw", raw);
        cmd.SetComputeTextureParam(screen, temporalKernel, "_PrevHistory", histories[previous]);
        cmd.SetComputeTextureParam(screen, temporalKernel, "_PrevLength", lengths[previous]);
        cmd.SetComputeTextureParam(screen, temporalKernel, "_HistoryOut", histories[current]);
        cmd.SetComputeTextureParam(screen, temporalKernel, "_LengthOut", lengths[current]);
        cmd.DispatchCompute(screen, temporalKernel, gx, gy, 1);

        // 4. Filtro a-trous em 3 passos (1, 2, 4 pixels), respeitando bordas.
        RenderTexture input = histories[current];
        RenderTexture output = filterA;
        int[] steps = { 1, 2, 4 };
        for (int s = 0; s < steps.Length; s++)
        {
            cmd.SetComputeVectorParam(screen, "_Tuning2", new Vector4(LocalLight, AmbientOcclusion, 1.25f, steps[s]));
            cmd.SetComputeTextureParam(screen, filterKernel, "_Pos", positions[current]);
            cmd.SetComputeTextureParam(screen, filterKernel, "_Nrm", normals[current]);
            cmd.SetComputeTextureParam(screen, filterKernel, "_Length", lengths[current]);
            cmd.SetComputeTextureParam(screen, filterKernel, "_FilterIn", input);
            cmd.SetComputeTextureParam(screen, filterKernel, "_FilterOut", output);
            cmd.DispatchCompute(screen, filterKernel, gx, gy, 1);
            input = output;
            output = output == filterA ? filterB : filterA;
        }
        cmd.SetGlobalTexture(LightId, input);
        cmd.SetGlobalTexture(PosId, positions[current]);
        cmd.SetGlobalTexture(NrmId, normals[current]);

        Shader.SetGlobalMatrix(ViewProjGlobalId, viewProj);
        Shader.SetGlobalVector(CamPosGlobalId, camera3);
        // Ceu e sol para os reflexos dos shaders (w = 1: valido).
        Shader.SetGlobalVector(SceneSkyId, new Vector4(Sky.r, Sky.g, Sky.b, 1f));
        Shader.SetGlobalVector(SceneSunId, new Vector4(SunColor.r, SunColor.g, SunColor.b, 1f));
        // y/z: faixa em que a luz de tela se mistura com a do raster (alcance dos raios).
        float fadeEnd = mode == Mode.Rays ? RayReach : 160f;
        Shader.SetGlobalVector(ParamsId, new Vector4((float)mode, fadeEnd * 0.8f, fadeEnd, DebugView));
        Probe(current, w, h);

        previousViewProj = viewProj;
        previousCamera = camera3;
        parity ^= 1;
        hasHistory = true;
    }

    // 0 normal; 1 validade; 2 luz do passe; 3 sombra do passe (F6).
    public int DebugView { get; set; }
    public System.Action<string> Report { get; set; }
    private float nextProbe;

    // Le de volta o pixel central (posicao e luz) para o log: mostra se o passe
    // esta rodando e se a profundidade foi lida.
    private void Probe(int current, int w, int h)
    {
        if (Report == null || Time.unscaledTime < nextProbe || !SystemInfo.supportsAsyncGPUReadback)
            return;
        nextProbe = Time.unscaledTime + (depthConfirmed ? 8f : 1.5f);
        int x = w / 2, y = h / 2;
        Mode mode = Active;
        RenderTexture position = positions[current];
        RenderTexture light = filterA;
        // Coluna inteira no meio da tela: se nenhum pixel tem profundidade, a
        // textura de profundidade nao chegou ao compute.
        AsyncGPUReadback.Request(position, 0, x, 1, 0, h, 0, 1, TextureFormat.RGBAFloat, column =>
        {
            if (column.hasError)
                return;
            var data = column.GetData<Vector4>();
            int filled = 0;
            for (int i = 0; i < data.Length; i++)
                if (data[i].w > 0f)
                    filled++;
            if (filled > 0)
            {
                if (!depthConfirmed)
                    Report("Luz de tela: profundidade lida pela " + DepthSourceNames[depthSource] + " (" + filled + "/" + data.Length + " pixels da coluna).");
                depthConfirmed = true;
                emptyProbes = 0;
                return;
            }
            if (depthConfirmed || ++emptyProbes < 3)
                return;
            emptyProbes = 0;
            Report("Luz de tela: a " + DepthSourceNames[depthSource] + " veio vazia; tentando " +
                   DepthSourceNames[(depthSource + 1) % DepthSourceNames.Length] + ".");
            depthSource = (depthSource + 1) % DepthSourceNames.Length;
            hasHistory = false;
        });
        AsyncGPUReadback.Request(position, 0, x, 1, y, 1, 0, 1, TextureFormat.RGBAFloat, p =>
        {
            if (p.hasError)
            {
                Report("Luz de tela: leitura da posicao falhou.");
                return;
            }
            Vector4 pos = p.GetData<Vector4>()[0];
            AsyncGPUReadback.Request(light, 0, x, 1, y, 1, 0, 1, TextureFormat.RGBAFloat, l =>
            {
                Vector4 value = l.hasError ? Vector4.zero : (Vector4)l.GetData<Vector4>()[0];
                Report("Luz de tela [" + mode + " " + w + "x" + h + "]: centro a " + pos.w.ToString("0.0") +
                       " blocos (rel " + ((Vector3)pos).ToString("0.0") + "), luz " + value.ToString("0.00") + ".");
            });
        });
    }

    private void SetCommon(CommandBuffer cmd, ComputeShader shader, Vector3 camera3, int w, int h)
    {
        bool reversed = SystemInfo.usesReversedZBuffer;
        cmd.SetComputeVectorParam(shader, "_CamPos", camera3);
        cmd.SetComputeVectorParam(shader, "_PrevCamPos", hasHistory ? previousCamera : camera3);
        cmd.SetComputeVectorParam(shader, "_CamForward", view.transform.forward);
        cmd.SetComputeVectorParam(shader, "_Size", new Vector4(w, h, 1f / w, 1f / h));
        cmd.SetComputeIntParam(shader, "_DepthScale", depthScale);
        cmd.SetComputeVectorParam(shader, "_Frame", new Vector4(frame & 0xFFFF, reversed ? 0f : 1f, 0.05f, hasHistory ? 0f : 1f));
        cmd.SetComputeVectorParam(shader, "_SunDir", SunDirection);
        cmd.SetComputeVectorParam(shader, "_SunColor", SunColor);
        cmd.SetComputeVectorParam(shader, "_Sky", Sky);
        // Alcance da luz indireta, da sombra, raio do disco do sol (rad), teto de vaga-lume.
        cmd.SetComputeVectorParam(shader, "_Tuning", new Vector4(48f, 128f, 0.035f, 6f));
        cmd.SetComputeVectorParam(shader, "_Tuning2", new Vector4(LocalLight, AmbientOcclusion, 1.25f, 1f));
    }

    private void Allocate(int w, int h)
    {
        Release();
        width = w;
        height = h;
        for (int i = 0; i < 2; i++)
        {
            positions[i] = Create(w, h, RenderTextureFormat.ARGBFloat, "posicao");
            normals[i] = Create(w, h, RenderTextureFormat.ARGBHalf, "normal");
            histories[i] = Create(w, h, RenderTextureFormat.ARGBHalf, "historico");
            lengths[i] = Create(w, h, RenderTextureFormat.RHalf, "comprimento");
        }
        raw = Create(w, h, RenderTextureFormat.ARGBHalf, "bruto");
        filterA = Create(w, h, RenderTextureFormat.ARGBHalf, "filtro A");
        filterB = Create(w, h, RenderTextureFormat.ARGBHalf, "filtro B");
        hasHistory = false;
    }

    private static RenderTexture Create(int w, int h, RenderTextureFormat format, string name)
    {
        var texture = new RenderTexture(w, h, 0, format, RenderTextureReadWrite.Linear)
        {
            name = "Luz de tela " + name,
            enableRandomWrite = true,
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp,
            hideFlags = HideFlags.HideAndDontSave
        };
        texture.Create();
        return texture;
    }

    private void Release()
    {
        for (int i = 0; i < 2; i++)
        {
            Free(ref positions[i]);
            Free(ref normals[i]);
            Free(ref histories[i]);
            Free(ref lengths[i]);
        }
        Free(ref raw);
        Free(ref filterA);
        Free(ref filterB);
        width = height = 0;
    }

    private static void Free(ref RenderTexture texture)
    {
        if (texture != null)
        {
            texture.Release();
            Destroy(texture);
        }
        texture = null;
    }
}
