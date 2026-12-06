#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d12.h>
#include <dxgi.h>
#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

#include "sl.h"
#include "sl_dlss.h"

#include "IUnityInterface.h"
#include "IUnityGraphics.h"
#include "IUnityGraphicsD3D12.h"

namespace
{
struct BsFrame
{
    void* color;
    void* depth;
    void* motion;
    void* output;
    int renderW, renderH, outW, outH;
    float jitterX, jitterY;
    int reset;
    int depthIsTexture;
    float viewToClip[16];
    float clipToView[16];
    float clipToPrev[16];
    float prevToClip[16];
    float camPos[3];
    float camUp[3];
    float camRight[3];
    float camFwd[3];
    float nearPlane, farPlane, fov, aspect;
    int depthInverted;
    int orthographic;
    int mode;
    int hdr;
    int motionJittered;
    int preset; // 0 = transformer (K), 1 = CNN leve (E)
    void* display;
};

using ExecuteFn = void(STDMETHODCALLTYPE*)(ID3D12CommandQueue*, UINT, ID3D12CommandList* const*);

HMODULE interposer = nullptr;
std::wstring pluginDir;
std::mutex logLock;
std::string lastMessage = "DLSS ainda não iniciou.";
int lastResult = -1;
std::atomic<int> ready{0};
std::atomic<int> frames{0};
std::atomic<int> shown{0};
std::atomic<int> recommendedW{0};
std::atomic<int> recommendedH{0};
std::atomic<int> recommendedMode{-1};
std::atomic<unsigned> sequence{0};
BsFrame published{};
bool haveFrame = false;

ID3D12CommandQueue* volatile hookedQueue = nullptr;
ExecuteFn originalExecute = nullptr;
void** queueVtable = nullptr;
bool hookInstalled = false;

ID3D12Device* gameDevice = nullptr;
ID3D12CommandAllocator* allocator = nullptr;
ID3D12GraphicsCommandList* commandList = nullptr;
ID3D12Fence* fence = nullptr;
HANDLE fenceEvent = nullptr;
UINT64 fenceValue = 0;
bool deviceReady = false;
int appliedMode = -1;
int appliedPreset = -1;

// Tempo do DLSS na GPU: carimbos antes e depois da avaliacao, lidos 4 quadros depois.
constexpr int kTimingRing = 4;
ID3D12QueryHeap* timingHeap = nullptr;
ID3D12Resource* timingReadback = nullptr;
UINT64 timingFrequency = 0;
int timingFrame = 0;
bool timingFailed = false;
std::atomic<int> gpuMicros{0};
double gpuAverage = 0.0;
int appliedOutW = 0;
int appliedOutH = 0;
int loggedEvaluate = -999;

// Caminho do Unity: o Unity carrega esta DLL (pasta Plugins do jogo) e entrega a
// interface D3D12. O DLSS grava na lista de comandos que o Unity esta montando, na
// ordem certa, e o Unity cuida do estado das texturas. Sem ela, nada e mostrado.
IUnityInterfaces* unityInterfaces = nullptr;
IUnityGraphics* unityGraphics = nullptr;
IUnityGraphicsD3D12v8* unityD3D = nullptr;
std::atomic<int> unityReady{0};
constexpr int kDlssEvent = 1;

void ConnectUnity()
{
    if (unityInterfaces == nullptr || unityGraphics == nullptr)
        return;
    if (unityGraphics->GetRenderer() != kUnityGfxRendererD3D12)
        return;
    unityD3D = unityInterfaces->Get<IUnityGraphicsD3D12v8>();
    if (unityD3D == nullptr)
        return;
    UnityD3D12PluginEventConfig config{};
    config.graphicsQueueAccess = kUnityD3D12GraphicsQueueAccess_DontCare;
    config.flags = kUnityD3D12EventConfigFlag_SyncWorkerThreads | kUnityD3D12EventConfigFlag_ModifiesCommandBuffersState;
    config.ensureActiveRenderTextureIsBound = false;
    unityD3D->ConfigureEvent(kDlssEvent, &config);
    unityReady.store(1);
}

void UNITY_INTERFACE_API OnGraphicsDeviceEvent(UnityGfxDeviceEventType type)
{
    if (type == kUnityGfxDeviceEventInitialize)
        ConnectUnity();
    else if (type == kUnityGfxDeviceEventShutdown)
    {
        unityReady.store(0);
        unityD3D = nullptr;
    }
}

using PInit = sl::Result (*)(const sl::Preferences&, uint64_t);
using PShutdown = sl::Result (*)();
using PSetDevice = sl::Result (*)(void*);
using PGetToken = sl::Result (*)(sl::FrameToken*&, const uint32_t*);
using PSetConstants = sl::Result (*)(const sl::Constants&, const sl::FrameToken&, const sl::ViewportHandle&);
using PSetTag = sl::Result (*)(const sl::FrameToken&, const sl::ViewportHandle&, const sl::ResourceTag*, uint32_t, sl::CommandBuffer*);
using PEvaluate = sl::Result (*)(sl::Feature, const sl::FrameToken&, const sl::BaseStructure**, uint32_t, sl::CommandBuffer*);
using PGetFeature = sl::Result (*)(sl::Feature, const char*, void*&);
using PSetOptions = sl::Result (*)(const sl::ViewportHandle&, const sl::DLSSOptions&);
using POptimal = sl::Result (*)(const sl::DLSSOptions&, sl::DLSSOptimalSettings&);

PInit pInit = nullptr;
PShutdown pShutdown = nullptr;
PSetDevice pSetDevice = nullptr;
PGetToken pGetToken = nullptr;
PSetConstants pSetConstants = nullptr;
PSetTag pSetTag = nullptr;
PEvaluate pEvaluate = nullptr;
PGetFeature pGetFeature = nullptr;
PSetOptions pSetOptions = nullptr;
POptimal pOptimal = nullptr;

void Remember(int code, const std::string& message, bool keepResult)
{
    std::lock_guard<std::mutex> guard(logLock);
    if (!keepResult)
        lastResult = code;
    lastMessage = message;
    if (pluginDir.empty())
        return;
    std::wstring path = pluginDir + L"\\dlss-plugin.log";
    FILE* file = nullptr;
    if (_wfopen_s(&file, path.c_str(), L"a") == 0 && file != nullptr)
    {
        fprintf(file, "%s\n", message.c_str());
        fclose(file);
    }
}

const char* ResultName(sl::Result result)
{
    switch (result)
    {
    case sl::Result::eOk: return "ok";
    case sl::Result::eErrorIO: return "arquivo do SDK ausente";
    case sl::Result::eErrorDriverOutOfDate: return "driver NVIDIA antigo";
    case sl::Result::eErrorOSOutOfDate: return "Windows antigo para o DLSS";
    case sl::Result::eErrorOSDisabledHWS: return "agendamento de GPU por hardware desligado";
    case sl::Result::eErrorDeviceNotCreated: return "dispositivo D3D12 ausente";
    case sl::Result::eErrorNoSupportedAdapterFound: return "placa sem DLSS";
    case sl::Result::eErrorAdapterNotSupported: return "placa não suportada";
    case sl::Result::eErrorNoPlugins: return "plugin do DLSS não encontrado";
    case sl::Result::eErrorNGXFailed: return "NGX recusou a inicialização";
    case sl::Result::eErrorFeatureNotSupported: return "DLSS indisponível neste dispositivo";
    case sl::Result::eErrorFeatureFailedToLoad: return "falha ao carregar o DLSS";
    case sl::Result::eErrorMissingProxy: return "interposer do Streamline ausente";
    case sl::Result::eErrorInvalidParameter: return "parâmetro recusado";
    case sl::Result::eErrorNotInitialized: return "Streamline sem inicializar";
    case sl::Result::eErrorFeatureMissingHooks: return "gancho do Streamline ausente";
    default: return "erro";
    }
}

void Note(sl::Result result, const char* step)
{
    char text[320];
    sprintf_s(text, "DLSS %s: %s (%d).", step, ResultName(result), (int)result);
    Remember((int)result, text, false);
}

void LoadMatrix(sl::float4x4& dest, const float* src)
{
    for (int row = 0; row < 4; ++row)
        dest.setRow(row, sl::float4(src[row * 4], src[row * 4 + 1], src[row * 4 + 2], src[row * 4 + 3]));
}

void Describe(sl::Resource& resource, sl::Extent& extent)
{
    auto* native = static_cast<ID3D12Resource*>(resource.native);
    if (native == nullptr)
        return;
    D3D12_RESOURCE_DESC desc = native->GetDesc();
    resource.width = (uint32_t)desc.Width;
    resource.height = desc.Height;
    resource.nativeFormat = (uint32_t)desc.Format;
    resource.mipLevels = desc.MipLevels == 0 ? 1u : desc.MipLevels;
    resource.arrayLayers = desc.DepthOrArraySize == 0 ? 1u : desc.DepthOrArraySize;
    extent.left = 0;
    extent.top = 0;
    extent.width = resource.width;
    extent.height = resource.height;
}

void Transition(ID3D12Resource* resource, D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after)
{
    if (resource == nullptr || before == after)
        return;
    D3D12_RESOURCE_BARRIER barrier = {};
    barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    barrier.Transition.pResource = resource;
    barrier.Transition.StateBefore = before;
    barrier.Transition.StateAfter = after;
    barrier.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    commandList->ResourceBarrier(1, &barrier);
}

bool CopyUpscale(void* sourcePointer, void* destinationPointer)
{
    auto* source = static_cast<ID3D12Resource*>(sourcePointer);
    auto* destination = static_cast<ID3D12Resource*>(destinationPointer);
    if (source == nullptr || destination == nullptr || commandList == nullptr)
        return false;
    Transition(source, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE);
    Transition(destination, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST);
    commandList->CopyResource(destination, source);
    Transition(source, D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    Transition(destination, D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_COMMON);
    return true;
}

void STDMETHODCALLTYPE HookExecute(ID3D12CommandQueue* queue, UINT count, ID3D12CommandList* const* lists)
{
    if (queue != nullptr && queue->GetDesc().Type == D3D12_COMMAND_LIST_TYPE_DIRECT)
    {
        auto* previous = (ID3D12CommandQueue*)InterlockedExchangePointer((void**)&hookedQueue, queue);
        if (previous != queue)
        {
            queue->AddRef();
            if (previous != nullptr)
                previous->Release();
        }
    }
    originalExecute(queue, count, lists);
}

bool InstallHook()
{
    ID3D12Device* device = nullptr;
    if (FAILED(D3D12CreateDevice(nullptr, D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device))))
    {
        Remember(-1, "DLSS não criou um dispositivo auxiliar para achar a fila do jogo.", false);
        return false;
    }
    D3D12_COMMAND_QUEUE_DESC desc = {};
    desc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    ID3D12CommandQueue* queue = nullptr;
    HRESULT created = device->CreateCommandQueue(&desc, IID_PPV_ARGS(&queue));
    device->Release();
    if (FAILED(created))
    {
        Remember(-1, "DLSS não criou a fila auxiliar.", false);
        return false;
    }
    queueVtable = *reinterpret_cast<void***>(queue);
    originalExecute = (ExecuteFn)queueVtable[10];
    DWORD old = 0;
    if (!VirtualProtect(&queueVtable[10], sizeof(void*), PAGE_READWRITE, &old))
    {
        queue->Release();
        Remember(-1, "DLSS não conseguiu escrever na tabela da fila.", false);
        return false;
    }
    queueVtable[10] = (void*)&HookExecute;
    VirtualProtect(&queueVtable[10], sizeof(void*), old, &old);
    queue->Release();
    hookInstalled = true;
    return true;
}

void RemoveHook()
{
    if (!hookInstalled || queueVtable == nullptr || originalExecute == nullptr)
        return;
    DWORD old = 0;
    if (VirtualProtect(&queueVtable[10], sizeof(void*), PAGE_READWRITE, &old))
    {
        queueVtable[10] = (void*)originalExecute;
        VirtualProtect(&queueVtable[10], sizeof(void*), old, &old);
    }
    hookInstalled = false;
}

bool EnsureDevice()
{
    if (deviceReady)
        return true;
    if (unityReady.load() && unityD3D != nullptr && pSetDevice != nullptr && pGetFeature != nullptr)
    {
        ID3D12Device* device = unityD3D->GetDevice();
        if (device == nullptr)
            return false;
        sl::Result set = pSetDevice(device);
        if (set != sl::Result::eOk)
        {
            Note(set, "recusou o dispositivo do jogo");
            return false;
        }
        void* options = nullptr;
        void* optimal = nullptr;
        sl::Result optionsResult = pGetFeature(sl::kFeatureDLSS, "slDLSSSetOptions", options);
        sl::Result optimalResult = pGetFeature(sl::kFeatureDLSS, "slDLSSGetOptimalSettings", optimal);
        if (optionsResult != sl::Result::eOk || optimalResult != sl::Result::eOk || options == nullptr || optimal == nullptr)
        {
            Note(optionsResult != sl::Result::eOk ? optionsResult : optimalResult, "não exportou as funções");
            return false;
        }
        device->AddRef();
        gameDevice = device;
        pSetOptions = (PSetOptions)options;
        pOptimal = (POptimal)optimal;
        deviceReady = true;
        ready.store(1);
        Remember(0, "DLSS ligado ao Direct3D 12 do Unity (grava na lista de comandos do jogo).", false);
        return true;
    }
    // Sem a interface do Unity o DLSS nao tem como gravar na ordem certa: nao liga.
    static bool warned = false;
    if (!warned && pSetDevice != nullptr)
    {
        warned = true;
        Remember(-1, "DLSS sem a interface do Unity: a BsDlss.dll precisa estar em Block Story_Data/Plugins/x86_64.", false);
    }
    return false;
    if (!hookInstalled && !InstallHook())
        return false;
    auto* queue = (ID3D12CommandQueue*)hookedQueue;
    if (queue == nullptr || pSetDevice == nullptr || pGetFeature == nullptr)
    {
        if (hookInstalled && queue == nullptr)
        {
            static bool noted = false;
            if (!noted)
            {
                noted = true;
                Remember(0, "DLSS espera a fila de comandos do jogo.", true);
            }
        }
        return false;
    }
    ID3D12Device* device = nullptr;
    if (FAILED(queue->GetDevice(IID_PPV_ARGS(&device))) || device == nullptr)
    {
        Remember(-1, "DLSS achou a fila, mas não o dispositivo do jogo.", false);
        return false;
    }
    sl::Result set = pSetDevice(device);
    if (set != sl::Result::eOk)
    {
        device->Release();
        Note(set, "recusou o dispositivo do jogo");
        return false;
    }
    void* options = nullptr;
    void* optimal = nullptr;
    sl::Result optionsResult = pGetFeature(sl::kFeatureDLSS, "slDLSSSetOptions", options);
    sl::Result optimalResult = pGetFeature(sl::kFeatureDLSS, "slDLSSGetOptimalSettings", optimal);
    if (optionsResult != sl::Result::eOk || optimalResult != sl::Result::eOk || options == nullptr || optimal == nullptr)
    {
        device->Release();
        Note(optionsResult != sl::Result::eOk ? optionsResult : optimalResult, "não exportou as funções");
        return false;
    }
    if (FAILED(device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&allocator))) ||
        FAILED(device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocator, nullptr, IID_PPV_ARGS(&commandList))) ||
        FAILED(device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence))))
    {
        device->Release();
        Remember(-1, "DLSS não alocou a lista de comandos na fila do jogo.", false);
        return false;
    }
    commandList->Close();
    fenceEvent = CreateEvent(nullptr, FALSE, FALSE, nullptr);
    gameDevice = device;
    pSetOptions = (PSetOptions)options;
    pOptimal = (POptimal)optimal;
    deviceReady = true;
    ready.store(1);
    Remember(0, "DLSS ligado ao dispositivo Direct3D 12 do jogo.", false);
    return true;
}

