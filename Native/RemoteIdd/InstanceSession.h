// InstanceSession.h — extract the decimal TS session suffix from the PnP instance ID.
#pragma once
#include <cstdint>
#include <string_view>

namespace osms::ridd
{
    enum class InstanceSessionResult { Missing, Valid, Invalid };

    inline InstanceSessionResult ParseInstanceSession(std::wstring_view id, uint32_t& session) noexcept
    {
        session = 0;
        constexpr std::wstring_view marker = L"&SESSIONID_";
        for (size_t i = 0; i + marker.size() <= id.size(); ++i)
        {
            size_t n = 0;
            for (; n < marker.size(); ++n)
            {
                wchar_t c = id[i + n];
                if (c >= L'a' && c <= L'z') c -= L'a' - L'A';
                if (c != marker[n]) break;
            }
            if (n != marker.size()) continue;

            // The marker must be followed by a nonzero decimal integer at the end.
            // Reject partial conversions, signs, duplicate suffixes and overflow.
            uint32_t value = 0;
            for (size_t j = i + n; j < id.size(); ++j)
            {
                wchar_t c = id[j];
                if (c < L'0' || c > L'9') return InstanceSessionResult::Invalid;
                auto digit = static_cast<uint32_t>(c - L'0');
                if (value > (UINT32_MAX - digit) / 10) return InstanceSessionResult::Invalid;
                value = value * 10 + digit;
            }
            if (!value) return InstanceSessionResult::Invalid;
            session = value;
            return InstanceSessionResult::Valid;
        }
        return InstanceSessionResult::Missing;
    }
}
