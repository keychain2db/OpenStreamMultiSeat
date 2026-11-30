#include "NamedTextureShare.h"
#include <dxgi1_2.h>
#include <sddl.h>
#include <bcrypt.h>
#include <utility>

using namespace Microsoft::WRL;
namespace osms::ridd {

NamedTextureShare::~NamedTextureShare() { Close(); }

void NamedTextureShare::Close()
{
    if (m_handle) { CloseHandle(m_handle); m_handle = nullptr; }
    m_name.clear();
}

bool NamedTextureShare::CreateForLogonSid(ID3D11Texture2D* texture, const std::wstring& sid, const wchar_t* ns)
{
    if (!texture || !ns || m_handle || sid.empty()) return false;
    TextureNonce nonce{};
    if (BCryptGenRandom(nullptr, nonce.data(), static_cast<ULONG>(nonce.size()),
                        BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0) return false;
    auto name = MakeTextureName(ns, nonce);
    if (name.empty()) return false;

    // Producer identities retain control; the verified logon can only open the
    // resource for reading. No account-wide, Everyone or Administrators ACE.
    const auto sddl = L"D:P(A;;GA;;;SY)(A;;GA;;;LS)(A;;0x80000000;;;" + sid + L")";
    ComPtr<IDXGIResource1> resource;
    if (FAILED(texture->QueryInterface(IID_PPV_ARGS(&resource)))) return false;
    PSECURITY_DESCRIPTOR sd = nullptr;
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.c_str(), SDDL_REVISION_1, &sd, nullptr))
        return false;
    SECURITY_ATTRIBUTES sa = { sizeof(sa), sd, FALSE };
    HANDLE handle = nullptr;
    const HRESULT hr = resource->CreateSharedHandle(&sa, DXGI_SHARED_RESOURCE_READ, name.c_str(), &handle);
    LocalFree(sd);
    if (FAILED(hr) || !handle)
    {
        if (handle) CloseHandle(handle);
        return false; // no insecure unnamed/handle-table fallback, including collision
    }
    m_handle = handle;
    m_name = std::move(name);
    return true;
}

} // namespace osms::ridd