void WaitFence()
{
    if (fence == nullptr || fenceValue == 0)
        return;
    if (fence->GetCompletedValue() >= fenceValue)
        return;
    fence->SetEventOnCompletion(fenceValue, fenceEvent);
    WaitForSingleObject(fenceEvent, 1000);
}

void PublishOptimal(int mode, int outW, int outH, int hdr)
{
    if (pOptimal == nullptr || mode <= 0 || outW < 16 || outH < 16)
        return;
    if (mode != recommendedMode.load())
    {
        recommendedW.store(0);
        recommendedH.store(0);
        recommendedMode.store(mode);
    }
    sl::DLSSOptions options{};
    options.mode = (sl::DLSSMode)mode;
    options.outputWidth = (uint32_t)outW;
    options.outputHeight = (uint32_t)outH;
    options.colorBuffersHDR = hdr ? sl::Boolean::eTrue : sl::Boolean::eFalse;
    options.useAutoExposure = sl::Boolean::eTrue;
    sl::DLSSOptimalSettings settings{};
    if (pOptimal(options, settings) == sl::Result::eOk && settings.optimalRenderWidth > 0 && settings.optimalRenderHeight > 0)
    {
        recommendedW.store((int)settings.optimalRenderWidth);
        recommendedH.store((int)settings.optimalRenderHeight);
    }
}
}

