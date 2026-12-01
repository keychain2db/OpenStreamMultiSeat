// Version 3 capture transport: no process IDs or process-local handles cross the boundary.
// Channel IDs are provisioned by a trusted producer, not discovered by session number.
#pragma once
#include <cstddef>
#include <cstdint>
#include <type_traits>
#include <string>
#include <string_view>
#include "NamedTextureName.h"

namespace osms::ridd
{
    constexpr uint32_t kNamedFrameVersion = 3;
    constexpr uint32_t kPrimaryCaptureConnector = 0;
    constexpr size_t kResourceNameCapacity = 64;

    inline bool ValidChannelId(std::string_view id) noexcept
    {
        if (id.size() != 32) return false;
        bool nonzero = false;
        for (char c : id)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            nonzero |= c != '0';
        }
        return nonzero;
    }

    inline std::wstring ChannelObjectName(std::wstring_view ns, std::string_view id, bool ready)
    {
        if ((ns != L"Global\\" && ns != L"Local\\") || !ValidChannelId(id)) return {};
        std::wstring name(ns);
        name += L"OsmsRiddChannel-";
        name.append(id.begin(), id.end());
        name += ready ? L"-Ready" : L"-Slot";
        return name;
    }

    struct NamedFrameInfo
    {
        uint64_t FrameId = 0;
        uint64_t QpcPresent = 0;
        uint32_t Width = 0, Height = 0;
        uint32_t RefreshNumer = 0, RefreshDenom = 0;
        uint32_t DxgiFormat = 0;
        uint32_t Reserved = 0;
        char TextureName[kResourceNameCapacity] = {};
    };
    // Size alone cannot detect same-size field reordering or changes to the
    // representation used by separately built producer and consumer binaries.
    static_assert(std::is_standard_layout_v<NamedFrameInfo> &&
        std::is_trivially_copyable_v<NamedFrameInfo>, "Named frame representation changed");
    static_assert(sizeof(NamedFrameInfo) == 104, "Named frame ABI changed");
    static_assert(offsetof(NamedFrameInfo, FrameId) == 0 &&
        offsetof(NamedFrameInfo, QpcPresent) == 8 &&
        offsetof(NamedFrameInfo, Width) == 16 &&
        offsetof(NamedFrameInfo, Height) == 20 &&
        offsetof(NamedFrameInfo, RefreshNumer) == 24 &&
        offsetof(NamedFrameInfo, RefreshDenom) == 28 &&
        offsetof(NamedFrameInfo, DxgiFormat) == 32 &&
        offsetof(NamedFrameInfo, Reserved) == 36 &&
        offsetof(NamedFrameInfo, TextureName) == 40, "Named frame field offsets changed");

    // An all-zero descriptor before the first frame is a startup state, not
    // a malformed descriptor. After observation the same state is invalidation.
    inline bool EmptyNamedFrame(const NamedFrameInfo& frame) noexcept
    {
        if (frame.FrameId || frame.QpcPresent || frame.Width || frame.Height ||
            frame.RefreshNumer || frame.RefreshDenom || frame.DxgiFormat || frame.Reserved) return false;
        for (char c : frame.TextureName) if (c) return false;
        return true;
    }

    // An auto-reset event may wake a different consumer. Poll the descriptor
    // within the caller's original wait budget, without extending that budget.
    inline uint32_t NamedFrameWaitSlice(uint64_t started, uint64_t now, uint32_t timeout) noexcept
    {
        if (now < started || now - started >= timeout) return 0;
        const auto remaining = timeout - static_cast<uint32_t>(now - started);
        return remaining < 16 ? remaining : 16;
    }

    // Validate the fixed-size wire field without allocating on the frame hot path.
    // Require a canonical zero-filled tail, not a second hidden string after NUL.
    inline std::string_view FrameTextureNameView(const NamedFrameInfo& frame, std::wstring_view ns) noexcept
    {
        const std::string_view prefix = ns == L"Global\\" ? "Global\\OsmsRiddTexture-" :
            ns == L"Local\\" ? "Local\\OsmsRiddTexture-" : "";
        if (prefix.empty()) return {};
        const size_t size = prefix.size() + 32;
        const std::string_view name(frame.TextureName, size);
        if (name.substr(0, prefix.size()) != prefix) return {};
        for (char c : name.substr(prefix.size()))
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return {};
        for (size_t i = size; i < kResourceNameCapacity; ++i)
            if (frame.TextureName[i]) return {};
        return name;
    }

    inline std::wstring FrameTextureName(const NamedFrameInfo& frame, std::wstring_view ns)
    {
        const auto name = FrameTextureNameView(frame, ns);
        return std::wstring(name.begin(), name.end());
    }

    inline bool ValidNamedFrame(const NamedFrameInfo& frame, std::wstring_view ns)
    {
        // The initial Apollo adapter supports SDR BGRA8 only (DXGI format 87).
        return frame.FrameId && frame.QpcPresent && frame.Width && frame.Height &&
            frame.Width <= 16384 && frame.Height <= 16384 && frame.DxgiFormat == 87 &&
            !frame.Reserved && frame.RefreshNumer && frame.RefreshDenom &&
            frame.RefreshNumer >= frame.RefreshDenom &&
            uint64_t(frame.RefreshNumer) <= uint64_t(frame.RefreshDenom) * 1000 &&
            !FrameTextureNameView(frame, ns).empty();
    }

    // Frame IDs increase over the lifetime of an admitted channel, even when
    // its texture changes. A probe must not consume the first frame.
    inline bool IsNewNamedFrame(const NamedFrameInfo& frame, uint64_t lastAcquired) noexcept
    {
        return frame.FrameId > lastAcquired;
    }

    // Non-consuming probes also observe frame identity. Repeating an idle
    // frame is legal, but reusing its sequence for different metadata is not.
    inline bool NamedFrameFollows(const NamedFrameInfo& frame, const NamedFrameInfo& previous,
                                  std::wstring_view ns)
    {
        if (!ValidNamedFrame(frame, ns) || frame.FrameId < previous.FrameId) return false;
        if (frame.FrameId > previous.FrameId) return true;
        return frame.QpcPresent == previous.QpcPresent && frame.Width == previous.Width &&
            frame.Height == previous.Height && frame.RefreshNumer == previous.RefreshNumer &&
            frame.RefreshDenom == previous.RefreshDenom && frame.DxgiFormat == previous.DxgiFormat &&
            frame.Reserved == previous.Reserved && FrameTextureNameView(frame, ns) == FrameTextureNameView(previous, ns);
    }

    enum class NamedFrameAvailability { Invalid, Idle, Fresh };

    inline NamedFrameAvailability ClassifyNamedFrame(const NamedFrameInfo& frame, const NamedFrameInfo& observed,
                                                     uint64_t consumed, std::wstring_view ns)
    {
        if (!NamedFrameFollows(frame, observed, ns) || frame.FrameId < consumed)
            return NamedFrameAvailability::Invalid;
        return IsNewNamedFrame(frame, consumed) ? NamedFrameAvailability::Fresh : NamedFrameAvailability::Idle;
    }

    // Observation of a stable valid descriptor is distinct from opening or
    // consuming its GPU texture. Remember it even if the next acquire fails.
    inline NamedFrameAvailability ObserveNamedFrame(const NamedFrameInfo& frame, NamedFrameInfo& observed,
                                                     uint64_t consumed, std::wstring_view ns)
    {
        const auto result = ClassifyNamedFrame(frame, observed, consumed, ns);
        if (result != NamedFrameAvailability::Invalid) observed = frame;
        return result;
    }

    // Bound repeated unsuccessful texture opens without delaying a newly
    // published resource name. Successful cached acquisitions do not use this.
    class NamedTextureOpenRetry
    {
    public:
        bool Due(std::string_view name, uint64_t now) const noexcept
        {
            return !m_failedSize || name != std::string_view(m_failedName, m_failedSize) || now < m_failedAt || now - m_failedAt >= 250;
        }
        void Failed(std::string_view name, uint64_t now) noexcept
        {
            if (name.empty() || name.size() > sizeof(m_failedName)) { Reset(); return; }
            m_failedSize = name.size();
            for (size_t i = 0; i < m_failedSize; ++i) m_failedName[i] = name[i];
            m_failedAt = now;
        }
        void Reset() noexcept { m_failedSize = 0; m_failedAt = 0; }
    private:
        char m_failedName[kResourceNameCapacity]{};
        size_t m_failedSize = 0;
        uint64_t m_failedAt = 0;
    };

    inline bool SameNamedTexture(const NamedFrameInfo& a, const NamedFrameInfo& b,
                                 std::wstring_view ns)
    {
        const auto name = FrameTextureNameView(a, ns);
        return !name.empty() && name == FrameTextureNameView(b, ns);
    }
}
