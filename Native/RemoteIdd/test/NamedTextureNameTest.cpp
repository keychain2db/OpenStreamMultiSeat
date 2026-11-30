#include "../NamedTextureName.h"
#include <cstdio>
#include <set>

using namespace osms::ridd;
int main()
{
    TextureNonce nonce{};
    nonce[0] = 0xab;
    nonce[15] = 0xff;
    const auto name = MakeTextureName(L"Global\\", nonce);
    if (name != L"Global\\OsmsRiddTexture-ab0000000000000000000000000000ff" ||
        !IsTextureName(name, L"Global\\") || IsTextureName(name, L"Local\\") ||
        !MakeTextureName(L"Other\\", nonce).empty() || IsTextureName(name, L"Other\\") ||
        IsTextureName(name + L"0", L"Global\\") || IsTextureName(name.substr(0, name.size()-1), L"Global\\")) return 1;
    auto bad = name;
    bad.back() = L'\\';
    if (IsTextureName(bad, L"Global\\")) return 2;
    bad.back() = L'\0';
    if (IsTextureName(bad, L"Global\\")) return 3;
    std::set<std::wstring> names;
    for (unsigned i = 0; i < 256; ++i)
    {
        nonce[1] = static_cast<uint8_t>(i);
        for (auto ns : {L"Global\\", L"Local\\"})
        {
            auto n = MakeTextureName(ns, nonce);
            if (!IsTextureName(n, ns) || !names.insert(n).second) return 4;
        }
    }
    std::printf("PASS: %zu distinct resource names; invalid namespace, suffix and length rejected.\n", names.size());
    return 0;
}
