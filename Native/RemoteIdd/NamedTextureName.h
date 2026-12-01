// Random resource names identify the shared primary capture texture.
// A name is not an authorization credential: access must also be scoped to the
// verified logon SID and the name must arrive over an authenticated channel.
#pragma once
#include <array>
#include <cstdint>
#include <string>
#include <string_view>

namespace osms::ridd
{
    using TextureNonce = std::array<uint8_t, 16>;

    inline std::wstring MakeTextureName(std::wstring_view ns, const TextureNonce& nonce)
    {
        if (ns != L"Global\\" && ns != L"Local\\") return {};
        constexpr wchar_t hex[] = L"0123456789abcdef";
        std::wstring name(ns);
        name += L"OsmsRiddTexture-";
        for (auto byte : nonce)
        {
            name += hex[byte >> 4];
            name += hex[byte & 15];
        }
        return name;
    }

    inline bool IsTextureName(std::wstring_view name, std::wstring_view ns) noexcept
    {
        constexpr std::wstring_view prefix = L"OsmsRiddTexture-";
        if ((ns != L"Global\\" && ns != L"Local\\") ||
            name.size() != ns.size() + prefix.size() + 32 ||
            name.substr(0, ns.size()) != ns || name.substr(ns.size(), prefix.size()) != prefix)
            return false;
        for (wchar_t c : name.substr(ns.size() + prefix.size()))
            if (!((c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'f'))) return false;
        return true;
    }
}
