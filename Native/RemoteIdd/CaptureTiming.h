// Monotonic cadence for qualification capture health checks and retries.
#pragma once
#include <cstdint>

namespace osms::ridd
{
    constexpr uint64_t kCaptureHealthIntervalMs = 250;

    class CaptureInterval
    {
    public:
        bool Due(uint64_t now, uint64_t interval = kCaptureHealthIntervalMs) noexcept
        {
            if (m_started && now >= m_last && now - m_last < interval) return false;
            m_started = true;
            m_last = now;
            return true;
        }
        void Reset() noexcept { m_started = false; }
    private:
        uint64_t m_last = 0;
        bool m_started = false;
    };
}