extern "C" __declspec(dllexport) int BsDlss_FrameBytes()
{
    return (int)sizeof(BsFrame);
}

extern "C" __declspec(dllexport) int BsDlss_Startup(const wchar_t* directory)
{
    if (directory == nullptr || directory[0] == 0)
    {
        Remember(-1, "DLSS sem pasta de plugins.", false);
        return -1;
    }
    pluginDir = directory;
    std::wstring interposerPath = pluginDir + L"\\sl.interposer.dll";
    interposer = LoadLibraryW(interposerPath.c_str());
    if (interposer == nullptr)
    {
        Remember(-1, "DLSS não carregou sl.interposer.dll da pasta do mod.", false);
        return -1;
    }
    pInit = (PInit)GetProcAddress(interposer, "slInit");
    pShutdown = (PShutdown)GetProcAddress(interposer, "slShutdown");
    pSetDevice = (PSetDevice)GetProcAddress(interposer, "slSetD3DDevice");
    pGetToken = (PGetToken)GetProcAddress(interposer, "slGetNewFrameToken");
    pSetConstants = (PSetConstants)GetProcAddress(interposer, "slSetConstants");
    pSetTag = (PSetTag)GetProcAddress(interposer, "slSetTagForFrame");
    pEvaluate = (PEvaluate)GetProcAddress(interposer, "slEvaluateFeature");
    pGetFeature = (PGetFeature)GetProcAddress(interposer, "slGetFeatureFunction");
    if (pInit == nullptr || pSetDevice == nullptr || pGetToken == nullptr || pSetConstants == nullptr ||
        pSetTag == nullptr || pEvaluate == nullptr || pGetFeature == nullptr)
    {
        Remember(-1, "DLSS não encontrou as funções do Streamline.", false);
        return -1;
    }

    static sl::Feature features[] = { sl::kFeatureDLSS };
    static wchar_t pathBuffer[1024];
    static const wchar_t* paths[] = { pathBuffer };
    wcsncpy_s(pathBuffer, pluginDir.c_str(), _TRUNCATE);
    sl::Preferences preferences{};
    preferences.pathsToPlugins = paths;
    preferences.numPathsToPlugins = 1;
    preferences.pathToLogsAndData = pathBuffer;
    preferences.featuresToLoad = features;
    preferences.numFeaturesToLoad = 1;
    preferences.engine = sl::EngineType::eUnity;
    preferences.engineVersion = "6000.5.6f1";
    preferences.projectId = "a0f57b54-1daf-4934-90ae-c4035c19df04";
    preferences.renderAPI = sl::RenderAPI::eD3D12;
    preferences.flags = sl::PreferenceFlags::eUseManualHooking | sl::PreferenceFlags::eUseFrameBasedResourceTagging;
    preferences.logLevel = sl::LogLevel::eDefault;
    preferences.logMessageCallback = [](sl::LogType, const char* msg)
    {
        if (msg != nullptr)
            Remember(0, std::string("Streamline: ") + msg, true);
    };
    sl::Result init = pInit(preferences, sl::kSDKVersion);
    if (init != sl::Result::eOk)
    {
        Note(init, "não iniciou");
        return (int)init;
    }
    Remember(0, "DLSS carregou o Streamline. A fila do jogo entra quando um modo é escolhido.", false);
    return 0;
}

