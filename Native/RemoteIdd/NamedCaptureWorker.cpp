#include "NamedCaptureWorker.h"
#include <utility>

using namespace Microsoft::WRL;
namespace osms::ridd
{
    NamedCaptureWorker::NamedCaptureWorker(ComPtr<ID3D11Device> device, ComPtr<ID3D11DeviceContext> context,
        CaptureAdmissionState& admission, NamedFramePublisher& channel)
        : m_device(std::move(device)), m_context(std::move(context)), m_admission(admission),
          m_channel(channel) {}

    NamedCaptureWorker::~NamedCaptureWorker() { Invalidate(); }

    void NamedCaptureWorker::DiscardPending()
    {
        m_pendingFrame = {};
        m_pending.Reset();
    }

    void NamedCaptureWorker::Invalidate()
    {
        DiscardPending();
        m_admission.SetMonitorReady(0, false);
        m_channel.ClearTexture();
        m_mutex.Reset(); m_texture.Reset();
    }

    CaptureModeSnapshot NamedCaptureWorker::Poll()
    {
        CaptureAdmission grant{};
        CaptureModeSnapshot mode{};
        const bool live = m_admission.ReadMonitorCapture(0, [] { return GetTickCount64(); }, grant, mode);
        if (mode.Epoch != m_modeEpoch || !mode.Active())
        {
            Invalidate();
            m_modeEpoch = mode.Epoch;
        }
        if (!live ||
            (m_channel.IsOpen() && m_channel.ChannelId() != std::string_view(grant.Channel, 32)))
        {
            Invalidate();
            m_channel.Close();
        }
        return mode;
    }

    bool NamedCaptureWorker::EnsureTexture(const D3D11_TEXTURE2D_DESC& source)
    {
        if (source.Format != DXGI_FORMAT_B8G8R8A8_UNORM || !source.Width || !source.Height ||
            source.Width > 16384 || source.Height > 16384 || source.ArraySize != 1 ||
            source.MipLevels != 1 || source.SampleDesc.Count != 1)
        { Invalidate(); return false; }
        if (m_texture)
        {
            D3D11_TEXTURE2D_DESC existing{};
            m_texture->GetDesc(&existing);
            if (existing.Width == source.Width && existing.Height == source.Height) return true;
        }
        Invalidate();
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = source.Width; desc.Height = source.Height;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = source.Format; desc.Usage = D3D11_USAGE_DEFAULT;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
        ComPtr<ID3D11Texture2D> texture;
        ComPtr<IDXGIKeyedMutex> mutex;
        if (FAILED(m_device->CreateTexture2D(&desc, nullptr, &texture)) || FAILED(texture.As(&mutex)) ||
            !m_channel.SetProvisionedTexture(texture.Get())) return false;
        m_texture = texture; m_mutex = mutex;
        return true;
    }

    bool NamedCaptureWorker::StagePending(ID3D11Texture2D* source, const D3D11_TEXTURE2D_DESC& desc,
                                          std::string_view channel, uint64_t qpc, const CaptureModeSnapshot& mode)
    {
        DeferredCaptureFrame next{};
        if (!CanDeferFrame(desc.Width, desc.Height) || !next.Remember(channel, qpc, mode)) return false;
        if (m_pending)
        {
            D3D11_TEXTURE2D_DESC existing{};
            m_pending->GetDesc(&existing);
            if (existing.Width != desc.Width || existing.Height != desc.Height) m_pending.Reset();
        }
        if (!m_pending)
        {
            // Never create a shareable or CPU-readable cache. Allocation is
            // outside the admission lock; the pixel copy is not.
            D3D11_TEXTURE2D_DESC scratch{};
            scratch.Width = desc.Width; scratch.Height = desc.Height;
            scratch.MipLevels = scratch.ArraySize = scratch.SampleDesc.Count = 1;
            scratch.Format = desc.Format; scratch.Usage = D3D11_USAGE_DEFAULT;
            if (FAILED(m_device->CreateTexture2D(&scratch, nullptr, &m_pending))) return false;
        }
        return m_admission.WithChannel(0, channel, mode.Epoch, [] { return GetTickCount64(); }, [&](const CaptureAdmission&)
        {
            m_context->CopyResource(m_pending.Get(), source);
            // Submit the private copy before returning the compositor buffer.
            // Flush is asynchronous; it does not wait for GPU completion.
            m_context->Flush();
            if (FAILED(m_device->GetDeviceRemovedReason())) return false;
            m_pendingFrame = next;
            return true;
        });
    }

