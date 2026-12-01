// Driver.cpp — RemoteIdd, driver IddCx de sesión remota (spike).
//
// ⚠️ NO FUNCIONAL POR SÍ SOLO. IddCxAdapterInitAsync falla si el adaptador no lo creó
// la pila de escritorio remoto que atiende la sesión. Sin un proveedor de protocolo RDS
// propio (equivalente a DuoRds.dll) este driver no llega a inicializarse. Ver README.md.
//
// Estructura basada en el sample oficial Windows-driver-samples/video/IndirectDisplay,
// adaptada a sesión remota + captura GPU nombrada del monitor primario.
//
// Mínima invasión: no escribe registro, no engancha nada de Windows. Todo lo que crea
// (objetos con nombre, textura compartida) muere con el WUDFHost del driver.

#include "Driver.h"
#include "InstanceSession.h"
#include "MonitorLayout.h"
#include "CaptureAdmission.h"
#include <atomic>
#include <array>
#include <cstdio>
#include <cstdarg>
#include <cstring>
#include <new>
#include <memory>
#include <utility>
#include <bcrypt.h>
#include "CaptureTiming.h"

using namespace Microsoft::WRL;
namespace osms::ridd {

// ------------------------------------------------------------------ util
// Driver diagnostics use the debugger output, not a shared filesystem path.
static void Log(const wchar_t* fmt, ...)
{
    wchar_t buf[256];
    va_list args;
    va_start(args, fmt);
    _vsnwprintf_s(buf, _TRUNCATE, fmt, args);
    va_end(args);
    OutputDebugStringW(buf);
}

// ------------------------------------------------------------------ modos (B3)
// Sin EDID: el monitor se crea con descripción vacía e IddCx pide los modos por
// EvtMonitorGetDefaultModes. Con USE_SMALLEST_MODE Windows arranca en el más pequeño y
// el modo real lo fija IddCxAdapterDisplayConfigUpdate (resolución del cliente).
//
// El monitor se anuncia con esta lista antes de que llegue el modo del cliente (IOCTL), y
// IddCxMonitorUpdateModes solo cambia los modos de destino: un modo que no esté aquí no
// llega a los modos del monitor y Windows retira la pantalla (OnDriverUnload, motivo 17).
// Por eso OpenStreamMS deja el modo de la conexión en el registro (OsmsSeatWidth/Height,
// OsmsRefreshHz) y SeatFromDevice lo lee antes de crear el monitor: BuildModes lo añade y
// cualquier resolución vale. La lista fija queda para cuando falta ese valor; cada modo base
// va también partido como los puestos en pantalla dividida: mitades (vertical: ancho/2;
// horizontal: alto/2) y cuartos (ancho/2 y alto/2). Ver AllModes.
struct ModeDef { DWORD Width, Height, VSync; };

// Hz que se aceptan del registro (OsmsRefreshHz) o del IOCTL. OpenStreamMS no pasa de 500 (en
// una sesión RDP Windows no compone más rápido), pero el driver admite hasta 1000 para probar
// un monitor a 1000 Hz que saque cada fotograma del juego en cuanto se presenta.
constexpr DWORD kMinHz = 24;
constexpr DWORD kMaxHz = 1000;
static const ModeDef kBaseModes[] = {
    { 3840, 2160,  60 }, { 3840, 2160, 120 },
    { 2560, 1440,  60 }, { 2560, 1440, 120 }, { 2560, 1440, 144 },
    { 1920, 1080,  60 }, { 1920, 1080, 120 }, { 1920, 1080, 144 }, { 1920, 1080, 240 },
    { 1600,  900,  60 },
    { 1280,  720,  60 }, { 1280,  720, 120 },
    { 1024,  768,  60 },
    {  800,  600,  60 },
    // Ultrapanorámicos, 16:10 y 5:4 (con mitades y cuartos de tamaño par).
    { 3440, 1440,  60 }, { 2560, 1080,  60 },
    { 2560, 1600,  60 }, { 1920, 1200,  60 }, { 1440,  900,  60 },
    { 1280, 1024,  60 },
    { 3840, 2160, 144 },
};
constexpr UINT kBaseCount = ARRAYSIZE(kBaseModes);
constexpr UINT kModeCount = kBaseCount * 4;     // entero, mitad vertical, mitad horizontal, cuarto

static bool SameMode(const ModeDef& a, const ModeDef& b)
{
    return a.Width == b.Width && a.Height == b.Height && a.VSync == b.VSync;
}

// Los modos base y sus partes, sin repetidos (p. ej. la mitad de 2560x1440 no se repite si ya
// es un modo base). Se calcula una vez.
static const ModeDef* AllModes(UINT* count)
{
    static ModeDef modes[kModeCount];
    static UINT n = [] {
        UINT k = 0;
        for (const auto& b : kBaseModes)
        {
            const ModeDef parts[] = {
                b,
                { b.Width / 2, b.Height,     b.VSync },
                { b.Width,     b.Height / 2, b.VSync },
                { b.Width / 2, b.Height / 2, b.VSync },
            };
            for (const auto& m : parts)
            {
                bool seen = false;
                for (UINT i = 0; i < k && !seen; ++i) seen = SameMode(modes[i], m);
                if (!seen) modes[k++] = m;
            }
        }
        return k;
    }();
    *count = n;
    return modes;
}
constexpr ModeDef kDefaultConfig = { 1920, 1080, 60 };

// Each WDF device owns its seat state. WDF allocates zeroed context storage, so
// construct the C++ state separately and destroy it with the device object.
// The second monitor is a lab-only build option until the capture broker and
// Windows lifecycle tests are ready. Do not change the normal driver's topology.
#ifdef OSMS_REMOTEIDD_DUAL_MONITOR
constexpr UINT kConfiguredMonitors = 2;
#else
constexpr UINT kConfiguredMonitors = 1;
#endif

struct MonitorState
{
    ModeDef Mode = kDefaultConfig;
    UINT Scale = 100;
    IDDCX_MONITOR Object = nullptr;
};

struct DeviceState
{
    SessionBinding Session;
    std::atomic<uint32_t> PnpSession{0};
    CaptureAdmissionState Admission;
    SRWLOCK ModeLock = SRWLOCK_INIT;
    SRWLOCK ConfigLock = SRWLOCK_INIT;
    SubmittedMonitorLayout SubmittedLayout; // guarded by ConfigLock
    std::array<MonitorState, kMonitorCapacity> Monitors;
    CaptureMonitorTarget PrimaryTarget{};
    LUID PrimaryRenderAdapter{}; // IddCx render GPU, not the OS display adapter.
    NamedFramePublisher NamedChannel;
    IDDCX_ADAPTER Adapter = nullptr;
};

static ModeDef ReadMonitorMode(DeviceState& state, UINT index)
{
    AcquireSRWLockShared(&state.ModeLock);
    ModeDef mode = state.Monitors[index].Mode;
    ReleaseSRWLockShared(&state.ModeLock);
    return mode;
}

// Sesión y modo sin depender de OnDriverLoad: sesión del id de instancia; Hz, resolución y
// escala de RDP-Tcp. OpenStreamMS los escribe antes de cada conexión (RdpSessionCreator.
// ApplyRemoteIddMode) e install.ps1 deja unos Hz por defecto (RDP no transmite los Hz del
// cliente). La resolución llega también por el IOCTL v2, pero tarde: ver kBaseModes.
static bool SeatFromDevice(WDFDEVICE device, DeviceState& state)
{
    // DEVPKEY_Device_InstanceId, definido aquí para no depender de initguid/devpkey.h.
    static const DEVPROPKEY kInstanceId = {
        { 0x78c34fc8, 0x104a, 0x4aca, { 0x9e, 0xa4, 0x52, 0x4d, 0x52, 0x99, 0x6e, 0x57 } }, 256 };
    WDF_DEVICE_PROPERTY_DATA prop;
    WDF_DEVICE_PROPERTY_DATA_INIT(&prop, &kInstanceId);
    WDFMEMORY memory = nullptr;
    DEVPROPTYPE type = 0;
    if (NT_SUCCESS(WdfDeviceAllocAndQueryPropertyEx(device, &prop, NonPagedPoolNx, WDF_NO_OBJECT_ATTRIBUTES,
                                                    &memory, &type)))
    {
        size_t size = 0;
        auto* id = static_cast<const wchar_t*>(WdfMemoryGetBuffer(memory, &size));
        uint32_t session = 0;
        const size_t chars = size / sizeof(wchar_t);
        // DEVPROP_TYPE_STRING is a single NUL-terminated string. Never scan beyond
        // the property buffer, and reject malformed metadata rather than guessing.
        if (type != DEVPROP_TYPE_STRING || !id || size % sizeof(wchar_t) || !chars ||
            id[chars - 1] != L'\0' || std::wstring_view(id, chars - 1).find(L'\0') != std::wstring_view::npos)
        {
            WdfObjectDelete(memory);
            return false;
        }
        const auto parsed = ParseInstanceSession(std::wstring_view(id, chars - 1), session);
        if (parsed == InstanceSessionResult::Invalid)
        {
            Log(L"RemoteIdd: id de instancia de sesión no válido\n");
            WdfObjectDelete(memory);
            return false;
        }
        if (parsed == InstanceSessionResult::Valid)
        {
            auto result = state.Session.TryBind(session);
            if (result == SessionBinding::Result::Rejected)
            {
                Log(L"RemoteIdd: sesión de instancia incompatible %lu\n", static_cast<ULONG>(session));
                WdfObjectDelete(memory);
                return false;
            }
            state.PnpSession.store(session);
            if (result == SessionBinding::Result::Bound)
            {
                Log(L"RemoteIdd: sesión del puesto %lu (id de instancia)\n", static_cast<ULONG>(session));
            }
        }
    }
    if (memory) WdfObjectDelete(memory);

    auto read = [](LPCWSTR name) -> DWORD {
        DWORD value = 0, size = sizeof(value);
        return RegGetValueW(HKEY_LOCAL_MACHINE,
                            L"SYSTEM\\CurrentControlSet\\Control\\Terminal Server\\WinStations\\RDP-Tcp",
                            name, RRF_RT_REG_DWORD, nullptr, &value, &size) == ERROR_SUCCESS ? value : 0;
    };
    DWORD hz = read(L"OsmsRefreshHz");
    DWORD width = read(L"OsmsSeatWidth"), height = read(L"OsmsSeatHeight");
    DWORD scale = read(L"OsmsScalePercent");

    AcquireSRWLockExclusive(&state.ModeLock);
    if (hz >= kMinHz && hz <= kMaxHz)
        state.Monitors[0].Mode.VSync = hz;
    if (width >= 640 && width <= 7680 && height >= 360 && height <= 4320)
    {
        state.Monitors[0].Mode.Width = width;
        state.Monitors[0].Mode.Height = height;
    }
    if (scale >= 100 && scale <= 500)
        state.Monitors[0].Scale = scale;
    ModeDef seat = state.Monitors[0].Mode;
    UINT seatScale = state.Monitors[0].Scale;
    ReleaseSRWLockExclusive(&state.ModeLock);
    Log(L"RemoteIdd: modo inicial %lux%lu@%lu, escala %u %%\n", seat.Width, seat.Height, seat.VSync, seatScale);
    return true;
}

// Lista de modos (AllModes + el del puesto si falta). Devuelve cuántos y cuál es el preferido.
static UINT BuildModes(ModeDef seat, ModeDef (&out)[kModeCount + 1], UINT* preferred)
{

    UINT count = 0;
    const ModeDef* all = AllModes(&count);
    UINT n = 0;
    *preferred = count;
    for (UINT i = 0; i < count; ++i)
    {
        if (SameMode(all[i], seat)) *preferred = n;
        out[n++] = all[i];
    }
    if (*preferred == count)
        out[n++] = seat;            // preferred ya apunta a esa última posición
    return n;
}

static void FillSignalInfo(DISPLAYCONFIG_VIDEO_SIGNAL_INFO& mode, const ModeDef& m, bool monitorMode)
{
    mode.totalSize.cx = mode.activeSize.cx = m.Width;
    mode.totalSize.cy = mode.activeSize.cy = m.Height;
    // Monitor: divisor 0; destino: 1 (igual que el sample de Microsoft).
    mode.AdditionalSignalInfo.vSyncFreqDivider = monitorMode ? 0 : 1;
    mode.AdditionalSignalInfo.videoStandard = 255;
    mode.vSyncFreq.Numerator = m.VSync;
    mode.vSyncFreq.Denominator = 1;
    mode.hSyncFreq.Numerator = m.VSync * m.Height;
    mode.hSyncFreq.Denominator = 1;
    mode.scanLineOrdering = DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE;
    mode.pixelRate = static_cast<UINT64>(m.VSync) * m.Width * m.Height;
}

static IDDCX_MONITOR_MODE MonitorMode(const ModeDef& m, IDDCX_MONITOR_MODE_ORIGIN origin)
{
    IDDCX_MONITOR_MODE mode = {};
    mode.Size = sizeof(mode);
    mode.Origin = origin;
    FillSignalInfo(mode.MonitorVideoSignalInfo, m, true);
    return mode;
}

static IDDCX_TARGET_MODE TargetMode(const ModeDef& m)
{
    IDDCX_TARGET_MODE mode = {};
    mode.Size = sizeof(mode);
    FillSignalInfo(mode.TargetVideoSignalInfo.targetVideoSignalInfo, m, false);
    return mode;
}

// Lleva el modo del puesto a Windows: actualiza la lista de modos del monitor y fija la
// resolución de la sesión. Sin monitor todavía no hace nada (lo hará EvtAdapterInitFinished).
// Serialize topology submissions without holding ModeLock across IddCx calls
// (mode-query and cleanup callbacks also need ModeLock).
struct ConfigGuard
{
    SRWLOCK& Lock;
    explicit ConfigGuard(SRWLOCK& lock) : Lock(lock) { AcquireSRWLockExclusive(&Lock); }
    ~ConfigGuard() { ReleaseSRWLockExclusive(&Lock); }
    ConfigGuard(const ConfigGuard&) = delete;
    ConfigGuard& operator=(const ConfigGuard&) = delete;
};

static NTSTATUS ApplySeatModeLocked(DeviceState& state)
{
    struct References
    {
        IDDCX_ADAPTER Adapter = nullptr;
        IDDCX_MONITOR Monitors[kMonitorCapacity]{};
        ~References()
        {
            for (auto monitor : Monitors)
                if (monitor) WdfObjectDereference(reinterpret_cast<WDFOBJECT>(monitor));
            if (Adapter) WdfObjectDereference(reinterpret_cast<WDFOBJECT>(Adapter));
        }
    } refs;
    MonitorGeometry geometry[kMonitorCapacity]{};
    AcquireSRWLockShared(&state.ModeLock);
    if (state.Adapter)
    {
        refs.Adapter = state.Adapter;
        WdfObjectReference(reinterpret_cast<WDFOBJECT>(refs.Adapter));
        for (UINT i = 0; i < kConfiguredMonitors; ++i)
        {
            const auto& m = state.Monitors[i];
            geometry[i] = { m.Mode.Width, m.Mode.Height, m.Mode.VSync, m.Scale };
            refs.Monitors[i] = m.Object;
            if (m.Object) WdfObjectReference(reinterpret_cast<WDFOBJECT>(m.Object));
        }
    }
    ReleaseSRWLockShared(&state.ModeLock);
    // IOCTLs may arrive before monitor creation has completed.
    if (!refs.Adapter) return STATUS_SUCCESS;
    for (UINT i = 0; i < kConfiguredMonitors; ++i)
        if (!refs.Monitors[i]) return STATUS_INVALID_DEVICE_STATE;

    MonitorPlacement layout[kMonitorCapacity]{};
    if (!BuildHorizontalLayout(geometry, kConfiguredMonitors, layout)) return STATUS_INVALID_PARAMETER;
    if (state.SubmittedLayout.Matches(geometry, kConfiguredMonitors)) return STATUS_SUCCESS;
    state.SubmittedLayout.Clear(); // any partial update must remain retryable
    IDDCX_DISPLAYCONFIGPATH paths[kMonitorCapacity]{};
    for (UINT i = 0; i < kConfiguredMonitors; ++i)
    {
        const auto& placement = layout[i];
        const auto& m = placement.Geometry;
        ModeDef modes[kModeCount + 1];
        UINT preferred = 0;
        UINT n = BuildModes({ m.Width, m.Height, m.RefreshHz }, modes, &preferred);
        IDDCX_TARGET_MODE targets[kModeCount + 1];
        for (UINT j = 0; j < n; ++j) targets[j] = TargetMode(modes[j]);

        IDARG_IN_UPDATEMODES um = {};
        um.Reason = IDDCX_UPDATE_REASON_OTHER;
        um.TargetModeCount = n;
        um.pTargetModes = targets;
        NTSTATUS st = IddCxMonitorUpdateModes(refs.Monitors[i], &um);
        if (!NT_SUCCESS(st))
        {
            Log(L"RemoteIdd: IddCxMonitorUpdateModes %u: 0x%08X\n", i, st);
            return st;
        }

        auto& path = paths[i];
        path.Size = sizeof(path);
        path.MonitorObject = refs.Monitors[i];
        path.Position = { placement.X, placement.Y };
        path.Resolution = { m.Width, m.Height };
        path.Rotation = DISPLAYCONFIG_ROTATION_IDENTITY;
        path.RefreshRate = { m.RefreshHz, 1 };
        path.VSyncFreqDivider = 1;
        path.MonitorScaleFactor = m.Scale;
    }
    IDARG_IN_ADAPTERDISPLAYCONFIGUPDATE upd = {};
    upd.PathCount = kConfiguredMonitors;
    upd.pPaths = paths;
    NTSTATUS st = IddCxAdapterDisplayConfigUpdate(refs.Adapter, &upd);
    if (NT_SUCCESS(st)) state.SubmittedLayout.Remember(geometry, kConfiguredMonitors);
    Log(L"RemoteIdd: configuración de %u monitor(es) (0x%08X)\n", kConfiguredMonitors, st);
    return st;
}

static NTSTATUS ApplySeatMode(DeviceState& state)
{
    ConfigGuard guard(state.ConfigLock);
    return ApplySeatModeLocked(state);
}

// ============================================================ SwapChainProcessor
SwapChainProcessor::SwapChainProcessor(IDDCX_SWAPCHAIN swapChain, ComPtr<ID3D11Device> device,
                                       ComPtr<ID3D11DeviceContext> context,
                                       HANDLE newFrameEvent, DeviceState& owner, UINT32 connectorIndex)
    : m_owner(owner), m_swapChain(swapChain), m_device(device), m_newFrameEvent(newFrameEvent)
{
    if (connectorIndex == 0)
    {
        m_named.emplace(device, std::move(context), owner.Admission, owner.NamedChannel);
    }
    m_terminate = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (m_terminate)
        m_thread = CreateThread(nullptr, 0, ThreadProc, this, 0, nullptr);
}

SwapChainProcessor::~SwapChainProcessor()
{
    if (m_terminate) SetEvent(m_terminate);
    if (m_thread) { WaitForSingleObject(m_thread, INFINITE); CloseHandle(m_thread); }
    if (m_terminate) CloseHandle(m_terminate);
}

DWORD CALLBACK SwapChainProcessor::ThreadProc(LPVOID ctx)
{
    // Prioridad multimedia para el hilo de distribución de frames (como el sample).
    DWORD taskIndex = 0;
    HANDLE avrt = AvSetMmThreadCharacteristicsW(L"Distribution", &taskIndex);
    reinterpret_cast<SwapChainProcessor*>(ctx)->Run();
    if (avrt) AvRevertMmThreadCharacteristics(avrt);
    return 0;
}

void SwapChainProcessor::Run()
{
    // B4: no se reintenta aquí. Si el swapchain se pierde (DXGI_ERROR_ACCESS_LOST, cambio
    // de adaptador de render...), al borrarlo IddCx llama a Unassign y vuelve a llamar a
    // Assign con un swapchain y un dispositivo nuevos. Reintentar sobre el viejo no sirve.
    Exit why = RunCore();
    if (m_named) m_named->Invalidate();
    // Solo si lo perdemos nosotros: borrarlo hace que IddCx asigne otro. Con Exit::Terminate
    // nos para IddCx (Unassign o EvtMonitorCleanup al retirar el dispositivo) y es él quien lo
    // destruye; borrarlo aquí espera a IddCx mientras IddCx espera a este hilo. Sospecha del
    // cuelgue del 2026-10-27: el WUDFHost no terminaba y la sesión no se podía cerrar.
    if (why == Exit::SwapChainLost)
    {
        Log(L"RemoteIdd: swapchain perdido; IddCx reasignará uno nuevo\n");
        WdfObjectDelete(reinterpret_cast<WDFOBJECT>(m_swapChain));
    }
    else
        Log(L"RemoteIdd: hilo del swapchain parado por IddCx\n");
    m_swapChain = nullptr;
}

SwapChainProcessor::Exit SwapChainProcessor::RunCore()
{
    ComPtr<IDXGIDevice> dxgiDevice;
    if (FAILED(m_device.As(&dxgiDevice))) return Exit::SwapChainLost;

    IDARG_IN_SWAPCHAINSETDEVICE setDevice = {};
    setDevice.pDevice = dxgiDevice.Get();
    if (FAILED(IddCxSwapChainSetDevice(m_swapChain, &setDevice)))
        return Exit::SwapChainLost;

    // Give shutdown priority even if the surface event stays signaled.
    HANDLE waits[] = { m_terminate, m_newFrameEvent };
    CaptureInterval deviceCheck;
    for (;;)
    {
        if (WaitForSingleObject(m_terminate, 0) == WAIT_OBJECT_0) return Exit::Terminate;
        // Poll even when the desktop is idle, so a lost service lease invalidates the channel.
        const auto captureMode = m_named ? m_named->Poll() : CaptureModeSnapshot{};
        // CopyResource is void; a removed device can otherwise leave the last
        // frame looking ready when the compositor is idle. Reuse IddCx's
        // existing swapchain-loss recovery, not a new desktop or sibling reset.
        if (deviceCheck.Due(GetTickCount64()) && FAILED(m_device->GetDeviceRemovedReason()))
            return Exit::SwapChainLost;
        IDARG_OUT_RELEASEANDACQUIREBUFFER buffer = {};
        HRESULT hr = IddCxSwapChainReleaseAndAcquireBuffer(m_swapChain, &buffer);

        if (hr == E_PENDING)
        {
            // IddCx has no newer surface. Retry the latest admitted private
            // frame without retaining any compositor buffer across calls.
            if (m_named) m_named->RetryPending();
            // Sin frame nuevo: espera al evento o a terminar. Timeout defensivo 16 ms.
            DWORD w = WaitForMultipleObjects(ARRAYSIZE(waits), waits, FALSE, 16);
            if (w == WAIT_OBJECT_0) return Exit::Terminate;
            if (w != WAIT_OBJECT_0 + 1 && w != WAIT_TIMEOUT) return Exit::SwapChainLost;
            continue;
        }
        if (FAILED(hr))
            return Exit::SwapChainLost;     // DXGI_ERROR_ACCESS_LOST incluido

        // Every monitor remains a native IddCx display. Only the primary
        // exports pixels; the other swapchain consumes and acknowledges the
        // compositor surface without copying it or opening a shared channel.
        if (m_named)
        {
            const auto& md = buffer.MetaData;
            ComPtr<ID3D11Texture2D> src;
            if (md.pSurface && !md.HwProtectedSurface && m_owner.Session.Get() &&
                SUCCEEDED(md.pSurface->QueryInterface(IID_PPV_ARGS(&src))))
                m_named->Publish(src.Get(), md.PresentDisplayQPCTime, captureMode);
            else m_named->Invalidate();
        }

        // Limitador por llegada: NO esperamos a que Sunshine termine; soltamos el buffer
        // de vuelta a IddCx de inmediato para no frenar la composición de la sesión.
        hr = IddCxSwapChainFinishedProcessingFrame(m_swapChain);
        if (FAILED(hr)) return Exit::SwapChainLost;

        if (WaitForSingleObject(m_terminate, 0) == WAIT_OBJECT_0) return Exit::Terminate;
    }
}

// ============================================================ IddCx: adaptador
static NTSTATUS ArriveMonitor(IDDCX_ADAPTER adapter, DeviceState& state, UINT index, IDDCX_MONITOR& result)
{
    // Sin EDID (descripción vacía): IddCx usará EvtMonitorGetDefaultModes.
    IDDCX_MONITOR_INFO info = {};
    info.Size = sizeof(info);
    info.MonitorType = DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_WIRED;
    info.ConnectorIndex = index;
    info.MonitorDescription.Size = sizeof(info.MonitorDescription);
    info.MonitorDescription.Type = IDDCX_MONITOR_DESCRIPTION_TYPE_EDID;
    info.MonitorDescription.DataSize = 0;
    info.MonitorDescription.pData = nullptr;
    // A qualification monitor has a unique identity for its actual arrival,
    // not the same static container ID in every Windows session.
    if (BCryptGenRandom(nullptr, reinterpret_cast<PUCHAR>(&info.MonitorContainerId),
                        sizeof(info.MonitorContainerId), BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0)
        return STATUS_UNSUCCESSFUL;
    info.MonitorContainerId.Data3 = (info.MonitorContainerId.Data3 & 0x0fff) | 0x4000;
    info.MonitorContainerId.Data4[0] = (info.MonitorContainerId.Data4[0] & 0x3f) | 0x80;

    WDF_OBJECT_ATTRIBUTES attr;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attr, MonitorContext);
    attr.EvtCleanupCallback = EvtMonitorCleanup;

    IDARG_IN_MONITORCREATE mcIn = {};
    mcIn.ObjectAttributes = &attr;
    mcIn.pMonitorInfo = &info;

    IDARG_OUT_MONITORCREATE mcOut = {};
    NTSTATUS st = IddCxMonitorCreate(adapter, &mcIn, &mcOut);
    if (!NT_SUCCESS(st)) { Log(L"RemoteIdd: IddCxMonitorCreate 0x%08X\n", st); return st; }

    auto* mc = WdfObjectGet_MonitorContext(mcOut.MonitorObject);
    mc->Monitor = mcOut.MonitorObject;
    mc->Owner = &state;
    mc->ConnectorIndex = info.ConnectorIndex;

    IDARG_OUT_MONITORARRIVAL arrival = {};
    st = IddCxMonitorArrival(mcOut.MonitorObject, &arrival);
    if (!NT_SUCCESS(st))
    {
        Log(L"RemoteIdd: IddCxMonitorArrival 0x%08X\n", st);
        WdfObjectDelete(reinterpret_cast<WDFOBJECT>(mcOut.MonitorObject));
        return st;
    }

    // Only Apollo needs the OS-returned streaming target identity. Each native
    // monitor still has its own container ID and Windows target.
    if (index == 0)
    {
        AcquireSRWLockExclusive(&state.ModeLock);
        state.PrimaryTarget = { kMonitorTargetVersion, 0, arrival.OsAdapterLuid.LowPart,
            static_cast<uint32_t>(arrival.OsAdapterLuid.HighPart), arrival.OsTargetId, 0 };
        static_assert(sizeof(info.MonitorContainerId) == sizeof(state.PrimaryTarget.Container));
        std::memcpy(state.PrimaryTarget.Container, &info.MonitorContainerId, sizeof(info.MonitorContainerId));
        ReleaseSRWLockExclusive(&state.ModeLock);
    }
    result = mcOut.MonitorObject;
    return STATUS_SUCCESS;
}

NTSTATUS EvtAdapterInitFinished(IDDCX_ADAPTER adapter, const IDARG_IN_ADAPTER_INIT_FINISHED* args)
{
    Log(L"RemoteIdd: AdapterInitFinished 0x%08X\n", args->AdapterInitStatus);
    if (!NT_SUCCESS(args->AdapterInitStatus)) return args->AdapterInitStatus;
    auto* ac = WdfObjectGet_AdapterContext(adapter);
    if (!ac->State) return STATUS_INVALID_DEVICE_STATE;
    auto& state = *ac->State;

    ConfigGuard guard(state.ConfigLock);
    state.SubmittedLayout.Clear();
    IDDCX_MONITOR arrived[kMonitorCapacity]{};
    UINT count = 0;
    NTSTATUS st = STATUS_SUCCESS;
    for (; count < kConfiguredMonitors; ++count)
    {
        st = ArriveMonitor(adapter, state, count, arrived[count]);
        if (!NT_SUCCESS(st)) break;
    }
    if (NT_SUCCESS(st))
    {
        AcquireSRWLockExclusive(&state.ModeLock);
        state.Adapter = adapter;
        for (UINT i = 0; i < count; ++i) state.Monitors[i].Object = arrived[i];
        ReleaseSRWLockExclusive(&state.ModeLock);
        st = ApplySeatModeLocked(state);
    }
    if (!NT_SUCCESS(st))
    {
        // Never expose a partially arrived topology as an initialized adapter.
        AcquireSRWLockExclusive(&state.ModeLock);
        state.Adapter = nullptr;
        for (UINT i = 0; i < count; ++i)
            state.Monitors[i].Object = nullptr;
        state.PrimaryTarget = {};
        state.PrimaryRenderAdapter = {};
        ReleaseSRWLockExclusive(&state.ModeLock);
        while (count)
        {
            NTSTATUS departure = IddCxMonitorDeparture(arrived[--count]);
            if (!NT_SUCCESS(departure))
                Log(L"RemoteIdd: rollback de monitor 0x%08X\n", departure);
        }
    }
    return st;
}

NTSTATUS EvtAdapterCommitModes(IDDCX_ADAPTER adapter, const IDARG_IN_COMMITMODES* args)
{
    auto* ac = WdfObjectGet_AdapterContext(adapter);
    if (!ac->State || !args || args->PathCount > kConfiguredMonitors ||
        (args->PathCount && !args->pPaths)) return STATUS_INVALID_PARAMETER;
    CommittedCaptureMode modes[kMonitorCapacity]{};
    uint32_t seen = 0, changed = 0;
    for (UINT i = 0; i < args->PathCount; ++i)
    {
        const auto& path = args->pPaths[i];
        if (path.Size < sizeof(IDDCX_PATH) || !path.MonitorObject) return STATUS_INVALID_PARAMETER;
        const auto* mc = WdfObjectGet_MonitorContext(path.MonitorObject);
        if (mc->Owner != ac->State || mc->Monitor != path.MonitorObject ||
            mc->ConnectorIndex >= kConfiguredMonitors) return STATUS_INVALID_PARAMETER;
        const auto bit = 1u << mc->ConnectorIndex;
        if (seen & bit) return STATUS_INVALID_PARAMETER;
        seen |= bit;
        if (path.Flags & IDDCX_PATH_FLAGS_CHANGED) changed |= bit;
        if (!(path.Flags & IDDCX_PATH_FLAGS_ACTIVE)) continue;
        const auto& signal = path.TargetVideoSignalInfo;
        if (!MakeCommittedCaptureMode(signal.activeSize.cx, signal.activeSize.cy,
            signal.vSyncFreq.Numerator, signal.vSyncFreq.Denominator,
            signal.AdditionalSignalInfo.vSyncFreqDivider, modes[mc->ConnectorIndex]))
            return STATUS_INVALID_PARAMETER;
    }
    if (!ac->State->Admission.CommitMonitorModes(modes, changed)) return STATUS_INVALID_DEVICE_STATE;
    return STATUS_SUCCESS;
}

// ============================================================ IddCx: monitor / modos
NTSTATUS EvtParseMonitorDescription(const IDARG_IN_PARSEMONITORDESCRIPTION* in,
                                    IDARG_OUT_PARSEMONITORDESCRIPTION* out)
{
    // No se entrega EDID, pero si el SO llegara a pedirlo se responde con la misma lista.
    ModeDef modes[kModeCount + 1];
    UINT preferred = 0;
    UINT n = BuildModes(kDefaultConfig, modes, &preferred);
    out->MonitorModeBufferOutputCount = n;
    out->PreferredMonitorModeIdx = preferred;
    if (in->MonitorModeBufferInputCount < n)
        return in->MonitorModeBufferInputCount > 0 ? STATUS_BUFFER_TOO_SMALL : STATUS_SUCCESS;

    for (UINT i = 0; i < n; ++i)
        in->pMonitorModes[i] = MonitorMode(modes[i], IDDCX_MONITOR_MODE_ORIGIN_MONITORDESCRIPTOR);
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorGetDefaultModes(IDDCX_MONITOR monitor, const IDARG_IN_GETDEFAULTDESCRIPTIONMODES* in,
                                   IDARG_OUT_GETDEFAULTDESCRIPTIONMODES* out)
{
    ModeDef modes[kModeCount + 1];
    UINT preferred = 0;
    auto* mc = WdfObjectGet_MonitorContext(monitor);
    if (!mc->Owner || mc->ConnectorIndex >= kConfiguredMonitors) return STATUS_INVALID_DEVICE_STATE;
    UINT n = BuildModes(ReadMonitorMode(*mc->Owner, mc->ConnectorIndex), modes, &preferred);
    out->DefaultMonitorModeBufferOutputCount = n;
    out->PreferredMonitorModeIdx = preferred;
    if (in->DefaultMonitorModeBufferInputCount < n)
        return in->DefaultMonitorModeBufferInputCount > 0 ? STATUS_BUFFER_TOO_SMALL : STATUS_SUCCESS;

    for (UINT i = 0; i < n; ++i)
        in->pDefaultMonitorModes[i] = MonitorMode(modes[i], IDDCX_MONITOR_MODE_ORIGIN_DRIVER);
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorQueryTargetModes(IDDCX_MONITOR monitor, const IDARG_IN_QUERYTARGETMODES* in,
                                    IDARG_OUT_QUERYTARGETMODES* out)
{
    ModeDef modes[kModeCount + 1];
    UINT preferred = 0;
    auto* mc = WdfObjectGet_MonitorContext(monitor);
    if (!mc->Owner || mc->ConnectorIndex >= kConfiguredMonitors) return STATUS_INVALID_DEVICE_STATE;
    UINT n = BuildModes(ReadMonitorMode(*mc->Owner, mc->ConnectorIndex), modes, &preferred);
    out->TargetModeBufferOutputCount = n;
    if (in->TargetModeBufferInputCount < n)
        return in->TargetModeBufferInputCount > 0 ? STATUS_BUFFER_TOO_SMALL : STATUS_SUCCESS;

    for (UINT i = 0; i < n; ++i)
        in->pTargetModes[i] = TargetMode(modes[i]);
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorAssignSwapChain(IDDCX_MONITOR monitor, const IDARG_IN_SETSWAPCHAIN* in)
{
    auto* mc = WdfObjectGet_MonitorContext(monitor);
    if (!mc->Owner || mc->ConnectorIndex >= kConfiguredMonitors) return STATUS_INVALID_DEVICE_STATE;

    // Abrimos el adaptador de render que indica IddCx y creamos el dispositivo D3D11.
    ComPtr<IDXGIFactory5> factory;
    if (FAILED(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory)))) return STATUS_UNSUCCESSFUL;

    ComPtr<IDXGIAdapter1> adapter;
    if (FAILED(factory->EnumAdapterByLuid(in->RenderAdapterLuid, IID_PPV_ARGS(&adapter))))
        return STATUS_UNSUCCESSFUL;

    ComPtr<ID3D11Device> d3d; ComPtr<ID3D11DeviceContext> ctx;
    if (FAILED(D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
                                 D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0,
                                 D3D11_SDK_VERSION, &d3d, nullptr, &ctx)))
        return STATUS_UNSUCCESSFUL;

    Log(L"RemoteIdd: swapchain asignado\n");
    // A1: un solo procesador por monitor; Unassign o EvtMonitorCleanup lo liberan.
    delete mc->Processor;
    auto& state = *mc->Owner;
    // The previous worker is joined. Retire its channel before a new GPU can publish
    // under an identity already delivered to Apollo; retain the desktop.
    if (mc->ConnectorIndex == 0)
    {
        const auto renderBits = (uint64_t(static_cast<uint32_t>(in->RenderAdapterLuid.HighPart)) << 32) |
                                in->RenderAdapterLuid.LowPart;
        state.Admission.ObserveRenderAdapter(0, renderBits);
        AcquireSRWLockExclusive(&state.ModeLock);
        state.PrimaryRenderAdapter = in->RenderAdapterLuid;
        ReleaseSRWLockExclusive(&state.ModeLock);
    }
    mc->Processor = new (std::nothrow) SwapChainProcessor(
        in->hSwapChain, d3d, ctx, in->hNextSurfaceAvailable, *mc->Owner, mc->ConnectorIndex);
    if (!mc->Processor || !mc->Processor->Started())
    {
        delete mc->Processor;
        mc->Processor = nullptr;
        if (mc->ConnectorIndex == 0)
        {
            AcquireSRWLockExclusive(&state.ModeLock);
            state.PrimaryRenderAdapter = {};
            ReleaseSRWLockExclusive(&state.ModeLock);
        }
        Log(L"RemoteIdd: no se pudo iniciar el hilo del swapchain\n");
        // A failed allocation/event/thread may be transient. We have not accepted
        // ownership of the swapchain, so IddCx can create a replacement.
        return STATUS_GRAPHICS_INDIRECT_DISPLAY_ABANDON_SWAPCHAIN;
    }
    return STATUS_SUCCESS;
}

NTSTATUS EvtMonitorUnassignSwapChain(IDDCX_MONITOR monitor)
{
    // El destructor para el hilo, borra el swapchain y cierra los objetos compartidos.
    auto* mc = WdfObjectGet_MonitorContext(monitor);
    delete mc->Processor;
    mc->Processor = nullptr;
    if (mc->Owner && mc->ConnectorIndex == 0)
    {
        auto& state = *mc->Owner;
        AcquireSRWLockExclusive(&state.ModeLock);
        state.PrimaryRenderAdapter = {};
        ReleaseSRWLockExclusive(&state.ModeLock);
    }
    return STATUS_SUCCESS;
}

void EvtMonitorCleanup(WDFOBJECT object)
{
    auto* mc = WdfObjectGet_MonitorContext(object);
    delete mc->Processor;
    mc->Processor = nullptr;

    if (!mc->Owner || mc->ConnectorIndex >= kConfiguredMonitors) return;
    auto& state = *mc->Owner;
    AcquireSRWLockExclusive(&state.ModeLock);
    const bool arrived = state.Monitors[mc->ConnectorIndex].Object == mc->Monitor;
    if (arrived)
    {
        state.Monitors[mc->ConnectorIndex].Object = nullptr;
        if (mc->ConnectorIndex == 0)
        {
            state.PrimaryTarget = {};
            state.PrimaryRenderAdapter = {};
        }
    }
    ReleaseSRWLockExclusive(&state.ModeLock);
    if (arrived)
    {
        state.Admission.RetireMonitor(mc->ConnectorIndex);
        if (mc->ConnectorIndex == 0) state.NamedChannel.Close();
    }
}

void EvtDeviceDestroy(WDFOBJECT object)
{
    auto* dc = WdfObjectGet_DeviceContext(object);
    delete dc->State;
    dc->State = nullptr;
}

// ============================================================ WDF: device add
NTSTATUS EvtDeviceAdd(WDFDRIVER, PWDFDEVICE_INIT deviceInit)
{
    // A2: IddCxCheckOsFeatureSupport no existe hasta IddCx 1.11; con la base 1.4 no aplica.

    // --- Inicializar el device para IddCx ---
    IDD_CX_CLIENT_CONFIG cfg;
    IDD_CX_CLIENT_CONFIG_INIT(&cfg);
    cfg.EvtIddCxAdapterInitFinished              = EvtAdapterInitFinished;
    cfg.EvtIddCxAdapterCommitModes               = EvtAdapterCommitModes;
    cfg.EvtIddCxParseMonitorDescription          = EvtParseMonitorDescription;
    cfg.EvtIddCxMonitorGetDefaultDescriptionModes= EvtMonitorGetDefaultModes;
    cfg.EvtIddCxMonitorQueryTargetModes          = EvtMonitorQueryTargetModes;
    cfg.EvtIddCxMonitorAssignSwapChain           = EvtMonitorAssignSwapChain;
    cfg.EvtIddCxMonitorUnassignSwapChain         = EvtMonitorUnassignSwapChain;
    cfg.EvtIddCxDeviceIoControl                  = EvtDeviceIoControl;

    NTSTATUS st = IddCxDeviceInitConfig(deviceInit, &cfg);
    if (!NT_SUCCESS(st)) { Log(L"RemoteIdd: IddCxDeviceInitConfig 0x%08X\n", st); return st; }

    WDF_PNPPOWER_EVENT_CALLBACKS pnp;
    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&pnp);
    pnp.EvtDeviceD0Entry = EvtDeviceD0Entry;
    WdfDeviceInitSetPnpPowerEventCallbacks(deviceInit, &pnp);

