#include "NamedFrameConsumer.h"
#include <dxgi1_2.h>
#include <aclapi.h>
#include <utility>

using namespace Microsoft::WRL;
namespace osms::ridd
{
    NamedFrameConsumer::NamedFrameConsumer(ComPtr<ID3D11Device> device, uint32_t session,
        std::string channelId, const wchar_t* ns)
        : m_session(session), m_id(std::move(channelId)), m_ns(ns ? ns : L"")
    { device.As(&m_device); }
    NamedFrameConsumer::~NamedFrameConsumer() { Close(); }

    // The production Global namespace is reserved for trusted service/driver
    // producers. Local is only used by the same-logon GPU laboratory tests.
    static bool TrustedChannelOwner(HANDLE handle)
    {
        PSID owner = nullptr;
        PSECURITY_DESCRIPTOR sd = nullptr;
        const DWORD result = GetSecurityInfo(handle, SE_KERNEL_OBJECT, OWNER_SECURITY_INFORMATION,
                                             &owner, nullptr, nullptr, nullptr, &sd);
        const bool trusted = result == ERROR_SUCCESS && owner && IsValidSid(owner) &&
            (IsWellKnownSid(owner, WinLocalSystemSid) || IsWellKnownSid(owner, WinLocalServiceSid));
        if (sd) LocalFree(sd);
        return trusted;
    }

    bool NamedFrameConsumer::Open()
    {
        if (m_slot) return true;
        if (!m_device || !m_session) return false;
        const auto slotName = ChannelObjectName(m_ns, m_id, false);
        const auto readyName = ChannelObjectName(m_ns, m_id, true);
        if (slotName.empty() || readyName.empty()) return false;
        m_map = OpenFileMappingW(FILE_MAP_READ | READ_CONTROL, FALSE, slotName.c_str());
        if (!m_map) return false;
        if (m_ns == L"Global\\" && !TrustedChannelOwner(m_map)) { Close(); return false; }
        m_slot = static_cast<const NamedFrameSlot*>(MapViewOfFile(m_map, FILE_MAP_READ, 0, 0, sizeof(NamedFrameSlot)));
        m_ready = OpenEventW(SYNCHRONIZE | READ_CONTROL, FALSE, readyName.c_str());
        if (!m_slot || !m_ready || (m_ns == L"Global\\" && !TrustedChannelOwner(m_ready)) || m_slot->Version != kNamedFrameVersion ||
            m_slot->SessionId != m_session || m_slot->MonitorIndex != kPrimaryCaptureConnector || m_slot->Reserved)
        { Close(); return false; }
        return true;
    }

    void NamedFrameConsumer::Close()
    {
        Release();
        m_mutex.Reset(); m_texture.Reset(); m_textureName.clear();
        m_rejectedTexture.clear();
        m_lastAcquiredFrame = 0;
        m_lastObserved = {};
        m_openRetry.Reset();
        if (m_slot) { UnmapViewOfFile(m_slot); m_slot = nullptr; }
        if (m_map) { CloseHandle(m_map); m_map = nullptr; }
        if (m_ready) { CloseHandle(m_ready); m_ready = nullptr; }
    }

    NamedFrameConsumer::SlotRead NamedFrameConsumer::Read(NamedFrameInfo& frame)
    {
        if (!m_slot || m_slot->Version != kNamedFrameVersion || m_slot->SessionId != m_session ||
            m_slot->MonitorIndex != kPrimaryCaptureConnector || m_slot->Reserved) return SlotRead::Invalid;
        if (!ReadNamedFrame(m_slot, frame)) return SlotRead::Busy;
        if (!m_lastObserved.FrameId && EmptyNamedFrame(frame)) return SlotRead::Empty;
        if (!m_rejectedTexture.empty() && FrameTextureNameView(frame, m_ns) == std::string_view(m_rejectedTexture))
            return SlotRead::Invalid;
        return ObserveNamedFrame(frame, m_lastObserved, m_lastAcquiredFrame, m_ns) == NamedFrameAvailability::Invalid ?
            SlotRead::Invalid : SlotRead::Valid;
    }

    NamedFrameConsumer::Wait NamedFrameConsumer::WaitFrame(DWORD timeout)
    {
        if (!m_ready) return Wait::Error;
        // The event is only a hint: another reader may consume it. Recheck
        // both availability and invalidation even without a wakeup. Before
        // the first acquisition, an empty slot may still be initializing.
        const auto started = GetTickCount64();
        for (;;)
        {
            NamedFrameInfo latest{};
            const auto read = Read(latest);
            if (read == SlotRead::Invalid) return Wait::Error;
            if (read == SlotRead::Valid && IsNewNamedFrame(latest, m_lastAcquiredFrame)) return Wait::Frame;
            const auto slice = NamedFrameWaitSlice(started, GetTickCount64(), timeout);
            if (!slice) return Wait::Timeout;
            const auto wait = WaitForSingleObject(m_ready, slice);
            if (wait != WAIT_OBJECT_0 && wait != WAIT_TIMEOUT) return Wait::Error;
        }
    }