    void NamedCaptureWorker::RetryPending()
    {
        if (!m_pending || !m_pendingFrame.Qpc) return;
        // Hold a local reference across Submit, which may invalidate its state.
        const auto frame = m_pendingFrame;
        if (!frame.Matches(m_channel.ChannelId())) { Invalidate(); return; }
        auto source = m_pending;
        Submit(source.Get(), frame.Qpc, frame.Mode, std::string_view(frame.Channel, sizeof(frame.Channel)));
    }

    bool NamedCaptureWorker::Publish(ID3D11Texture2D* source, uint64_t qpc, const CaptureModeSnapshot& mode)
    {
        // A newer compositor surface supersedes every deferred frame. Reuse
        // the private allocation only if this submission is also contended.
        m_pendingFrame = {};
        return Submit(source, qpc, mode, {});
    }

    bool NamedCaptureWorker::Submit(ID3D11Texture2D* source, uint64_t qpc, const CaptureModeSnapshot& mode, std::string_view pendingChannel)
    {
        if (!mode.Active() || mode.Epoch != m_modeEpoch) { Invalidate(); return false; }
        CaptureAdmission grant{};
        if (!m_admission.WithMonitor(0, [] { return GetTickCount64(); }, [&grant](const CaptureAdmission& current) { grant = current; return true; })) { Poll(); return false; }
        if (!source || !m_device || !m_context)
        { Invalidate(); return false; }
        if (!pendingChannel.empty() && pendingChannel != std::string_view(grant.Channel, 32))
        { Invalidate(); Poll(); return false; }
        // Only the monitor worker manipulates its publisher. Rotation can
        // happen between Poll and Publish, so check the snapshot here as well.
        if (m_channel.IsOpen() && m_channel.ChannelId() != std::string_view(grant.Channel, 32))
        {
            Invalidate();
            m_channel.Close();
        }
        if (!m_channel.IsOpen() && !m_channel.OpenProvisioned(grant))
        { DiscardPending(); return false; }
        D3D11_TEXTURE2D_DESC desc{};
        source->GetDesc(&desc);
        if (!EnsureTexture(desc)) { DiscardPending(); return false; }
        const HRESULT hr = m_mutex->AcquireSync(0, 0);
        if (hr != S_OK)
        {
            // Only timeout means the reader is still using the texture.
            // Do not leave an apparently valid descriptor on a failed mutex.
            if (hr != static_cast<HRESULT>(WAIT_TIMEOUT)) Invalidate();
            else if (pendingChannel.empty() && !StagePending(source, desc,
                std::string_view(grant.Channel, 32), qpc, mode)) Invalidate();
            // A retry never stages again. No blocking the desktop compositor.
            return false;
        }
        bool released = false;
        const bool published = m_admission.WithChannel(0, std::string_view(grant.Channel, 32), mode.Epoch,
            [] { return GetTickCount64(); }, [&](const CaptureAdmission&)
        {
            // A revoke cannot return before an already admitted GPU submission
            // completes this section. Never copy new pixels after a failed check.
            m_context->CopyResource(m_texture.Get(), source);
            const bool described = m_channel.Publish(qpc, mode.Mode.RefreshNumer, mode.Mode.RefreshDenom);
            const HRESULT result = m_mutex->ReleaseSync(0);
            released = true;
            const bool ready = described && result == S_OK && m_channel.SignalReady();
            // Invalidate failed publication before leaving the admitted
            // submission section, not after a concurrent revoke can return.
            if (!ready) Invalidate();
            else m_admission.SetMonitorReady(0, true);
            return ready;
        });
        if (!released) m_mutex->ReleaseSync(0);
        if (!published) { Invalidate(); Poll(); }
        else DiscardPending();
        return published;
    }
}
