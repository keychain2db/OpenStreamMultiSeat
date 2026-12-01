// Experimental v3 consumer: opens only a resource-specific name from a provisioned channel.
#pragma once
#include <windows.h>
#include <d3d11_1.h>
#include <wrl/client.h>
#include "NamedFrameSlot.h"

namespace osms::ridd
{
    class NamedFrameConsumer
    {
    public:
        enum class Wait { Frame, Timeout, Error };
        NamedFrameConsumer(Microsoft::WRL::ComPtr<ID3D11Device> device, uint32_t session,
                           std::string channelId, const wchar_t* ns = L"Global\\");
        ~NamedFrameConsumer();
        NamedFrameConsumer(const NamedFrameConsumer&) = delete;
        NamedFrameConsumer& operator=(const NamedFrameConsumer&) = delete;
        bool Open();
        void Close();
        Wait WaitFrame(DWORD timeout);
        bool Acquire(DWORD timeout, ID3D11Texture2D** texture, NamedFrameInfo* info, bool consume = true);
        // Startup-only non-consuming probe. Retry ordinary contention and
        // unavailable textures within one budget; never wait while holding a mutex.
        bool AcquireInitial(DWORD timeout, ID3D11Texture2D** texture, NamedFrameInfo* info);
        // A failed release makes the current shared resource unusable.
        bool Release();
    private:
        enum class SlotRead { Invalid, Empty, Busy, Valid };
        SlotRead Read(NamedFrameInfo& frame);
        bool OpenTexture(const NamedFrameInfo& frame);
        void RejectTexture();
        Microsoft::WRL::ComPtr<ID3D11Device1> m_device;
        const uint32_t m_session;
        const std::string m_id;
        const std::wstring m_ns;
        HANDLE m_map = nullptr, m_ready = nullptr;
        const NamedFrameSlot* m_slot = nullptr;
        Microsoft::WRL::ComPtr<ID3D11Texture2D> m_texture;
        Microsoft::WRL::ComPtr<IDXGIKeyedMutex> m_mutex;
        std::string m_textureName, m_rejectedTexture;
        NamedTextureOpenRetry m_openRetry;
        uint64_t m_lastAcquiredFrame = 0;
        NamedFrameInfo m_lastObserved{};
        bool m_held = false;
    };
}
