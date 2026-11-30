// Local SYSTEM-to-driver admission contract. No account or channel claims from
// an RDP client are accepted here. The service must validate the actual WTS token.
#pragma once
#include <cstdint>
#include <cstddef>
#include <cstring>
#include <mutex>
#include <shared_mutex>
#include <atomic>
#include "NamedFrameContract.h"
#include "CommittedCaptureMode.h"
#include "MonitorLayout.h"

namespace osms::ridd
{
    constexpr uint32_t kAdmissionVersion = 2;
    constexpr uint32_t kCaptureStatusVersion = 5;
    constexpr uint32_t kChannelReplacementVersion = 2;
    constexpr uint32_t kMaxChannelReplacements = 8;
    constexpr uint64_t kAdmissionLeaseMs = 5000;
    struct CaptureAdmission
    {
        uint32_t Version = 0, SessionId = 0, MonitorCount = 0, Reserved = 0;
        uint64_t AuthenticationId = 0;
        uint32_t LogonSidHigh = 0, LogonSidLow = 0;
        char Channel[32] = {};
    };
    static_assert(sizeof(CaptureAdmission) == 64, "Admission ABI changed");
    static_assert(offsetof(CaptureAdmission, Channel) == 32, "Admission ABI changed");

    inline bool ValidAdmission(const CaptureAdmission& grant, uint32_t session, uint32_t monitors)
    {
        if (grant.Version != kAdmissionVersion || !session || grant.SessionId != session ||
            !monitors || monitors > kMonitorCapacity || grant.MonitorCount != monitors ||
            grant.Reserved || !grant.AuthenticationId || (!grant.LogonSidHigh && !grant.LogonSidLow)) return false;
        return ValidChannelId(std::string_view(grant.Channel, sizeof(grant.Channel)));
    }

    // Compare-and-replace request: bind to the exact current grant and rotate
    // only the retired streaming channel. The logon identity itself never changes.
    struct CaptureChannelReplacement
    {
        uint32_t Version = 0, Reserved = 0;
        CaptureAdmission Expected{};
        char Channel[32] = {};
    };
    static_assert(sizeof(CaptureChannelReplacement) == 104, "Replacement ABI changed");
    static_assert(offsetof(CaptureChannelReplacement, Channel) == 72, "Replacement ABI changed");

    // OS display target identity is not the connector index or render adapter.
    // IddCxMonitorArrival supplies the LUID/target ID for companion applications.
    constexpr uint32_t kMonitorTargetVersion = 3;
    struct CaptureMonitorTarget
    {
        uint32_t Version = 0, Monitor = 0, AdapterLow = 0, AdapterHigh = 0, TargetId = 0, Reserved = 0;
        uint32_t RenderLow = 0, RenderHigh = 0;
        uint8_t Container[16] = {}; // Raw Windows GUID bytes, not a textual GUID.
    };
    static_assert(sizeof(CaptureMonitorTarget) == 48, "Monitor target ABI changed");
    static_assert(offsetof(CaptureMonitorTarget, Container) == 32, "Monitor target ABI changed");
    inline bool ValidMonitorTarget(const CaptureMonitorTarget& target, uint32_t monitor, uint32_t count)
    {
        bool hasContainer = false;
        for (auto byte : target.Container) hasContainer |= byte != 0;
        return hasContainer && target.Version == kMonitorTargetVersion && monitor == 0 && count >= 1 && count <= kMonitorCapacity &&
            target.Monitor == monitor && (target.AdapterLow || target.AdapterHigh) && !target.Reserved &&
            (target.RenderLow || target.RenderHigh);
    }

    // One immutable logon per PnP device lifetime. Explicit connector rotation
    // is possible only while that lease is live. Expiry/revocation is terminal.
    class CaptureAdmissionState
    {
    public:
        bool Renew(const CaptureAdmission& grant, uint32_t session, uint32_t monitors, uint64_t now)
        { return RenewNow(grant, session, monitors, [now] { return now; }); }

