// Portable extended-desktop geometry tests; no WDK or graphics device required.
#include "../MonitorLayout.h"
#include <cstdio>
#include <cstring>
#include <initializer_list>

using namespace osms::ridd;

int main()
{
    MonitorGeometry modes[] = {{2560, 1440, 144, 125}, {1920, 1080, 60, 100}};
    MonitorPlacement paths[kMonitorCapacity]{};
    if (!BuildHorizontalLayout(modes, 1, paths) || paths[0].X || paths[0].Y ||
        paths[0].Geometry.Width != 2560 || paths[1].Geometry.Width != 0) return 1;
    if (!BuildHorizontalLayout(modes, 2, paths) || paths[0].X || paths[0].Y ||
        paths[1].X != 2560 || paths[1].Y || paths[1].Geometry.Width != 1920 ||
        paths[1].Geometry.Height != 1080 || paths[1].Geometry.RefreshHz != 60 ||
        paths[0].Geometry.RefreshHz != 144 || paths[0].Geometry.Scale != 125 ||
        paths[1].Geometry.Scale != 100) return 2;
    modes[0] = {7680, 4320, 1000, 500};
    modes[1] = {640, 360, 24, 100};
    if (!BuildHorizontalLayout(modes, 2, paths) || paths[1].X != 7680) return 3;
    MonitorPlacement before[kMonitorCapacity];
    std::memcpy(before, paths, sizeof(paths));
    if (BuildHorizontalLayout(nullptr, 2, paths) || BuildHorizontalLayout(modes, 0, paths) ||
        BuildHorizontalLayout(modes, 3, paths)) return 4;
    const MonitorGeometry invalid[] = {
        {639, 360, 24, 100}, {7681, 360, 24, 100}, {640, 359, 24, 100},
        {640, 4321, 24, 100}, {640, 360, 23, 100}, {640, 360, 1001, 100},
        {640, 360, 24, 99}, {640, 360, 24, 501}, {UINT32_MAX, 360, 24, 100},
    };
    for (const auto& bad : invalid)
    {
        modes[1] = bad;
        if (BuildHorizontalLayout(modes, 2, paths) || std::memcmp(paths, before, sizeof(paths))) return 5;
    }
    modes[1] = {1920, 1080, 60, 100};
    SubmittedMonitorLayout submitted;
    if (submitted.Matches(modes, 2)) return 6;
    submitted.Remember(modes, 2);
    if (!submitted.Matches(modes, 2) || submitted.Matches(modes, 1)) return 7;
    const auto original = modes[1];
    for (const auto& changed : {MonitorGeometry{1280, 1080, 60, 100},
                                MonitorGeometry{1920, 720, 60, 100},
                                MonitorGeometry{1920, 1080, 120, 100},
                                MonitorGeometry{1920, 1080, 60, 125}})
    {
        modes[1] = changed;
        if (submitted.Matches(modes, 2)) return 8;
    }
    modes[1] = original;
    if (!submitted.Matches(modes, 2)) return 9;
    submitted.Clear(); // partial failure or a new adapter must allow retry
    if (submitted.Matches(modes, 2)) return 10;
    submitted.Remember(modes, 1);
    if (!submitted.Matches(modes, 1) || submitted.Matches(modes, 2)) return 11;
    submitted.Remember(nullptr, 1);
    if (submitted.Matches(modes, 1)) return 12;
    // Both monitors may use the maximum supported geometry independently.
    modes[0] = modes[1] = {7680, 4320, 1000, 500};
    if (!BuildHorizontalLayout(modes, 2, paths) || paths[1].X != 7680 ||
        paths[1].Geometry.Width != 7680) return 13;
    // A single-monitor submission after a dual-monitor one must clear the old path.
    if (!BuildHorizontalLayout(modes, 1, paths) || paths[1].X || paths[1].Y ||
        paths[1].Geometry.Width || paths[1].Geometry.Height ||
        paths[1].Geometry.RefreshHz || paths[1].Geometry.Scale) return 14;
    std::memcpy(before, paths, sizeof(paths));
    if (BuildHorizontalLayout(nullptr, 1, paths) || BuildHorizontalLayout(modes, 0, paths) ||
        BuildHorizontalLayout(modes, kMonitorCapacity + 1, paths) ||
        std::memcmp(paths, before, sizeof(paths))) return 15;
    // Invalid requests at either connector must not mutate published geometry
    // or become a remembered successful submission.
    const MonitorGeometry valid = {640, 360, 24, 100};
    for (std::size_t connector = 0; connector < kMonitorCapacity; ++connector)
    {
        for (const auto& bad : invalid)
        {
            modes[0] = modes[1] = valid;
            submitted.Remember(modes, 2);
            if (!submitted.Matches(modes, 2)) return 16;
            modes[connector] = bad;
            if (BuildHorizontalLayout(modes, 2, paths) ||
                std::memcmp(paths, before, sizeof(paths))) return 17;
            submitted.Remember(modes, 2);
            if (submitted.Matches(modes, 2)) return 18;
            modes[connector] = valid;
            if (submitted.Matches(modes, 2)) return 19;
        }
    }
    submitted.Remember(modes, 2);
    submitted.Remember(modes, kMonitorCapacity + 1);
    if (submitted.Matches(modes, 2)) return 20;
    submitted.Remember(modes, 2);
    submitted.Remember(modes, 0);
    if (submitted.Matches(modes, 2)) return 21;
    submitted.Remember(modes, 2);
    if (!submitted.Matches(modes, 2)) return 22;
    std::puts("PASS: extended layouts, bounds, atomic rejection and idempotent submissions.");
    return 0;
}