extern "C" __declspec(dllexport) void BsDlss_CopyMessage(char* buffer, int capacity)
{
    if (buffer == nullptr || capacity <= 0)
        return;
    std::lock_guard<std::mutex> guard(logLock);
    strncpy_s(buffer, (size_t)capacity, lastMessage.c_str(), _TRUNCATE);
}

extern "C" __declspec(dllexport) int BsDlss_Pump()
{
    return EnsureDevice() ? 1 : 0;
}

extern "C" __declspec(dllexport) void BsDlss_Status(int* outReady, int* outW, int* outH, int* outResult)
{
    if (outReady) *outReady = ready.load();
    if (outW) *outW = recommendedW.load();
    if (outH) *outH = recommendedH.load();
    if (outResult) *outResult = lastResult;
}

extern "C" __declspec(dllexport) int BsDlss_Frames()
{
    return frames.load();
}

extern "C" __declspec(dllexport) int BsDlss_Shown()
{
    return shown.load();
}

extern "C" __declspec(dllexport) void BsDlss_SetFrame(const BsFrame* frame)
{
    if (frame == nullptr)
        return;
    sequence.fetch_add(1);
    published = *frame;
    haveFrame = true;
    sequence.fetch_add(1);
}

extern "C" __declspec(dllexport) void UNITY_INTERFACE_API UnityPluginLoad(IUnityInterfaces* interfaces)
{
    unityInterfaces = interfaces;
    unityGraphics = interfaces != nullptr ? interfaces->Get<IUnityGraphics>() : nullptr;
    if (unityGraphics == nullptr)
        return;
    unityGraphics->RegisterDeviceEventCallback(OnGraphicsDeviceEvent);
    // O dispositivo ja existe quando o plugin carrega no meio do jogo.
    OnGraphicsDeviceEvent(kUnityGfxDeviceEventInitialize);
}