    WDF_OBJECT_ATTRIBUTES devAttr;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&devAttr, DeviceContext);
    devAttr.EvtDestroyCallback = EvtDeviceDestroy;

    WDFDEVICE device = nullptr;
    st = WdfDeviceCreate(&deviceInit, &devAttr, &device);
    if (!NT_SUCCESS(st)) { Log(L"RemoteIdd: WdfDeviceCreate 0x%08X\n", st); return st; }
    auto* dc = WdfObjectGet_DeviceContext(device);
    dc->State = new (std::nothrow) DeviceState;
    if (!dc->State) return STATUS_NO_MEMORY;
    if (!SeatFromDevice(device, *dc->State)) return STATUS_ACCESS_DENIED;

    // Interfaz para que el proveedor encuentre el dispositivo por su id de instancia
    // (IWRdsWddmIddProps1) y le mande la sesión.
    st = WdfDeviceCreateDeviceInterface(device, &REMOTEIDD_INTERFACE_GUID, nullptr);
    if (!NT_SUCCESS(st)) { Log(L"RemoteIdd: WdfDeviceCreateDeviceInterface 0x%08X\n", st); return st; }

    // El adaptador se crea en D0Entry, como en el sample de Microsoft.
    st = IddCxDeviceInitialize(device);
    Log(L"RemoteIdd: EvtDeviceAdd (IddCxDeviceInitialize) 0x%08X\n", st);
    return st;
}

