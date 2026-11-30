// Portable socket classification; no Winsock or RDS required.
#include "../Provider/LoopbackAddress.h"
#include <cstdio>

using namespace osms::rds;

int main()
{
    const unsigned char local4[] = {127, 0, 0, 2};
    const unsigned char local4b[] = {127, 255, 255, 254};
    const unsigned char remote4[] = {192, 168, 1, 127};
    const unsigned char remote4b[] = {1, 0, 0, 127};
    unsigned char local6[16]{};
    local6[15] = 1;
    if (!IsLoopbackAddress(local4, 4) || !IsLoopbackAddress(local4b, 4) ||
        IsLoopbackAddress(remote4, 4) || IsLoopbackAddress(remote4b, 4) ||
        !IsLoopbackAddress(local6, 16) || IsLoopbackAddress(nullptr, 4) ||
        IsLoopbackAddress(local4, 3)) return 1;
    local6[15] = 0;
    if (IsLoopbackAddress(local6, 16)) return 2;
    local6[14] = 1;
    if (IsLoopbackAddress(local6, 16)) return 3;
    local6[14] = 0; local6[15] = 1; local6[0] = 0x20;
    if (IsLoopbackAddress(local6, 16)) return 4;
    std::puts("PASS: IPv4 and IPv6 loopback network bytes; reject reversed, remote and missing addresses.");
    return 0;
}
