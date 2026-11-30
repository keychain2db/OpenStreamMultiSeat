// LoopbackAddress.h — classify socket address bytes in network order.
#pragma once
#include <cstddef>
#include <cstdint>

namespace osms::rds {

inline bool IsLoopbackAddress(const unsigned char* address, std::size_t size) noexcept
{
    if (!address) return false;
    if (size == 4) return address[0] == 127;
    if (size != 16) return false;
    for (std::size_t i = 0; i < 15; ++i)
        if (address[i] != 0) return false;
    return address[15] == 1;
}

} // namespace osms::rds