extern "C" __declspec(dllexport) void UNITY_INTERFACE_API UnityPluginUnload()
{
    if (unityGraphics != nullptr)
        unityGraphics->UnregisterDeviceEventCallback(OnGraphicsDeviceEvent);
    unityReady.store(0);
    unityD3D = nullptr;
}

bool EnsureTiming(ID3D12Device* device)
{
    if (timingHeap != nullptr)
        return true;
    if (timingFailed || device == nullptr || unityD3D == nullptr)
        return false;
    timingFailed = true;
    // A frequencia do relogio e a mesma em qualquer fila direta da placa: uma fila
    // propria so para ler o valor (a fila do Unity nao e acessivel neste evento).
    D3D12_COMMAND_QUEUE_DESC queueDesc{};
    queueDesc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    ID3D12CommandQueue* queue = nullptr;
    if (FAILED(device->CreateCommandQueue(&queueDesc, IID_PPV_ARGS(&queue))) || queue == nullptr)
        return false;
    HRESULT frequencyResult = queue->GetTimestampFrequency(&timingFrequency);
    queue->Release();
    if (FAILED(frequencyResult) || timingFrequency == 0)
        return false;
    D3D12_QUERY_HEAP_DESC heapDesc{};
    heapDesc.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP;
    heapDesc.Count = kTimingRing * 2;
    if (FAILED(device->CreateQueryHeap(&heapDesc, IID_PPV_ARGS(&timingHeap))))
        return false;
    D3D12_HEAP_PROPERTIES heap{};
    heap.Type = D3D12_HEAP_TYPE_READBACK;
    D3D12_RESOURCE_DESC desc{};
    desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    desc.Width = sizeof(UINT64) * kTimingRing * 2;
    desc.Height = 1;
    desc.DepthOrArraySize = 1;
    desc.MipLevels = 1;
    desc.SampleDesc.Count = 1;
    desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    if (FAILED(device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COPY_DEST,
        nullptr, IID_PPV_ARGS(&timingReadback))))
    {
        timingHeap->Release();
        timingHeap = nullptr;
        return false;
    }
    timingFailed = false;
    return true;
}