// Identify the actual requestor at SecurityIdentification only. Do not perform
// privileged I/O while impersonating, and never authenticate using a PID or a
// caller-supplied SID. The INF and client SQOS both limit impersonation.
static void IdentifyCaptureRequestor(WDFREQUEST, PVOID context)
{
    HANDLE token = nullptr;
    if (!OpenThreadToken(GetCurrentThread(), TOKEN_QUERY, TRUE, &token)) return;
    alignas(TOKEN_USER) BYTE buffer[sizeof(TOKEN_USER) + SECURITY_MAX_SID_SIZE]{};
    DWORD size = 0;
    if (GetTokenInformation(token, TokenUser, buffer, sizeof(buffer), &size))
    {
        const auto* user = reinterpret_cast<const TOKEN_USER*>(buffer);
        *static_cast<bool*>(context) = IsWellKnownSid(user->User.Sid, WinLocalSystemSid) != FALSE;
    }
    CloseHandle(token);
}

static bool IsCaptureRequestorSystem(WDFREQUEST request)
{
    bool system = false;
    return NT_SUCCESS(WdfRequestImpersonate(request, SecurityIdentification,
                                            IdentifyCaptureRequestor, &system)) && system;
}

static void HandleCaptureRequest(DeviceState& state, WDFREQUEST request, size_t inputLength, ULONG code)
{
    if (!IsCaptureRequestorSystem(request))
    { WdfRequestComplete(request, STATUS_ACCESS_DENIED); return; }
    const uint32_t session = state.PnpSession.load();
    // Never use the provider-supplied fallback session to admit capture.
    if (!session || state.Session.Get() != session)
    { WdfRequestComplete(request, STATUS_INVALID_DEVICE_STATE); return; }
    if (code == IOCTL_REMOTEIDD_QUERY_CAPTURE && !inputLength)
    {
        uint32_t* out = nullptr;
        NTSTATUS status = WdfRequestRetrieveOutputBuffer(request, 6 * sizeof(uint32_t),
                                                       reinterpret_cast<PVOID*>(&out), nullptr);
        if (NT_SUCCESS(status))
        {
            const auto captureStatus = state.Admission.Status([] { return GetTickCount64(); }, kConfiguredMonitors);
            out[0] = kCaptureStatusVersion; out[1] = session; out[2] = kConfiguredMonitors;
            out[3] = captureStatus.Ready; out[4] = captureStatus.Retired;
            out[5] = static_cast<uint32_t>(captureStatus.Phase);
            WdfRequestCompleteWithInformation(request, STATUS_SUCCESS, 6 * sizeof(uint32_t));
        }
        else WdfRequestComplete(request, status);
        return;
    }
    if (code == IOCTL_REMOTEIDD_QUERY_MONITOR_TARGET && !inputLength)
    {
        constexpr uint32_t index = 0;
        NTSTATUS status;
        CaptureMonitorTarget target{};
        const bool live = state.Admission.WithMonitor(index, [] { return GetTickCount64(); }, [&](const CaptureAdmission& grant) {
            if (!state.Admission.MonitorReady(index)) return false;
            AcquireSRWLockShared(&state.ModeLock);
            const auto& monitor = state.Monitors[index];
            if (monitor.Object)
            {
                target = state.PrimaryTarget;
                target.RenderLow = state.PrimaryRenderAdapter.LowPart;
                target.RenderHigh = static_cast<uint32_t>(state.PrimaryRenderAdapter.HighPart);
            }
            ReleaseSRWLockShared(&state.ModeLock);
            return ValidMonitorTarget(target, index, grant.MonitorCount);
        });
        if (!live) { WdfRequestComplete(request, STATUS_INVALID_DEVICE_STATE); return; }
        CaptureMonitorTarget* output = nullptr;
        status = WdfRequestRetrieveOutputBuffer(request, sizeof(target), reinterpret_cast<PVOID*>(&output), nullptr);
        if (!NT_SUCCESS(status)) { WdfRequestComplete(request, status); return; }
        *output = target;
        WdfRequestCompleteWithInformation(request, STATUS_SUCCESS, sizeof(target));
        return;
    }
    if (code == IOCTL_REMOTEIDD_ADMIT_CAPTURE && inputLength == sizeof(CaptureAdmission))
    {
        CaptureAdmission* grant = nullptr;
        NTSTATUS status = WdfRequestRetrieveInputBuffer(request, sizeof(CaptureAdmission),
                                                       reinterpret_cast<PVOID*>(&grant), nullptr);
        if (NT_SUCCESS(status) && !state.Admission.RenewNow(*grant, session, kConfiguredMonitors, [] { return GetTickCount64(); }))
            status = STATUS_ACCESS_DENIED;
        WdfRequestComplete(request, status);
        return;
    }
    if (code == IOCTL_REMOTEIDD_REPLACE_CHANNEL && inputLength == sizeof(CaptureChannelReplacement))
    {
        CaptureChannelReplacement* replacement = nullptr;
        NTSTATUS status = WdfRequestRetrieveInputBuffer(request, sizeof(CaptureChannelReplacement),
                                                       reinterpret_cast<PVOID*>(&replacement), nullptr);
        if (NT_SUCCESS(status))
        {
            const bool replaced = state.Admission.ReplaceChannel(*replacement, [] { return GetTickCount64(); },
                [&](uint32_t index, uint64_t adapter) {
                    // Same lock order as the authenticated target query. Do not
                    // grant a departed monitor or a stale swapchain identity.
                    AcquireSRWLockShared(&state.ModeLock);
                    const auto& monitor = state.Monitors[index];
                    const uint64_t render = (uint64_t(static_cast<uint32_t>(state.PrimaryRenderAdapter.HighPart)) << 32) |
                                            state.PrimaryRenderAdapter.LowPart;
                    auto target = state.PrimaryTarget;
                    target.RenderLow = state.PrimaryRenderAdapter.LowPart;
                    target.RenderHigh = static_cast<uint32_t>(state.PrimaryRenderAdapter.HighPart);
                    const bool available = monitor.Object && render == adapter && ValidMonitorTarget(target, index, kConfiguredMonitors);
                    ReleaseSRWLockShared(&state.ModeLock);
                    return available;
                });
            if (!replaced) status = STATUS_ACCESS_DENIED;
        }
        WdfRequestComplete(request, status);
        return;
    }
    if (code == IOCTL_REMOTEIDD_REVOKE_CAPTURE && inputLength == sizeof(CaptureAdmission))
    {
        CaptureAdmission* expected = nullptr;
        NTSTATUS status = WdfRequestRetrieveInputBuffer(request, sizeof(CaptureAdmission),
                                                       reinterpret_cast<PVOID*>(&expected), nullptr);
        if (NT_SUCCESS(status) && !state.Admission.Revoke(*expected)) status = STATUS_ACCESS_DENIED;
        WdfRequestComplete(request, status);
        return;
    }
    WdfRequestComplete(request, STATUS_INVALID_PARAMETER);
}


