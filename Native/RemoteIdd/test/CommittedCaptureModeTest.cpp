// Portable exact refresh-ratio and geometry tests; no display device needed.
#include "../CommittedCaptureMode.h"
#include <cstdio>
#include <limits>

using namespace osms::ridd;

int main()
{
    constexpr auto max = std::numeric_limits<uint32_t>::max();
    CommittedCaptureMode mode{};
    if (!ValidCaptureMode(mode) || mode.Active()) return 1;
    if (!MakeCommittedCaptureMode(1920, 1080, 60000, 1001, 2, mode) ||
        !SameCaptureMode(mode, {1920, 1080, 30000, 1001})) return 2;
    if (!MakeCommittedCaptureMode(7680, 4320, 120000, 1001, 2, mode) ||
        !SameCaptureMode(mode, {7680, 4320, 60000, 1001})) return 3;
    // Large input ratios must be reduced before storing their exact value.
    if (!MakeCommittedCaptureMode(16384, 16384, max, max, 1, mode) ||
        !SameCaptureMode(mode, {16384, 16384, 1, 1})) return 4;
    if (!MakeCommittedCaptureMode(1920, 1080, 4000000000u, 2000000000u, 2, mode) ||
        !SameCaptureMode(mode, {1920, 1080, 1, 1})) return 5;
    if (!MakeCommittedCaptureMode(1920, 1080, 1000000, 1000, 1, mode) ||
        !SameCaptureMode(mode, {1920, 1080, 1000, 1})) return 6;
    const auto before = mode;
    struct Input { uint32_t Width, Height, Numer, Denom, Divider; };
    const Input invalid[] = {
        {0, 1080, 60, 1, 1}, {1920, 0, 60, 1, 1},
        {1920, 1080, 0, 1, 1}, {1920, 1080, 60, 0, 1},
        {1920, 1080, 60, 1, 0}, {16385, 1080, 60, 1, 1},
        {1920, 16385, 60, 1, 1}, {1920, 1080, 1, 2, 1},
        {1920, 1080, 1001, 1, 1}, {1920, 1080, max, max, max},
        {1920, 1080, max, max - 1, 2},
    };
    for (const auto& i : invalid)
        if (MakeCommittedCaptureMode(i.Width, i.Height, i.Numer, i.Denom, i.Divider, mode) ||
            !SameCaptureMode(mode, before)) return 7;
    if (ValidCaptureMode({1920, 1080, 60, 0}) || ValidCaptureMode({0, 1080, 60, 1})) return 8;
    const CaptureModeSnapshot inactive{before, 0}, active{before, 1}, cleared{{}, 1};
    if (inactive.Active() || !active.Active() || cleared.Active()) return 9;
    std::puts("PASS: exact committed refresh ratios, geometry boundaries and atomic rejection.");
}