        template<class Clock>
        bool RenewNow(const CaptureAdmission& grant, uint32_t session, uint32_t monitors, Clock clock)
        {
            std::unique_lock<std::shared_mutex> lock(m_lock);
            const uint64_t now = clock();
            if (m_revoked || !ValidAdmission(grant, session, monitors) || now > UINT64_MAX - kAdmissionLeaseMs)
                return false;
            if (m_bound && (now < m_last || now >= m_deadline || std::memcmp(&m_grant, &grant, sizeof(grant))))
                return false;
            // Selection and admission are separate requests. Do not bind a
            // previously unused device that lost a connector in between.
            if (!m_bound && (m_retired.load() & ((1u << monitors) - 1u))) return false;
            m_grant = grant; m_bound = true; m_last = now; m_deadline = now + kAdmissionLeaseMs;
            return true;
        }
        // Called only by the authenticated management endpoint. Keep the lease
        // deadline unchanged; the ordinary renewal path must still prove liveness.
        // A bounded history rejects reuse of any previously admitted channel.
        template<class Clock, class Available>
        bool ReplaceChannel(const CaptureChannelReplacement& request, Clock clock, Available available)
        {
            std::unique_lock<std::shared_mutex> lock(m_lock);
            const auto now = clock();
            if (!m_bound || m_revoked || now < m_last || now >= m_deadline ||
                request.Version != kChannelReplacementVersion || request.Reserved ||
                !(m_retired.load() & 1u) || !m_renderAdapter ||
                m_replacements == kMaxChannelReplacements ||
                std::memcmp(&request.Expected, &m_grant, sizeof(m_grant)) ||
                !ValidChannelId(std::string_view(request.Channel, sizeof(request.Channel)))) return false;
            if (!std::memcmp(request.Channel, m_grant.Channel, 32)) return false;
            for (uint32_t i = 0; i < m_replacements; ++i)
                if (!std::memcmp(request.Channel, m_previousChannels[i], 32)) return false;
            if (!available(0u, m_renderAdapter)) return false;
            std::memcpy(m_previousChannels[m_replacements++], m_grant.Channel, 32);
            std::memcpy(m_grant.Channel, request.Channel, 32);
            SetMonitorReady(0, false);
            m_retired.fetch_and(~1u);
            return true;
        }
        bool Read(uint64_t now, CaptureAdmission& grant)
        { return ReadNow([now] { return now; }, grant); }

        template<class Clock>
        bool ReadNow(Clock clock, CaptureAdmission& grant)
        { return WithLive(clock, [&grant](const CaptureAdmission& current) { grant = current; return true; }); }

