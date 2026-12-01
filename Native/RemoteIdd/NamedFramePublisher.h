// Experimental v3 producer. Provisioned channels require an authenticated admission.
#pragma once
#include "NamedFrameSlot.h"
#include "NamedTextureShare.h"
#include "CaptureAdmission.h"

namespace osms::ridd
{
    class NamedFramePublisher
    {
    public:
        NamedFramePublisher() = default;
        ~NamedFramePublisher();
        NamedFramePublisher(const NamedFramePublisher&) = delete;
        NamedFramePublisher& operator=(const NamedFramePublisher&) = delete;
        // The driver uses Global with a live, authenticated SYSTEM grant.
        // Synthetic GPU fixtures use the same contract in the Local namespace.
        bool OpenProvisioned(const CaptureAdmission& grant, const wchar_t* ns = L"Global\\");
        bool IsOpen() const { return m_slot != nullptr; }
        const std::string& ChannelId() const { return m_id; }
        // Texture must be a new NT-handle/keyed-mutex resource, owned by the producer.
        bool SetProvisionedTexture(ID3D11Texture2D* texture);
        void ClearTexture();
        // Caller must hold the texture mutex until after Publish; signal only after releasing it.
        bool Publish(uint64_t qpc, uint32_t refreshNumer, uint32_t refreshDenom);
        bool SignalReady();
        void Close();
    private:
        bool OpenChannel(uint32_t session, std::string id, const std::wstring& sid, const wchar_t* ns);
        std::wstring m_provisionedSid;
        HANDLE m_map = nullptr, m_ready = nullptr;
        NamedFrameSlot* m_slot = nullptr;
        std::string m_id;
        std::wstring m_ns;
        NamedTextureShare m_share;
        Microsoft::WRL::ComPtr<ID3D11Texture2D> m_texture;
        uint64_t m_frameId = 0;
    };
}