// Le o par de carimbos gravado kTimingRing quadros atras (ja terminou na GPU).
void ReadTiming(int slot)
{
    if (timingReadback == nullptr || timingFrame < kTimingRing)
        return;
    D3D12_RANGE range{ sizeof(UINT64) * 2 * slot, sizeof(UINT64) * 2 * (slot + 1) };
    void* data = nullptr;
    if (FAILED(timingReadback->Map(0, &range, &data)) || data == nullptr)
        return;
    const UINT64* stamps = (const UINT64*)((const char*)data + range.Begin);
    UINT64 begin = stamps[0], end = stamps[1];
    D3D12_RANGE none{ 0, 0 };
    timingReadback->Unmap(0, &none);
    if (end <= begin)
        return;
    double ms = (double)(end - begin) * 1000.0 / (double)timingFrequency;
    if (ms > 100.0)
        return;
    gpuAverage = gpuAverage <= 0.0 ? ms : gpuAverage * 0.95 + ms * 0.05;
    gpuMicros.store((int)(gpuAverage * 1000.0));
}

extern "C" __declspec(dllexport) int BsDlss_GpuMicros()
{
    return gpuMicros.load();
}

extern "C" __declspec(dllexport) int BsDlss_UnityReady()
{
    return unityReady.load();
}