        // Serialize submission with revoke; never acquire a potentially blocking
        // consumer mutex inside this callback. Clock sampled after taking lock.
        template<class Clock, class Action>
        bool WithLive(Clock clock, Action action)
        {
            std::shared_lock<std::shared_mutex> lock(m_lock);
            const uint64_t now = clock();
            if (!m_bound || m_revoked || now < m_last || now >= m_deadline) return false;
            return action(m_grant);
        }
        // Every publication and target query must check the primary connector as well
        // as the common logon lease. Retirement cannot race past submission.
        template<class Clock, class Action>
        bool WithMonitor(uint32_t monitor, Clock clock, Action action)
        {
            return WithLive(clock, [&](const CaptureAdmission& grant) {
                return monitor == 0 && !(m_retired.load() & 1u) && action(grant);
            });
        }
        // A worker that acquired a texture under an earlier channel snapshot
        // cannot submit after rotation, even if the connector is live again.
        template<class Clock, class Action>
        bool WithChannel(uint32_t monitor, std::string_view expected, Clock clock, Action action)
        {
            return WithMonitor(monitor, clock, [&](const CaptureAdmission& grant) {
                return expected == std::string_view(grant.Channel, 32) && action(grant);
            });
        }
        // Mode commits are serialized with admitted submissions, just like
        // revoke and channel rotation. A mode change is connector-local.
        bool CommitMonitorModes(const CommittedCaptureMode (&modes)[kMonitorCapacity], uint32_t changedMask)
        {
            if (changedMask & ~((1u << kMonitorCapacity) - 1u)) return false;
            std::unique_lock<std::shared_mutex> lock(m_lock);
            for (uint32_t i = 0; i < kMonitorCapacity; ++i)
            {
                if (!ValidCaptureMode(modes[i])) return false;
                if ((!SameCaptureMode(m_modes[i].Mode, modes[i]) || (changedMask & (1u << i))) &&
                    m_modes[i].Epoch == UINT64_MAX) return false;
            }
            for (uint32_t i = 0; i < kMonitorCapacity; ++i)
            {
                auto& current = m_modes[i];
                if (SameCaptureMode(current.Mode, modes[i]) && !(changedMask & (1u << i))) continue;
                current.Mode = modes[i]; ++current.Epoch;
                SetMonitorReady(i, false);
            }
            return true;
        }
        CaptureModeSnapshot ReadCommittedMode(uint32_t monitor)
        {
            std::shared_lock<std::shared_mutex> lock(m_lock);
            return monitor < kMonitorCapacity ? m_modes[monitor] : CaptureModeSnapshot{};
        }
        template<class Clock>
        bool ReadMonitorCapture(uint32_t monitor, Clock clock, CaptureAdmission& grant, CaptureModeSnapshot& mode)
        {
            return WithMonitor(monitor, clock, [&](const CaptureAdmission& current) {
                grant = current; mode = m_modes[monitor]; return true;
            });
        }
        template<class Clock, class Action>
        bool WithChannel(uint32_t monitor, std::string_view expected, uint64_t modeEpoch, Clock clock, Action action)
        {
            return WithChannel(monitor, expected, clock, [&](const CaptureAdmission& grant) {
                const auto& mode = m_modes[monitor];
                return mode.Active() && mode.Epoch == modeEpoch && action(grant);
            });
        }
        // Retain the streaming render identity across swapchain destruction.
        // A changed GPU retires capture, not the Windows monitor topology.
        bool ObserveRenderAdapter(uint32_t monitor, uint64_t adapter)
        {
            std::unique_lock<std::shared_mutex> lock(m_lock);
            if (monitor != 0 || !adapter || m_revoked) return false;
            SetMonitorReady(monitor, false);
            if (m_retired.load() & (1u << monitor))
            {
                m_renderAdapter = adapter;
                return false;
            }
            if (m_bound && m_renderAdapter && m_renderAdapter != adapter)
            {
                RetireMonitorLocked(monitor);
                m_renderAdapter = adapter;
                return false;
            }
            m_renderAdapter = adapter;
            return true;
        }
        // Called inside WithLive by the authenticated target query.
        bool MonitorReady(uint32_t monitor) const
        {
            return monitor == 0 && (m_ready.load() & ~m_retired.load() & 1u) != 0;
        }
        void SetMonitorReady(uint32_t monitor, bool ready)
        {
            if (monitor != 0) return;
            const uint32_t mask = 1u;
            if (ready) m_ready.fetch_or(mask);
            else m_ready.fetch_and(~mask);
        }
        template<class Clock>
        uint32_t ReadyMask(Clock clock)
        {
            uint32_t mask = 0;
            WithLive(clock, [&](const CaptureAdmission& grant) {
                mask = m_ready.load() & ~m_retired.load() & ((1u << grant.MonitorCount) - 1u);
                return true;
            });
            return mask;
        }
        void RetireMonitor(uint32_t monitor)
        {
            std::unique_lock<std::shared_mutex> lock(m_lock);
            if (monitor < kMonitorCapacity) RetireMonitorLocked(monitor);
        }
        // Ready is primary-only. Retired also records a departed native display
        // so discovery never treats an incomplete topology as a fresh device.
        // Single snapshot for the management query, even after lease expiry.
        enum class AdmissionPhase : uint32_t { Invalid = 0, Unused = 1, Live = 2, Terminal = 3 };
        struct MonitorStatus { uint32_t Ready = 0, Retired = 0; AdmissionPhase Phase = AdmissionPhase::Invalid; };
        template<class Clock>
        MonitorStatus Status(Clock clock, uint32_t count)
        {
            std::shared_lock<std::shared_mutex> lock(m_lock);
            if (!count || count > kMonitorCapacity) return {};
            const uint32_t mask = (1u << count) - 1u;
            const uint64_t now = clock();
            const bool live = m_bound && !m_revoked && now >= m_last && now < m_deadline;
            // An expired bound device can never be admitted again. Report it
            // as terminal rather than indistinguishable from an unused device.
            const uint32_t retired = m_revoked || (m_bound && !live) ? mask : (m_retired.load() & mask);
            const auto phase = live ? AdmissionPhase::Live :
                (m_bound ? AdmissionPhase::Terminal : AdmissionPhase::Unused);
            return {live ? m_ready.load() & mask & ~retired : 0u, retired, phase};
        }
        // A failed acquisition, or a stale owner after channel replacement,
        // must not revoke another acknowledged grant on this device.
        bool Revoke(const CaptureAdmission& expected)
        {
            std::unique_lock<std::shared_mutex> lock(m_lock);
            if (!m_bound || std::memcmp(&expected, &m_grant, sizeof(m_grant))) return false;
            m_revoked = true; m_ready.store(0);
            return true;
        }
    private:
        void RetireMonitorLocked(uint32_t monitor)
        {
            m_retired.fetch_or(1u << monitor);
            SetMonitorReady(monitor, false);
        }
        std::shared_mutex m_lock;
        std::atomic<uint32_t> m_ready{0}, m_retired{0};
        CaptureAdmission m_grant{};
        CaptureModeSnapshot m_modes[kMonitorCapacity]{};
        uint64_t m_renderAdapter = 0;
        char m_previousChannels[kMaxChannelReplacements][32]{};
        uint32_t m_replacements = 0;
        uint64_t m_last = 0, m_deadline = 0;
        bool m_bound = false, m_revoked = false;
    };
}
