// Driver.h — RemoteIdd, driver IddCx de sesión remota (spike, no funcional solo).
//
// Se compila contra IddCx 1.4 (primera versión con IDD remotos) y UMDF 2.31, la base
// más baja posible: así no exige un Windows más nuevo del necesario.
#pragma once

#include <windows.h>
#include <bugcodes.h>
#include <wudfwdm.h>
#include <wdf.h>
#include <iddcx.h>

#include <dxgi1_5.h>
#include <d3d11_2.h>
#include <avrt.h>
#include <wrl.h>
#include <optional>

#include "RemoteIddIoctl.h"
#include "SessionBinding.h"
#include "NamedCaptureWorker.h"

namespace osms::ridd
{
    class SwapChainProcessor;
    struct DeviceState;

    // Contexto del dispositivo WDF. El adaptador se crea una sola vez (primer D0Entry).
    struct DeviceContext
    {
        IDDCX_ADAPTER  Adapter = nullptr;
        DeviceState* State = nullptr;
    };
    WDF_DECLARE_CONTEXT_TYPE(DeviceContext);

    // Contexto del adaptador IddCx.
    struct AdapterContext
    {
        DeviceState* State = nullptr;
    };
    WDF_DECLARE_CONTEXT_TYPE(AdapterContext);

    // Contexto del monitor IddCx. WDF lo da a cero; Processor se libera en Unassign y,
    // si el monitor desaparece antes, en EvtMonitorCleanup.
    struct MonitorContext
    {
        IDDCX_MONITOR       Monitor = nullptr;
        DeviceState*        Owner = nullptr;
        UINT32              ConnectorIndex = 0;
        SwapChainProcessor* Processor = nullptr;
    };
    WDF_DECLARE_CONTEXT_TYPE(MonitorContext);

    // Hilo AVRT por swapchain: consume las superficies de cada monitor.
    // Solo el monitor primario exporta frames al consumidor de streaming.
    class SwapChainProcessor
    {
    public:
        SwapChainProcessor(IDDCX_SWAPCHAIN swapChain,
                           Microsoft::WRL::ComPtr<ID3D11Device> device,
                           Microsoft::WRL::ComPtr<ID3D11DeviceContext> context,
                           HANDLE newFrameEvent, DeviceState& owner, UINT32 connectorIndex);
        ~SwapChainProcessor();
        bool Started() const noexcept { return m_thread != nullptr; }

        SwapChainProcessor(const SwapChainProcessor&) = delete;
        SwapChainProcessor& operator=(const SwapChainProcessor&) = delete;

    private:
        enum class Exit { Terminate, SwapChainLost };

        static DWORD CALLBACK ThreadProc(LPVOID ctx);
        void Run();
        Exit RunCore();

        DeviceState& m_owner;
        IDDCX_SWAPCHAIN m_swapChain;
        Microsoft::WRL::ComPtr<ID3D11Device> m_device;
        HANDLE m_newFrameEvent = nullptr;   // lo señala IddCx cuando hay buffer nuevo
        HANDLE m_thread = nullptr;
        HANDLE m_terminate = nullptr;       // manual-reset, para parar el hilo

        // Solo se construye para el monitor primario.
        std::optional<NamedCaptureWorker> m_named;
    };

    // === Callbacks del framework / IddCx (implementados en Driver.cpp) ===
    EVT_WDF_DRIVER_DEVICE_ADD           EvtDeviceAdd;
    EVT_WDF_DEVICE_D0_ENTRY             EvtDeviceD0Entry;
    EVT_IDD_CX_DEVICE_IO_CONTROL        EvtDeviceIoControl;
    EVT_WDF_OBJECT_CONTEXT_CLEANUP      EvtMonitorCleanup;
    EVT_WDF_OBJECT_CONTEXT_DESTROY      EvtDeviceDestroy;

    EVT_IDD_CX_ADAPTER_INIT_FINISHED            EvtAdapterInitFinished;
    EVT_IDD_CX_ADAPTER_COMMIT_MODES             EvtAdapterCommitModes;
    EVT_IDD_CX_PARSE_MONITOR_DESCRIPTION        EvtParseMonitorDescription;
    EVT_IDD_CX_MONITOR_GET_DEFAULT_DESCRIPTION_MODES EvtMonitorGetDefaultModes;
    EVT_IDD_CX_MONITOR_QUERY_TARGET_MODES       EvtMonitorQueryTargetModes;
    EVT_IDD_CX_MONITOR_ASSIGN_SWAPCHAIN         EvtMonitorAssignSwapChain;
    EVT_IDD_CX_MONITOR_UNASSIGN_SWAPCHAIN       EvtMonitorUnassignSwapChain;
}
