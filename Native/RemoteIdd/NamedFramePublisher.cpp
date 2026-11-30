#include "NamedFramePublisher.h"
#include <sddl.h>
#include <algorithm>
#include <utility>

namespace osms::ridd
{
    NamedFramePublisher::~NamedFramePublisher() { Close(); }

    bool NamedFramePublisher::OpenProvisioned(const CaptureAdmission& grant, const wchar_t* ns)
    {
        if (m_slot || !ValidAdmission(grant, grant.SessionId, grant.MonitorCount))
            return false;
        const auto sid = L"S-1-5-5-" + std::to_wstring(grant.LogonSidHigh) + L"-" + std::to_wstring(grant.LogonSidLow);
        if (!OpenChannel(grant.SessionId, std::string(grant.Channel, 32), sid, ns))
            return false;
        m_provisionedSid = sid;
        return true;
    }

    bool NamedFramePublisher::OpenChannel(uint32_t session, std::string id,
                                           const std::wstring& sid, const wchar_t* ns)
    {
        if (m_slot || !session || !ns || !ValidChannelId(id)) return false;
        const auto slotName = ChannelObjectName(ns, id, false);
        const auto readyName = ChannelObjectName(ns, id, true);
        if (slotName.empty() || readyName.empty()) return false;

        // Separate access rights: section read, event SYNCHRONIZE and READ_CONTROL
        // for owner verification. No write or event-signal permission.
        const auto prefix = std::wstring(L"D:P(A;;GA;;;SY)(A;;GA;;;LS)(A;;");
        const auto mappingAcl = prefix + L"0x20004;;;" + sid + L")";
        const auto eventAcl = prefix + L"0x120000;;;" + sid + L")";
        PSECURITY_DESCRIPTOR mappingSd = nullptr, eventSd = nullptr;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(mappingAcl.c_str(), SDDL_REVISION_1, &mappingSd, nullptr))
            return false;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(eventAcl.c_str(), SDDL_REVISION_1, &eventSd, nullptr))
        { LocalFree(mappingSd); return false; }
        SECURITY_ATTRIBUTES msa{sizeof(msa), mappingSd, FALSE}, esa{sizeof(esa), eventSd, FALSE};
        SetLastError(ERROR_SUCCESS);
        m_map = CreateFileMappingW(INVALID_HANDLE_VALUE, &msa, PAGE_READWRITE, 0,
                                   sizeof(NamedFrameSlot), slotName.c_str());
        const bool newMap = m_map && GetLastError() != ERROR_ALREADY_EXISTS;
        bool newEvent = false;
        if (newMap)
        {
            SetLastError(ERROR_SUCCESS);
            m_ready = CreateEventW(&esa, FALSE, FALSE, readyName.c_str());
            newEvent = m_ready && GetLastError() != ERROR_ALREADY_EXISTS;
        }
        LocalFree(mappingSd);
        LocalFree(eventSd);
        if (newEvent)
            m_slot = static_cast<NamedFrameSlot*>(MapViewOfFile(m_map, FILE_MAP_WRITE, 0, 0, sizeof(NamedFrameSlot)));
        if (!m_slot) { Close(); return false; }
        m_id = std::move(id);
        m_ns = ns;
        m_slot->SessionId = session;
        m_slot->MonitorIndex = kPrimaryCaptureConnector;
        MemoryBarrier();
        m_slot->Version = kNamedFrameVersion;
        return true;
    }

    void NamedFramePublisher::ClearTexture()
    {
        if (m_slot && m_texture) { PublishNamedFrame(m_slot, {}); SignalReady(); }
        m_share.Close(); m_texture.Reset();
    }

    bool NamedFramePublisher::SetProvisionedTexture(ID3D11Texture2D* texture)
    {
        if (!m_slot || m_provisionedSid.empty() || !texture) return false;
        D3D11_TEXTURE2D_DESC desc{};
        texture->GetDesc(&desc);
        if (desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM || !desc.Width || !desc.Height ||
            desc.Width > 16384 || desc.Height > 16384 || desc.MipLevels != 1 || desc.ArraySize != 1 ||
            desc.SampleDesc.Count != 1) return false;
        PublishNamedFrame(m_slot, {});
        m_share.Close();
        m_texture.Reset();
        if (!m_share.CreateForLogonSid(texture, m_provisionedSid, m_ns.c_str())) return false;
        m_texture = texture;
        return true;
    }

    bool NamedFramePublisher::Publish(uint64_t qpc, uint32_t refreshNumer, uint32_t refreshDenom)
    {
        if (!m_slot) return false;
        // The caller may already have copied pixels under the keyed mutex.
        // Never leave an older valid descriptor over those uncommitted pixels.
        // Invalidate before returning, while the caller still holds the mutex.
        if (!m_texture || m_frameId == UINT64_MAX)
        { PublishNamedFrame(m_slot, {}); return false; }
        D3D11_TEXTURE2D_DESC desc{};
        m_texture->GetDesc(&desc);
        NamedFrameInfo info{};
        info.FrameId = m_frameId + 1;
        info.QpcPresent = qpc;
        info.Width = desc.Width;
        info.Height = desc.Height;
        info.RefreshNumer = refreshNumer;
        info.RefreshDenom = refreshDenom;
        info.DxgiFormat = static_cast<uint32_t>(desc.Format);
        const auto& name = m_share.Name();
        if (name.size() >= sizeof(info.TextureName))
        { PublishNamedFrame(m_slot, {}); return false; }
        std::transform(name.begin(), name.end(), info.TextureName, [](wchar_t c) { return static_cast<char>(c); });
        if (!ValidNamedFrame(info, m_ns))
        { PublishNamedFrame(m_slot, {}); return false; }
        PublishNamedFrame(m_slot, info);
        m_frameId = info.FrameId;
        return true;
    }

    bool NamedFramePublisher::SignalReady() { return m_ready && SetEvent(m_ready); }

    void NamedFramePublisher::Close()
    {
        if (m_slot) { PublishNamedFrame(m_slot, {}); SignalReady(); UnmapViewOfFile(m_slot); m_slot = nullptr; }
        m_share.Close();
        m_texture.Reset();
        if (m_ready) { CloseHandle(m_ready); m_ready = nullptr; }
        if (m_map) { CloseHandle(m_map); m_map = nullptr; }
        m_id.clear(); m_ns.clear(); m_provisionedSid.clear(); m_frameId = 0;
    }
}
