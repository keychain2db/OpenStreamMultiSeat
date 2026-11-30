// Internal committed target mode identity. Not a wire contract.
#pragma once
#include <cstdint>
#include <numeric>

namespace osms::ridd
{
    struct CommittedCaptureMode
    {
        uint32_t Width = 0, Height = 0, RefreshNumer = 0, RefreshDenom = 0;
        bool Active() const noexcept { return Width && Height && RefreshNumer && RefreshDenom; }
    };
    inline bool SameCaptureMode(const CommittedCaptureMode& a, const CommittedCaptureMode& b) noexcept
    {
        return a.Width == b.Width && a.Height == b.Height &&
            a.RefreshNumer == b.RefreshNumer && a.RefreshDenom == b.RefreshDenom;
    }
    inline bool ValidCaptureMode(const CommittedCaptureMode& mode) noexcept
    {
        return SameCaptureMode(mode, {}) || (mode.Active() && mode.Width <= 16384 && mode.Height <= 16384 &&
            mode.RefreshNumer >= mode.RefreshDenom && uint64_t(mode.RefreshNumer) <= uint64_t(mode.RefreshDenom) * 1000);
    }
    // IddCx reports the target's VSync and its desktop update divider. Keep
    // the exact reduced ratio, rather than the requested integer refresh.
    inline bool MakeCommittedCaptureMode(uint32_t width, uint32_t height, uint32_t numer,
                                         uint32_t denom, uint32_t divider, CommittedCaptureMode& out) noexcept
    {
        if (!width || !height || !numer || !denom || !divider) return false;
        const uint64_t divisor = uint64_t(denom) * divider;
        const auto gcd = std::gcd(uint64_t(numer), divisor);
        if (divisor / gcd > UINT32_MAX) return false;
        const CommittedCaptureMode next{width, height, uint32_t(numer / gcd), uint32_t(divisor / gcd)};
        if (!ValidCaptureMode(next)) return false;
        out = next;
        return true;
    }
    struct CaptureModeSnapshot
    {
        CommittedCaptureMode Mode{};
        uint64_t Epoch = 0;
        bool Active() const noexcept { return Epoch && Mode.Active(); }
    };
}
