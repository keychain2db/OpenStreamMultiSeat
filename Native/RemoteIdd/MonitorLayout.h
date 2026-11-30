// MonitorLayout.h — bounded horizontal extended-desktop layout, independent of IddCx.
#pragma once
#include <cstdint>
#include <cstddef>

namespace osms::ridd {

constexpr std::size_t kMonitorCapacity = 2;

struct MonitorGeometry
{
    uint32_t Width, Height, RefreshHz, Scale;
};

struct MonitorPlacement
{
    int32_t X, Y;
    MonitorGeometry Geometry;
};

inline bool IsMonitorGeometryValid(const MonitorGeometry& m) noexcept
{
    return m.Width >= 640 && m.Width <= 7680 && m.Height >= 360 && m.Height <= 4320 &&
           m.RefreshHz >= 24 && m.RefreshHz <= 1000 && m.Scale >= 100 && m.Scale <= 500;
}

// Keep the primary at the origin. A second display has its own mode, not a crop
// of the primary. Validate the entire layout before exposing any output paths.
inline bool BuildHorizontalLayout(const MonitorGeometry* modes, std::size_t count,
                                  MonitorPlacement (&out)[kMonitorCapacity]) noexcept
{
    if (!modes || count == 0 || count > kMonitorCapacity) return false;
    MonitorPlacement pending[kMonitorCapacity]{};
    int32_t x = 0;
    for (std::size_t i = 0; i < count; ++i)
    {
        const auto& m = modes[i];
        if (!IsMonitorGeometryValid(m)) return false;
        pending[i] = { x, 0, m };
        x += static_cast<int32_t>(m.Width);
    }
    for (std::size_t i = 0; i < kMonitorCapacity; ++i) out[i] = pending[i];
    return true;
}

// Remember the last successfully submitted request, not the current Windows
// desktop. A repeated provider notification must not reset user placement.
// The caller serializes submissions and clears this state before an attempt
// because a failed update may have partially changed the native topology.
class SubmittedMonitorLayout
{
public:
    bool Matches(const MonitorGeometry* modes, std::size_t count) const noexcept
    {
        if (!modes || !count || count != m_count || count > kMonitorCapacity) return false;
        for (std::size_t i = 0; i < count; ++i)
        {
            const auto& a = modes[i];
            const auto& b = m_modes[i];
            if (a.Width != b.Width || a.Height != b.Height ||
                a.RefreshHz != b.RefreshHz || a.Scale != b.Scale) return false;
        }
        return true;
    }

    void Clear() noexcept { m_count = 0; }

    void Remember(const MonitorGeometry* modes, std::size_t count) noexcept
    {
        Clear();
        if (!modes || !count || count > kMonitorCapacity) return;
        for (std::size_t i = 0; i < count; ++i)
            if (!IsMonitorGeometryValid(modes[i])) return;
        for (std::size_t i = 0; i < count; ++i) m_modes[i] = modes[i];
        m_count = count;
    }

private:
    MonitorGeometry m_modes[kMonitorCapacity]{};
    std::size_t m_count = 0;
};

} // namespace osms::ridd