void EvtDeviceIoControl(WDFDEVICE device, WDFREQUEST request, size_t, size_t inputLength, ULONG code)
{
    auto* dc = WdfObjectGet_DeviceContext(device);
    if (!dc->State) { WdfRequestComplete(request, STATUS_INVALID_DEVICE_STATE); return; }
    auto& state = *dc->State;
    if (code == IOCTL_REMOTEIDD_QUERY_CAPTURE || code == IOCTL_REMOTEIDD_ADMIT_CAPTURE ||
        code == IOCTL_REMOTEIDD_REVOKE_CAPTURE || code == IOCTL_REMOTEIDD_QUERY_MONITOR_TARGET ||
        code == IOCTL_REMOTEIDD_REPLACE_CHANNEL)
    {
        HandleCaptureRequest(state, request, inputLength, code);
        return;
    }
    NTSTATUS st = STATUS_INVALID_DEVICE_REQUEST;
    if (code == IOCTL_REMOTEIDD_SET_SESSION)
    {
        REMOTEIDD_SET_SESSION* in = nullptr;
        size_t length = 0;
        st = STATUS_INVALID_PARAMETER;
        if (inputLength >= REMOTEIDD_SET_SESSION_V1_SIZE &&
            NT_SUCCESS(WdfRequestRetrieveInputBuffer(request, REMOTEIDD_SET_SESSION_V1_SIZE,
                                                     reinterpret_cast<PVOID*>(&in), &length)) &&
            (in->Version == 1 || (in->Version == 2 && inputLength >= sizeof(REMOTEIDD_SET_SESSION) &&
                                  length >= sizeof(REMOTEIDD_SET_SESSION))) && in->SessionId != 0)
        {
            if (state.Session.TryBind(in->SessionId) == SessionBinding::Result::Rejected)
            {
                Log(L"RemoteIdd: intento de cambiar la sesión del dispositivo rechazado (%lu)\n", in->SessionId);
                WdfRequestComplete(request, STATUS_ACCESS_DENIED);
                return;
            }
            Log(L"RemoteIdd: sesión del puesto %lu\n", in->SessionId);

            // v2: modo del cliente. Fuera de rango o 0 = se mantiene el valor actual.
            if (in->Version >= 2 && length >= sizeof(REMOTEIDD_SET_SESSION))
            {
                AcquireSRWLockExclusive(&state.ModeLock);
                if (in->Width >= 640 && in->Width <= 7680 && in->Height >= 480 && in->Height <= 4320)
                {
                    state.Monitors[0].Mode.Width = in->Width;
                    state.Monitors[0].Mode.Height = in->Height;
                }
                if (in->RefreshHz >= kMinHz && in->RefreshHz <= kMaxHz)
                    state.Monitors[0].Mode.VSync = in->RefreshHz;
                ReleaseSRWLockExclusive(&state.ModeLock);
            }
            st = STATUS_SUCCESS;
        }
    }
    WdfRequestComplete(request, st);
    if (NT_SUCCESS(st)) ApplySeatMode(state);
}