extern "C" __declspec(dllexport) void __stdcall BsDlss_OnRender(int eventId)
{
    if (eventId != kDlssEvent || !EnsureDevice() || !haveFrame || pEvaluate == nullptr || unityD3D == nullptr)
        return;
    unsigned ticket = sequence.load();
    if (ticket & 1u)
        return;
    BsFrame frame = published;
    if (sequence.load() != ticket)
        return;
    if (frame.mode <= 0 || frame.color == nullptr || frame.depth == nullptr || frame.motion == nullptr || frame.output == nullptr)
        return;
    if (frame.renderW < 16 || frame.renderH < 16 || frame.outW < 16 || frame.outH < 16)
        return;

    PublishOptimal(frame.mode, frame.outW, frame.outH, frame.hdr);
    if (frame.mode != appliedMode)
        shown.store(0);
    sl::ViewportHandle viewport((uint32_t)frame.mode);
    sl::DLSSOptions options{};
    options.mode = (sl::DLSSMode)frame.mode;
    options.outputWidth = (uint32_t)frame.outW;
    options.outputHeight = (uint32_t)frame.outH;
    options.preExposure = 1.f;
    options.exposureScale = 1.f;
    options.colorBuffersHDR = frame.hdr ? sl::Boolean::eTrue : sl::Boolean::eFalse;
    options.useAutoExposure = sl::Boolean::eTrue;
    // Modelos padrao do DLSS 4.5 (M no Desempenho, L no Ultra desempenho) pesam numa
    // RTX 20/30: todos os modos usam o K (transformer) ou o E (CNN, bem mais leve).
    sl::DLSSPreset preset = frame.preset == 1 ? sl::DLSSPreset::ePresetE : sl::DLSSPreset::ePresetK;
    options.dlaaPreset = preset;
    options.qualityPreset = preset;
    options.balancedPreset = preset;
    options.performancePreset = preset;
    options.ultraPerformancePreset = preset;
    options.ultraQualityPreset = preset;
    if (frame.mode != appliedMode || frame.outW != appliedOutW || frame.outH != appliedOutH || frame.preset != appliedPreset)
    {
        if (appliedMode > 0 && appliedMode != frame.mode)
        {
            sl::DLSSOptions off{};
            off.mode = sl::DLSSMode::eOff;
            off.outputWidth = (uint32_t)(appliedOutW > 16 ? appliedOutW : 16);
            off.outputHeight = (uint32_t)(appliedOutH > 16 ? appliedOutH : 16);
            off.colorBuffersHDR = options.colorBuffersHDR;
            off.useAutoExposure = sl::Boolean::eTrue;
            pSetOptions(sl::ViewportHandle((uint32_t)appliedMode), off);
        }
        sl::Result configured = pSetOptions(viewport, options);
        if (configured != sl::Result::eOk)
        {
            shown.store(0);
            if (loggedEvaluate != (int)configured)
            {
                loggedEvaluate = (int)configured;
                Note(configured, "recusou o modo");
            }
            return;
        }
        appliedMode = frame.mode;
        appliedPreset = frame.preset;
        appliedOutW = frame.outW;
        appliedOutH = frame.outH;
    }

    sl::FrameToken* token = nullptr;
    if (pGetToken(token, nullptr) != sl::Result::eOk || token == nullptr)
        return;
    sl::Constants constants{};
    LoadMatrix(constants.cameraViewToClip, frame.viewToClip);
    LoadMatrix(constants.clipToCameraView, frame.clipToView);
    LoadMatrix(constants.clipToPrevClip, frame.clipToPrev);
    LoadMatrix(constants.prevClipToClip, frame.prevToClip);
    float identity[16] = { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };
    LoadMatrix(constants.clipToLensClip, identity);
    constants.jitterOffset = sl::float2(frame.jitterX, frame.jitterY);
    constants.mvecScale = sl::float2(1.f / (float)frame.renderW, 1.f / (float)frame.renderH);
    constants.cameraPinholeOffset = sl::float2(0.f, 0.f);
    constants.cameraPos = sl::float3(frame.camPos[0], frame.camPos[1], frame.camPos[2]);
    constants.cameraUp = sl::float3(frame.camUp[0], frame.camUp[1], frame.camUp[2]);
    constants.cameraRight = sl::float3(frame.camRight[0], frame.camRight[1], frame.camRight[2]);
    constants.cameraFwd = sl::float3(frame.camFwd[0], frame.camFwd[1], frame.camFwd[2]);
    constants.cameraNear = frame.nearPlane;
    constants.cameraFar = frame.farPlane;
    constants.cameraFOV = frame.fov;
    constants.cameraAspectRatio = frame.aspect;
    constants.depthInverted = frame.depthInverted ? sl::Boolean::eTrue : sl::Boolean::eFalse;
    constants.cameraMotionIncluded = sl::Boolean::eTrue;
    constants.motionVectors3D = sl::Boolean::eFalse;
    constants.reset = frame.reset ? sl::Boolean::eTrue : sl::Boolean::eFalse;
    constants.orthographicProjection = frame.orthographic ? sl::Boolean::eTrue : sl::Boolean::eFalse;
    constants.motionVectorsDilated = sl::Boolean::eFalse;
    constants.motionVectorsJittered = frame.motionJittered ? sl::Boolean::eTrue : sl::Boolean::eFalse;
    if (pSetConstants(constants, *token, viewport) != sl::Result::eOk)
        return;

    UnityGraphicsD3D12RecordingState recording{};
    if (!unityD3D->CommandRecordingState(&recording) || recording.commandList == nullptr)
    {
        shown.store(0);
        if (loggedEvaluate != -2)
        {
            loggedEvaluate = -2;
            Remember(-1, "DLSS: o Unity não entregou a lista de comandos.", false);
        }
        return;
    }
    // Profundidade sem textura propria: o ponteiro e um render buffer do Unity.
    void* depthResource = frame.depthIsTexture ? frame.depth
        : (void*)unityD3D->TextureFromRenderBuffer((UnityRenderBuffer)frame.depth);
    if (depthResource == nullptr)
        return;
    const D3D12_RESOURCE_STATES readable = D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE | D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
    const D3D12_RESOURCE_STATES depthReadable = frame.depthIsTexture ? readable : (D3D12_RESOURCE_STATES)(D3D12_RESOURCE_STATE_DEPTH_READ | readable);
    unityD3D->RequestResourceState((ID3D12Resource*)frame.color, readable);
    unityD3D->RequestResourceState((ID3D12Resource*)depthResource, depthReadable);
    unityD3D->RequestResourceState((ID3D12Resource*)frame.motion, readable);
    unityD3D->RequestResourceState((ID3D12Resource*)frame.output, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    uint32_t shaderResource = (uint32_t)readable;
    uint32_t depthState = (uint32_t)depthReadable;
    sl::Resource color(sl::ResourceType::eTex2d, frame.color, shaderResource);
    sl::Resource depth(sl::ResourceType::eTex2d, depthResource, depthState);
    sl::Resource motion(sl::ResourceType::eTex2d, frame.motion, shaderResource);
    sl::Resource output(sl::ResourceType::eTex2d, frame.output, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    sl::Extent colorExtent{}, depthExtent{}, motionExtent{}, outputExtent{};
    Describe(color, colorExtent);
    Describe(depth, depthExtent);
    Describe(motion, motionExtent);
    Describe(output, outputExtent);
    sl::ResourceTag tags[4] = {
        sl::ResourceTag(&color, sl::kBufferTypeScalingInputColor, sl::eValidUntilEvaluate, &colorExtent),
        sl::ResourceTag(&output, sl::kBufferTypeScalingOutputColor, sl::eValidUntilEvaluate, &outputExtent),
        sl::ResourceTag(&depth, sl::kBufferTypeDepth, sl::eValidUntilEvaluate, &depthExtent),
        sl::ResourceTag(&motion, sl::kBufferTypeMotionVectors, sl::eValidUntilEvaluate, &motionExtent)
    };

    auto* buffer = (sl::CommandBuffer*)recording.commandList;
    int slot = timingFrame % kTimingRing;
    bool timed = EnsureTiming(gameDevice);
    if (timed)
    {
        ReadTiming(slot);
        recording.commandList->EndQuery(timingHeap, D3D12_QUERY_TYPE_TIMESTAMP, slot * 2);
    }
    sl::Result tagged = pSetTag(*token, viewport, tags, 4, buffer);
    const sl::BaseStructure* inputs[] = { &viewport };
    sl::Result evaluated = tagged == sl::Result::eOk ? pEvaluate(sl::kFeatureDLSS, *token, inputs, 1, buffer) : tagged;
    if (timed)
    {
        recording.commandList->EndQuery(timingHeap, D3D12_QUERY_TYPE_TIMESTAMP, slot * 2 + 1);
        recording.commandList->ResolveQueryData(timingHeap, D3D12_QUERY_TYPE_TIMESTAMP, slot * 2, 2,
            timingReadback, sizeof(UINT64) * 2 * slot);
        timingFrame++;
    }
    if (evaluated != sl::Result::eOk)
    {
        shown.store(0);
        if (loggedEvaluate != (int)evaluated)
        {
            loggedEvaluate = (int)evaluated;
            Note(evaluated, "não avaliou o quadro");
        }
        return;
    }
    // O Streamline devolve cada textura ao estado declarado; a saida foi escrita (UAV).
    unityD3D->NotifyResourceState((ID3D12Resource*)frame.output, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, true);
    frames.fetch_add(1);
    shown.store(1);
    if (loggedEvaluate != 0)
    {
        loggedEvaluate = 0;
        char text[256];
        sprintf_s(text, "DLSS avaliando %dx%d para %dx%d.", frame.renderW, frame.renderH, frame.outW, frame.outH);
        Remember(0, text, false);
    }
}

extern "C" __declspec(dllexport) void* BsDlss_Event()
{
    return (void*)&BsDlss_OnRender;
}

extern "C" __declspec(dllexport) void BsDlss_Shutdown()
{
    ready.store(0);
    deviceReady = false;
    RemoveHook();
    if (pShutdown != nullptr)
        pShutdown();
    if (timingHeap != nullptr) { timingHeap->Release(); timingHeap = nullptr; }
    if (timingReadback != nullptr) { timingReadback->Release(); timingReadback = nullptr; }
    if (commandList != nullptr) { commandList->Release(); commandList = nullptr; }
    if (allocator != nullptr) { allocator->Release(); allocator = nullptr; }
    if (fence != nullptr) { fence->Release(); fence = nullptr; }
    if (fenceEvent != nullptr) { CloseHandle(fenceEvent); fenceEvent = nullptr; }
    if (gameDevice != nullptr) { gameDevice->Release(); gameDevice = nullptr; }
    auto* queue = (ID3D12CommandQueue*)InterlockedExchangePointer((void**)&hookedQueue, nullptr);
    if (queue != nullptr)
        queue->Release();
    if (interposer != nullptr)
    {
        FreeLibrary(interposer);
        interposer = nullptr;
    }
}
