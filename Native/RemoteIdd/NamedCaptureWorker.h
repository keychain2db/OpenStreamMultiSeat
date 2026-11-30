// Experimental active swapchain transport. The monitor owns the channel; a
// worker owns its GPU texture and must invalidate it before reassignment.
#pragma once
#include "NamedFramePublisher.h"
#include "DeferredCaptureFrame.h"

namespace osms::ridd
{
    class NamedCaptureWorker
    {
    public:
        NamedCaptureWorker(Microsoft::WRL::ComPtr<ID3D11Device> device,
                           Microsoft::WRL::ComPtr<ID3D11DeviceContext> context,
                           CaptureAdmissionState& admission, NamedFramePublisher& channel);
        ~NamedCaptureWorker();
        NamedCaptureWorker(const NamedCaptureWorker&) = delete;
        NamedCaptureWorker& operator=(const NamedCaptureWorker&) = delete;
        CaptureModeSnapshot Poll();
        void Invalidate();
        // Retry only when IddCx reports no newer surface.
        void RetryPending();
        bool Publish(ID3D11Texture2D* source, uint64_t qpc, const CaptureModeSnapshot& mode);
    private:
        void DiscardPending();
        bool StagePending(ID3D11Texture2D* source, const D3D11_TEXTURE2D_DESC& desc,
                          std::string_view channel, uint64_t qpc, const CaptureModeSnapshot& mode);
        bool Submit(ID3D11Texture2D* source, uint64_t qpc, const CaptureModeSnapshot& mode, std::string_view pendingChannel);
        bool EnsureTexture(const D3D11_TEXTURE2D_DESC& source);
        Microsoft::WRL::ComPtr<ID3D11Device> m_device;
        Microsoft::WRL::ComPtr<ID3D11DeviceContext> m_context;
        CaptureAdmissionState& m_admission;
        NamedFramePublisher& m_channel;
        Microsoft::WRL::ComPtr<ID3D11Texture2D> m_texture;
        Microsoft::WRL::ComPtr<IDXGIKeyedMutex> m_mutex;
        Microsoft::WRL::ComPtr<ID3D11Texture2D> m_pending;
        DeferredCaptureFrame m_pendingFrame{};
        uint64_t m_modeEpoch = 0;
    };
}