NTSTATUS EvtDeviceD0Entry(WDFDEVICE device, WDF_POWER_DEVICE_STATE)
{
    auto* dc = WdfObjectGet_DeviceContext(device);
    if (!dc->State) return STATUS_INVALID_DEVICE_STATE;
    if (dc->Adapter) return STATUS_SUCCESS;     // ya creado en un D0Entry anterior
    Log(L"RemoteIdd: D0Entry, creando el adaptador\n");

    // --- Crear el adaptador IddCx como DRIVER DE SESIÓN REMOTA ---
    WDF_OBJECT_ATTRIBUTES adAttr;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&adAttr, AdapterContext);

    IDDCX_ENDPOINT_VERSION version = {};
    version.Size = sizeof(version);
    version.MajorVer = 0;
    version.MinorVer = 1;

    IDDCX_ADAPTER_CAPS caps = {};
    caps.Size = sizeof(caps);

    // ⭐ Diferencia clave del caso remoto (ambos flags obligatorios):
    caps.Flags = static_cast<IDDCX_ADAPTER_FLAGS>(
                 IDDCX_ADAPTER_FLAGS_REMOTE_SESSION_DRIVER   // es un driver de sesión remota
               | IDDCX_ADAPTER_FLAGS_USE_SMALLEST_MODE);     // obligatorio en IDD remotos

    caps.MaxMonitorsSupported = kConfiguredMonitors;
    caps.EndPointDiagnostics.Size = sizeof(caps.EndPointDiagnostics);
    caps.EndPointDiagnostics.GammaSupport = IDDCX_FEATURE_IMPLEMENTATION_NONE;
    // NETWORK_OTHER (9) está en iddcx.h 1.4, pero el IddCx de Windows 11 26100 lo rechaza en
    // IddCxAdapterInitAsync ("Invalid IDDCX_TRANSMISSION_TYPE, value 9" → 0xC000000D). Solo es
    // telemetría: OTHER.
    caps.EndPointDiagnostics.TransmissionType = IDDCX_TRANSMISSION_TYPE_OTHER;
    caps.EndPointDiagnostics.pEndPointFriendlyName = L"OpenStreamMS Remote Seat";
    caps.EndPointDiagnostics.pEndPointModelName = L"RemoteIdd";
    caps.EndPointDiagnostics.pEndPointManufacturerName = L"OpenStreamMS";
    caps.EndPointDiagnostics.pHardwareVersion = &version;
    caps.EndPointDiagnostics.pFirmwareVersion = &version;

    IDARG_IN_ADAPTER_INIT initIn = {};
    initIn.WdfDevice = device;
    initIn.pCaps = &caps;
    initIn.ObjectAttributes = &adAttr;

    IDARG_OUT_ADAPTER_INIT initOut = {};

    // ⚠️⚠️ AQUÍ ES DONDE EL SPIKE SE DETIENE EN LA PRÁCTICA ⚠️⚠️
    // Esta llamada FALLA si el dispositivo no lo creó la pila de escritorio remoto. Con
    // el RDP estándar de Windows nunca se cumple, porque el que atiende la sesión es el
    // RdpIdd de Microsoft, no este driver. Requiere un proveedor de protocolo RDS propio
    // (equivalente a DuoRds.dll) que haga que Windows cargue ESTE IddCx para la sesión.
    NTSTATUS st = IddCxAdapterInitAsync(&initIn, &initOut);
    if (!NT_SUCCESS(st))
    {
        Log(L"RemoteIdd: IddCxAdapterInitAsync 0x%08X\n", st);
        return st;
    }

    auto* ac = WdfObjectGet_AdapterContext(initOut.AdapterObject);
    ac->State = dc->State;
    dc->Adapter = initOut.AdapterObject;
    return STATUS_SUCCESS;
}

} // namespace osms::ridd

// ============================================================ DriverEntry
extern "C" DRIVER_INITIALIZE DriverEntry;

extern "C" NTSTATUS DriverEntry(PDRIVER_OBJECT driverObject, PUNICODE_STRING registryPath)
{
    WDF_DRIVER_CONFIG config;
    WDF_DRIVER_CONFIG_INIT(&config, osms::ridd::EvtDeviceAdd);

    WDF_OBJECT_ATTRIBUTES attr;
    WDF_OBJECT_ATTRIBUTES_INIT(&attr);

    return WdfDriverCreate(driverObject, registryPath, &attr, &config, WDF_NO_HANDLE);
}
