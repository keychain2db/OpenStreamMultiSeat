// Resource-specific GPU transport for authenticated primary capture qualification.
#pragma once
#include <windows.h>
#include <d3d11_1.h>
#include <wrl/client.h>
#include "NamedTextureName.h"

namespace osms::ridd
{
    class NamedTextureShare
    {
    public:
        NamedTextureShare() = default;
        ~NamedTextureShare();
        NamedTextureShare(const NamedTextureShare&) = delete;
        NamedTextureShare& operator=(const NamedTextureShare&) = delete;

        void Close();
        const std::wstring& Name() const { return m_name; }

    private:
        friend class NamedFramePublisher;
        // Only an already authenticated admission may reach this helper.
        bool CreateForLogonSid(ID3D11Texture2D* texture, const std::wstring& sid, const wchar_t* ns);
        HANDLE m_handle = nullptr;
        std::wstring m_name;
    };
}
