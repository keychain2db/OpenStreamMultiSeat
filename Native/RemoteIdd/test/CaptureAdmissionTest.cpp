#include "../CaptureAdmission.h"
#include "../DeferredCaptureFrame.h"
#ifdef NDEBUG
#error "RemoteIdd contract tests require assertions"
#endif
#include <cassert>
#include <iostream>
#include <atomic>
#include <thread>
using namespace osms::ridd;
int main()
{
    CaptureMonitorTarget target{3, 0, 0x01234567u, 0x89abcdefu, 0, 0, 0x76543210u, 0xfedcba98u, {1}};
    assert(ValidMonitorTarget(target, 0, 2)); // target ID zero is valid
    assert(!ValidMonitorTarget(target, 1, 2));
    assert(ValidMonitorTarget(target, 0, 1));
    auto badTarget = target; badTarget.AdapterLow = badTarget.AdapterHigh = 0;
    assert(!ValidMonitorTarget(badTarget, 0, 2));
    badTarget = target; badTarget.Reserved = 1;
    assert(!ValidMonitorTarget(badTarget, 0, 2));
    badTarget = target; badTarget.RenderLow = badTarget.RenderHigh = 0;
    assert(!ValidMonitorTarget(badTarget, 0, 2));
    badTarget = target; std::memset(badTarget.Container, 0, sizeof(badTarget.Container));
    assert(!ValidMonitorTarget(badTarget, 0, 2));
    badTarget = target; badTarget.Version = 2;
    assert(!ValidMonitorTarget(badTarget, 0, 2));
    CaptureAdmission grant{};
    grant.Version = kAdmissionVersion; grant.SessionId = 42; grant.MonitorCount = 2;
    grant.AuthenticationId = 0x100000002ULL; grant.LogonSidHigh = 1; grant.LogonSidLow = 2;
    std::memcpy(grant.Channel, "0123456789abcdef0123456789abcdef", 32);
    assert(ValidAdmission(grant, 42, 2));
    assert(!ValidAdmission(grant, 0, 2)); assert(!ValidAdmission(grant, 43, 2));
    assert(!ValidAdmission(grant, 42, 1));
    auto bad = grant; bad.Reserved = 1; assert(!ValidAdmission(bad, 42, 2));
    bad = grant; bad.AuthenticationId = 0; assert(!ValidAdmission(bad, 42, 2));
    bad = grant; bad.Version = 1; assert(!ValidAdmission(bad, 42, 2));
    bad = grant; bad.Channel[2] = '\0'; assert(!ValidAdmission(bad, 42, 2));
    bad = grant; bad.MonitorCount = 1; assert(ValidAdmission(bad, 42, 1));
    CaptureAdmissionState state; CaptureAdmission read{};
    assert(!state.Read(1, read)); assert(state.Renew(grant, 42, 2, 100));
    auto idle = state.Status([] { return 100u; }, 2);
    assert(idle.Ready == 0 && idle.Retired == 0 && idle.Phase == CaptureAdmissionState::AdmissionPhase::Live);
    assert(state.Read(100, read)); assert(!std::memcmp(&read, &grant, sizeof(grant)));
    assert(!state.Read(99, read)); assert(!state.Renew(grant, 42, 2, 99));
    bad = grant; ++bad.AuthenticationId; assert(!state.Renew(bad, 42, 2, 101));
    bad = grant; ++bad.LogonSidLow; assert(!state.Renew(bad, 42, 2, 101));
    bad = grant; bad.Channel[0] = 'a'; assert(!state.Renew(bad, 42, 2, 101));
    assert(state.Renew(grant, 42, 2, 5099)); assert(state.Read(10098, read));
    assert(!state.Read(10099, read)); assert(!state.Renew(grant, 42, 2, 10099));
    CaptureAdmissionState unused;
    auto unusedStatus = unused.Status([] { return 10099u; }, 2);
    assert(unusedStatus.Ready == 0 && unusedStatus.Retired == 0 && unusedStatus.Phase == CaptureAdmissionState::AdmissionPhase::Unused);
    unused.RetireMonitor(1);
    assert(!unused.Renew(grant, 42, 2, 10099));
    auto damaged = unused.Status([] { return 10099u; }, 2);
    assert(damaged.Phase == CaptureAdmissionState::AdmissionPhase::Unused && damaged.Retired == 2);
    auto expiredStatus = state.Status([] { return 10099u; }, 2);
    assert(expiredStatus.Ready == 0 && expiredStatus.Retired == 3 && expiredStatus.Phase == CaptureAdmissionState::AdmissionPhase::Terminal);
    auto beforeLast = state.Status([] { return 5098u; }, 2);
    assert(beforeLast.Ready == 0 && beforeLast.Retired == 3);

    CaptureAdmissionState revoked; assert(revoked.Renew(grant, 42, 2, 0));
    assert(revoked.Revoke(grant));
    assert(revoked.Status([] { return 1u; }, 2).Phase == CaptureAdmissionState::AdmissionPhase::Terminal);
    assert(!revoked.Read(1, read)); assert(!revoked.Renew(grant, 42, 2, 1));
    // Failed acquisitions cannot poison an unbound device or revoke a grant
    // belonging to another acquisition. Revocation is idempotent for its owner.
    CaptureAdmissionState competing;
    assert(!competing.Revoke(grant));
    assert(competing.Renew(grant, 42, 2, 100));
    bad = grant; bad.Channel[0] = 'a';
    assert(!competing.Renew(bad, 42, 2, 101));
    assert(!competing.Revoke(bad));
    assert(competing.Read(102, read));
    assert(competing.Revoke(grant));
    assert(competing.Revoke(grant));
    CaptureAdmissionState overflow; assert(!overflow.Renew(grant, 42, 2, UINT64_MAX));
    state.SetMonitorReady(0, true);
    assert(state.ReadyMask([] { return 10098u; }) == 1);
    assert(state.ReadyMask([] { return 10099u; }) == 0);
    // Pre-admission GPU changes are allowed. Once admitted, a different
    // adapter is terminal for that connector, including after unassignment.
    CaptureAdmissionState render;
    assert(render.ObserveRenderAdapter(0, 10));
    assert(render.ObserveRenderAdapter(0, 11));
    assert(!render.ObserveRenderAdapter(1, 20));
    assert(render.Renew(grant, 42, 2, 100));
    render.SetMonitorReady(0, true); render.SetMonitorReady(1, true);
    assert(render.ObserveRenderAdapter(0, 11));
    assert(!render.MonitorReady(0) && !render.MonitorReady(1));
    assert(render.Read(101, read));
    assert(!render.ObserveRenderAdapter(1, 21));
    render.RetireMonitor(1); // native display departure, not a capture channel retirement
    assert(render.Read(101, read));
    assert(render.Renew(grant, 42, 2, 102));
    assert(!render.WithMonitor(1, [] { return 102u; }, [](const CaptureAdmission&) { assert(false); return true; }));
    assert(render.WithMonitor(0, [] { return 102u; }, [](const CaptureAdmission&) { return true; }));
    render.SetMonitorReady(1, true); // late readiness cannot revive retired channel
    assert(!render.MonitorReady(1));
    assert(!render.ObserveRenderAdapter(1, 20));
    render.SetMonitorReady(0, true);
    assert(render.ReadyMask([] { return 102u; }) == 1);
    auto status = render.Status([] { return 102u; }, 2);
    assert(status.Ready == 1 && status.Retired == 2);
    render.RetireMonitor(0);
    assert(render.Renew(grant, 42, 2, 103)); // logon lease, not capture authorization
    assert(!render.WithMonitor(0, [] { return 103u; }, [](const CaptureAdmission&) { assert(false); return true; }));
    status = render.Status([] { return 103u; }, 2);
    assert(status.Ready == 0 && status.Retired == 3 && status.Phase == CaptureAdmissionState::AdmissionPhase::Live);
    assert(!render.ObserveRenderAdapter(0, 11));
    CaptureAdmissionState lateRender;
    assert(lateRender.Renew(grant, 42, 2, 100));
    assert(!lateRender.ObserveRenderAdapter(2, 1));
    assert(!lateRender.ObserveRenderAdapter(0, 0));
    assert(lateRender.ObserveRenderAdapter(0, 10));
    assert(!lateRender.ObserveRenderAdapter(0, 11));
    // A single-monitor seat has no unaffected channel after retirement.
    CaptureAdmissionState single;
    auto singleGrant = grant; singleGrant.MonitorCount = 1;
    assert(single.Renew(singleGrant, 42, 1, 100));
    single.RetireMonitor(0);
    assert(single.Renew(singleGrant, 42, 1, 101));
    assert(!single.WithMonitor(0, [] { return 101u; }, [](const CaptureAdmission&) { return true; }));
    // Replacement requires the exact old grant, live lease, retired connector,
    // newly observed GPU and a fresh name. Native display retirement is not cleared.
    CaptureAdmissionState rotation;
    assert(rotation.ObserveRenderAdapter(0, 10));
    assert(!rotation.ObserveRenderAdapter(1, 20));
    assert(rotation.Renew(grant, 42, 2, 100));
    rotation.RetireMonitor(1); // topology loss cannot authorize a second export
    CaptureChannelReplacement replace{kChannelReplacementVersion, 0, grant, {}};
    std::memcpy(replace.Channel, "2123456789abcdef0123456789abcdef", 32);
    auto clock = [] { return 101u; };
    auto available = [](uint32_t monitor, uint64_t gpu) { return monitor == 0 && gpu == 11; };
    assert(!rotation.ReplaceChannel(replace, clock, available));
    assert(!rotation.ObserveRenderAdapter(0, 11));
    auto wrong = replace; ++wrong.Expected.AuthenticationId;
    assert(!rotation.ReplaceChannel(wrong, clock, available));
    wrong = replace; wrong.Reserved = 1;
    assert(!rotation.ReplaceChannel(wrong, clock, available));
    assert(!rotation.ReplaceChannel(replace, clock, [](uint32_t, uint64_t) { return false; }));
    assert(rotation.ReplaceChannel(replace, clock, available));
    assert(!rotation.ReplaceChannel(replace, clock, available));
    assert(rotation.Read(101, read));
    assert(!std::memcmp(read.Channel, replace.Channel, 32));
    assert(rotation.Status(clock, 2).Retired == 2);
    assert(!rotation.MonitorReady(1) && !rotation.MonitorReady(0));
    // A submission that captured the old channel before retirement cannot
    // run on the now-live connector. A secondary display cannot export pixels.
    auto noCopy = [](const CaptureAdmission&) { assert(false); return true; };
    auto copy = [](const CaptureAdmission&) { return true; };
    assert(!rotation.WithChannel(0, std::string_view(grant.Channel, 32), clock, noCopy));
    assert(rotation.WithChannel(0, std::string_view(replace.Channel, 32), clock, copy));
    assert(!rotation.WithChannel(1, std::string_view(grant.Channel, 32), clock, noCopy));
    assert(!rotation.Renew(grant, 42, 2, 102));
    assert(rotation.Renew(read, 42, 2, 102));
    rotation.RetireMonitor(0);
    wrong = replace; wrong.Expected = read; std::memcpy(wrong.Channel, grant.Channel, 32);
    assert(!rotation.ReplaceChannel(wrong, [] { return 103u; }, available));
    replace.Expected = read;
    std::memcpy(replace.Channel, "3123456789abcdef0123456789abcdef", 32);
    assert(!rotation.ReplaceChannel(replace, [] { return 5102u; }, available));
    assert(!rotation.Revoke(grant)); // old channel names cannot revoke the rotated grant
    assert(rotation.Read(103, read));
    assert(rotation.Revoke(read));
    assert(!rotation.ReplaceChannel(replace, [] { return 103u; }, available));
    // Deferred retry metadata never authorizes copying on its own. Test the
    // same channel fence used by the worker, including expiry and rotation.
    DeferredCaptureFrame pending{};
    const std::string_view oldChannel(grant.Channel, 32);
    const std::string_view unrelated("1123456789abcdef0123456789abcdef");
    assert(CanDeferFrame(7680, 4320));
    assert(CanDeferFrame(8192, 4096));
    assert(!CanDeferFrame(8192, 4097));
    assert(!CanDeferFrame(UINT32_MAX, UINT32_MAX));
    assert(!CanDeferFrame(0, 1080));
    CommittedCaptureMode modes[kMonitorCapacity]{};
    assert(MakeCommittedCaptureMode(2560, 1440, 144000, 1000, 1, modes[0]));
    assert(MakeCommittedCaptureMode(1920, 1080, 60000, 1001, 1, modes[1]));
    assert(modes[0].RefreshNumer == 144 && modes[0].RefreshDenom == 1);
    assert(modes[1].RefreshNumer == 60000 && modes[1].RefreshDenom == 1001);
    CommittedCaptureMode reduced{};
    assert(MakeCommittedCaptureMode(1920, 1080, 120, 1, 2, reduced));
    assert(reduced.RefreshNumer == 60 && reduced.RefreshDenom == 1);
    assert(!MakeCommittedCaptureMode(1920, 1080, 120, 1, 0, reduced));
    assert(!MakeCommittedCaptureMode(1920, 1080, 1, UINT32_MAX, UINT32_MAX, reduced));
    assert(!MakeCommittedCaptureMode(1920, 1080, 1001, 1, 1, reduced));
    assert(!MakeCommittedCaptureMode(16385, 1080, 60, 1, 1, reduced));
    assert(reduced.RefreshNumer == 60 && reduced.RefreshDenom == 1); // failure does not overwrite
    CaptureAdmissionState deferredRotation;
    assert(deferredRotation.ObserveRenderAdapter(0, 10));
    assert(deferredRotation.Renew(grant, 42, 2, 100));
    assert(!deferredRotation.ReadCommittedMode(0).Active());
    assert(!deferredRotation.WithChannel(0, oldChannel, 0, clock, noCopy));
    assert(deferredRotation.CommitMonitorModes(modes, 0));
    const auto originalMode = deferredRotation.ReadCommittedMode(0);
    const auto siblingMode = deferredRotation.ReadCommittedMode(1);
    assert(originalMode.Active() && siblingMode.Active());
    assert(!pending.Remember(oldChannel, 0, originalMode));
    assert(!pending.Remember(oldChannel, 1, {}));
    assert(pending.Remember(oldChannel, 123, originalMode));
    assert(pending.Matches(oldChannel) && !pending.Matches(unrelated));
    assert(pending.Qpc == 123 && pending.Mode.Epoch == originalMode.Epoch);
    assert(deferredRotation.WithChannel(0, oldChannel, originalMode.Epoch, clock, copy));
    deferredRotation.SetMonitorReady(0, true);
    deferredRotation.SetMonitorReady(1, true); // ignored: native display has no export
    assert(!deferredRotation.CommitMonitorModes(modes, 4));
    assert(deferredRotation.CommitMonitorModes(modes, 0)); // identical commit is a no-op
    assert(deferredRotation.ReadCommittedMode(0).Epoch == originalMode.Epoch);
    // Secondary mode changes must not disturb primary readiness or generation.
    auto oldSecondary = modes[1];
    modes[1] = {1920, 1080, 60, 1};
    assert(deferredRotation.CommitMonitorModes(modes, 2));
    assert(deferredRotation.ReadyMask(clock) == 1);
    assert(deferredRotation.ReadCommittedMode(0).Epoch == originalMode.Epoch);
    assert(deferredRotation.ReadCommittedMode(1).Epoch != siblingMode.Epoch);
    modes[1] = oldSecondary;
    assert(deferredRotation.CommitMonitorModes(modes, 2));
    const auto currentSecondaryEpoch = deferredRotation.ReadCommittedMode(1).Epoch;
    auto oldMode = modes[0];
    modes[0] = {2560, 1440, 120, 1};
    modes[1].RefreshDenom = 0;
    assert(!deferredRotation.CommitMonitorModes(modes, 0)); // all-or-nothing validation
    assert(deferredRotation.ReadCommittedMode(0).Epoch == originalMode.Epoch);
    modes[1] = siblingMode.Mode;
    assert(deferredRotation.CommitMonitorModes(modes, 1));
    const auto newMode = deferredRotation.ReadCommittedMode(0);
    assert(newMode.Epoch != originalMode.Epoch && newMode.Mode.RefreshNumer == 120);
    assert(deferredRotation.ReadCommittedMode(1).Epoch == currentSecondaryEpoch);
    assert(deferredRotation.ReadyMask(clock) == 0);
    assert(!deferredRotation.WithChannel(0, oldChannel, pending.Mode.Epoch, clock, noCopy));
    assert(deferredRotation.WithChannel(0, oldChannel, newMode.Epoch, clock, copy));
    assert(!deferredRotation.WithChannel(1, oldChannel, siblingMode.Epoch, clock, noCopy));
    // Inactive path cannot submit. Reactivation of identical geometry receives
    // a new epoch, so a previously cached surface is still ineligible.
    modes[0] = {};
    assert(deferredRotation.CommitMonitorModes(modes, 1));
    assert(!deferredRotation.ReadCommittedMode(0).Active());
    assert(!deferredRotation.WithChannel(0, oldChannel, newMode.Epoch, clock, noCopy));
    modes[0] = oldMode;
    assert(deferredRotation.CommitMonitorModes(modes, 1));
    assert(!deferredRotation.WithChannel(0, oldChannel, originalMode.Epoch, clock, noCopy));
    assert(!deferredRotation.ObserveRenderAdapter(0, 11));
    CaptureChannelReplacement replacement{kChannelReplacementVersion, 0, grant, {}};
    std::memcpy(replacement.Channel, "4123456789abcdef0123456789abcdef", 32);
    assert(deferredRotation.ReplaceChannel(replacement, clock, available));
    assert(!deferredRotation.WithChannel(0, oldChannel, pending.Mode.Epoch, clock, noCopy));
    assert(!deferredRotation.WithChannel(1, oldChannel, siblingMode.Epoch, clock, noCopy));
    CaptureAdmissionState deferred;
    assert(deferred.Renew(grant, 42, 2, 100));
    assert(deferred.CommitMonitorModes(modes, 0));
    assert(deferred.WithChannel(0, oldChannel, deferred.ReadCommittedMode(0).Epoch, clock, copy));
    assert(!deferred.WithChannel(0, oldChannel, deferred.ReadCommittedMode(0).Epoch, [] { return 5100u; }, noCopy));
    assert(pending.Remember(oldChannel, 124, newMode));
    assert(pending.Qpc == 124 && pending.Mode.Mode.RefreshNumer == 120);
    pending = {};
    assert(!pending.Matches(oldChannel));
    // Committing a changed path cannot overtake an in-flight admitted copy.
    CaptureAdmissionState modeRace;
    assert(modeRace.Renew(grant, 42, 2, 100));
    assert(modeRace.CommitMonitorModes(modes, 0));
    const auto raceMode = modeRace.ReadCommittedMode(0);
    std::atomic<bool> modeCopyEntered{false}, finishModeCopy{false}, modeCommitted{false};
    std::thread modeCopy([&] {
        assert(modeRace.WithChannel(0, oldChannel, raceMode.Epoch, clock, [&](const CaptureAdmission&) {
            modeCopyEntered = true;
            while (!finishModeCopy.load()) std::this_thread::yield();
            assert(!modeCommitted.load());
            return true;
        }));
    });
    while (!modeCopyEntered.load()) std::this_thread::yield();
    std::thread modeCommit([&] { assert(modeRace.CommitMonitorModes(modes, 1)); modeCommitted = true; });
    finishModeCopy = true; modeCopy.join(); modeCommit.join();
    assert(modeCommitted && !modeRace.WithChannel(0, oldChannel, raceMode.Epoch, clock, noCopy));
    // Exhaustion is bounded for the device lifetime, for the single streaming channel.
    CaptureAdmissionState bounded;
    assert(bounded.ObserveRenderAdapter(0, 10));
    assert(bounded.Renew(singleGrant, 42, 1, 100));
    for (uint32_t i = 0; i <= kMaxChannelReplacements; ++i)
    {
        bounded.RetireMonitor(0);
        assert(bounded.Read(101, read));
        CaptureChannelReplacement next{kChannelReplacementVersion, 0, read, {}};
        std::memcpy(next.Channel, "a123456789abcdef0123456789abcdef", 32);
        next.Channel[0] = "23456789a"[i];
        assert(bounded.ReplaceChannel(next, clock, [](uint32_t, uint64_t) { return true; }) == (i < kMaxChannelReplacements));
    }
    // Primary retirement waits for an admitted submission.
    CaptureAdmissionState retireRace; assert(retireRace.Renew(grant, 42, 2, 100));
    std::atomic<bool> submitting{false}, finishSubmission{false}, retirementDone{false};
    std::thread submittingWorker([&] {
        assert(retireRace.WithMonitor(0, [] { return 101u; }, [&](const CaptureAdmission&) {
            submitting = true;
            while (!finishSubmission.load()) std::this_thread::yield();
            assert(!retirementDone.load());
            return true;
        }));
    });
    while (!submitting.load()) std::this_thread::yield();
    std::thread retireWorker([&] { retireRace.RetireMonitor(0); retirementDone = true; });
    finishSubmission = true; submittingWorker.join(); retireWorker.join();
    assert(retirementDone.load());
    assert(!retireRace.WithMonitor(0, [] { return 102u; }, [](const CaptureAdmission&) { return true; }));
    assert(!retireRace.WithMonitor(1, [] { return 102u; }, noCopy));
    // A native secondary path cannot acquire or replace a streaming channel.
    CaptureAdmissionState nativeOnly; assert(nativeOnly.Renew(grant, 42, 2, 100));
    nativeOnly.SetMonitorReady(1, true);
    assert(!nativeOnly.MonitorReady(1));
    assert(!nativeOnly.WithMonitor(1, clock, noCopy));
    nativeOnly.RetireMonitor(1);
    assert(nativeOnly.WithMonitor(0, clock, copy));
    assert(!nativeOnly.ReplaceChannel(replace, clock, available));
    // A revoke racing an admitted submission must complete only after it, and
    // no further action can run. This tests ordering, not GPU completion.
    CaptureAdmissionState concurrent; assert(concurrent.Renew(grant, 42, 2, 100));
    std::atomic<bool> entered{false}, release{false}, revokedDone{false};
    std::thread producer([&] {
        assert(concurrent.WithLive([] { return 101u; }, [&](const CaptureAdmission&) {
            entered = true;
            while (!release.load()) std::this_thread::yield();
            assert(!revokedDone.load());
            return true;
        }));
    });
    while (!entered.load()) std::this_thread::yield();
    std::thread revoker([&] { assert(concurrent.Revoke(grant)); revokedDone = true; });
    release = true; producer.join(); revoker.join();
    assert(revokedDone.load());
    assert(!concurrent.WithLive([] { return 102u; }, [](const CaptureAdmission&) { assert(false); return true; }));
    std::cout << "Capture admission contract passed\n";
}