    bool NamedFrameConsumer::OpenTexture(const NamedFrameInfo& frame)
    {
        const auto name = FrameTextureNameView(frame, m_ns);
        if (name.empty()) return false;
        if (m_texture && name == std::string_view(m_textureName)) return true;
        if (!m_openRetry.Due(name, GetTickCount64())) return false;
        m_mutex.Reset(); m_texture.Reset(); m_textureName.clear();
        ComPtr<ID3D11Texture2D> tex;
        ComPtr<IDXGIKeyedMutex> mutex;
        if (FAILED(m_device->OpenSharedResourceByName(std::wstring(name.begin(), name.end()).c_str(), DXGI_SHARED_RESOURCE_READ, IID_PPV_ARGS(&tex))) ||
            FAILED(tex.As(&mutex)))
        {
            m_openRetry.Failed(name, GetTickCount64());
            return false;
        }
        m_textureName.assign(name.data(), name.size());
        m_texture = tex; m_mutex = mutex; m_openRetry.Reset();
        return true;
    }

    bool NamedFrameConsumer::Acquire(DWORD timeout, ID3D11Texture2D** texture, NamedFrameInfo* info, bool consume)
    {
        if (!texture || !info || m_held) return false;
        *texture = nullptr;
        NamedFrameInfo before{}, now{};
        if (Read(before) != SlotRead::Valid || !IsNewNamedFrame(before, m_lastAcquiredFrame) || !OpenTexture(before)) return false;
        const HRESULT hr = m_mutex->AcquireSync(0, timeout);
        if (hr != S_OK)
        {
            // WAIT_TIMEOUT is ordinary contention. WAIT_ABANDONED and all
            // other failures make this resource unsafe to reopen or reuse.
            if (hr != static_cast<HRESULT>(WAIT_TIMEOUT)) RejectTexture();
            return false;
        }
        m_held = true;
        if (Read(now) != SlotRead::Valid || !IsNewNamedFrame(now, m_lastAcquiredFrame) ||
            !NamedFrameFollows(now, before, m_ns) || !SameNamedTexture(before, now, m_ns)) { Release(); return false; }
        D3D11_TEXTURE2D_DESC desc{};
        m_texture->GetDesc(&desc);
        LARGE_INTEGER qpc{};
        if (!QueryPerformanceCounter(&qpc) || now.QpcPresent > static_cast<uint64_t>(qpc.QuadPart) ||
            desc.Width != now.Width || desc.Height != now.Height || static_cast<uint32_t>(desc.Format) != now.DxgiFormat ||
            desc.MipLevels != 1 || desc.ArraySize != 1 || desc.SampleDesc.Count != 1)
        { Release(); return false; }
        *texture = m_texture.Get(); (*texture)->AddRef(); *info = now;
        if (consume) m_lastAcquiredFrame = now.FrameId;
        return true;
    }

    bool NamedFrameConsumer::AcquireInitial(DWORD timeout, ID3D11Texture2D** texture, NamedFrameInfo* info)
    {
        if (!texture || !info || m_held) return false;
        *texture = nullptr;
        *info = {};
        const auto started = GetTickCount64();
        for (;;)
        {
            const auto state = WaitFrame(0);
            if (state == Wait::Error) return false;
            if (state == Wait::Frame && Acquire(0, texture, info, false)) return true;
            // A ready descriptor can remain signaled while its mutex is busy.
            // Sleep instead of spinning on that descriptor or the ready event.
            const auto slice = NamedFrameWaitSlice(started, GetTickCount64(), timeout);
            if (!slice) return false;
            Sleep(slice);
            if (!NamedFrameWaitSlice(started, GetTickCount64(), timeout)) return false;
        }
    }

    void NamedFrameConsumer::RejectTexture()
    {
        m_rejectedTexture = std::move(m_textureName);
        m_textureName.clear();
        m_mutex.Reset(); m_texture.Reset();
    }

    bool NamedFrameConsumer::Release()
    {
        if (!m_held) return true;
        m_held = false;
        if (m_mutex->ReleaseSync(0) == S_OK) return true;
        RejectTexture();
        return false;
    }
}
