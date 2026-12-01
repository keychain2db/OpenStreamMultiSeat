// Private, post-admission retry metadata. Not a wire contract.
#pragma once
#include "NamedFrameContract.h"
#include "CommittedCaptureMode.h"
#include <cstring>

namespace osms::ridd
{
    // Limit the optional extra texture to 128 MiB (including 8K SDR).
    constexpr uint64_t kDeferredFrameMaxBytes = 128ull * 1024 * 1024;
    inline bool CanDeferFrame(uint32_t width, uint32_t height) noexcept
    {
        return width && height && width <= 16384 && height <= 16384 &&
            uint64_t(width) * height * 4 <= kDeferredFrameMaxBytes;
    }

    struct DeferredCaptureFrame
    {
        char Channel[32]{};
        uint64_t Qpc = 0;
        CaptureModeSnapshot Mode{};

        bool Remember(std::string_view channel, uint64_t qpc, const CaptureModeSnapshot& mode) noexcept
        {
            *this = {};
            if (!ValidChannelId(channel) || !qpc || !mode.Active() || !ValidCaptureMode(mode.Mode)) return false;
            std::memcpy(Channel, channel.data(), sizeof(Channel));
            Qpc = qpc; Mode = mode;
            return true;
        }
        bool Matches(std::string_view channel) const noexcept
        {
            return Qpc && channel == std::string_view(Channel, sizeof(Channel));
        }
    };
}
