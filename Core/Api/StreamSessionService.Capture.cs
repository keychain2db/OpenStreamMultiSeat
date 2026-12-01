using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services;

namespace OpenStreamMS.Core.Api;

public partial class StreamSessionService
{
    private int _captureShutdown;

    private bool AllowsLabCapture(StreamSession session)
    {
#if OSMS_REMOTEIDD_LAB
        return !session.Local && !session.IsComposite && IsRemoteIddCapture(session) &&
            UsesRemoteIdd(session) &&
            !string.IsNullOrWhiteSpace(_defaultConfig.RemoteIddLabAdapterName) &&
            !_defaultConfig.RemoteIddLabAdapterName.Any(char.IsControl) &&
            _defaultConfig.RemoteIddLabMonitorCount is >= 1 and <= 2;
#else
        return false;
#endif
    }

    private void PrepareLabCapture(StreamSession session, int generation, RdpSessionCreator.RdpLogonBinding binding)
    {
        if (!AllowsLabCapture(session) || Volatile.Read(ref _captureShutdown) != 0)
            throw new InvalidOperationException("RemoteIdd qualification is unavailable.");
        var admission = RemoteIddAdmission.Create(binding, _defaultConfig.RemoteIddLabMonitorCount,
            () => StartStillWanted(session, generation) && Volatile.Read(ref _captureShutdown) == 0);
        try
        {
            // The configured topology must still match the driver, but the
            // secondary display does not participate in streaming readiness.
            admission.WaitUntilMonitorReady(binding, () => StartStillWanted(session, generation) && Volatile.Read(ref _captureShutdown) == 0);
            lock (session.LifecycleLock)
            {
                if (!StartStillWanted(session, generation) || Volatile.Read(ref _captureShutdown) != 0 ||
                    session.CaptureAdmission is not null)
                    throw new InvalidOperationException("RemoteIdd admission startup was superseded.");
                Volatile.Write(ref session.CaptureAdmission, admission);
                // Shutdown may have scanned before publication. Recheck after
                // publishing; either side atomically takes responsibility.
                if (Volatile.Read(ref _captureShutdown) != 0)
                {
                    RevokeCapture(session);
                    throw new InvalidOperationException("RemoteIdd qualification is shutting down.");
                }
            }
        }
        catch
        {
            try { admission.Dispose(); } catch (Exception) { Logger.Warning("RemoteIdd revoke not confirmed; grant will expire.", session.Id); }
            throw;
        }
    }

    // Called under LifecycleLock by the monitor loop. Queue once per seat;
    // neither the device operation nor the readiness wait blocks other seats.
    private bool RecoverRetiredLabPrimary(StreamSession session)
    {
        if (Volatile.Read(ref session.CaptureRecoveryPending) != 0) return true;
        var admission = session.CaptureAdmission;
        if (admission is null || !admission.IsLive || !admission.IsMonitorRetired()) return false;
        QueueLabPrimaryRecovery(session, admission, explicitRetry: false);
        return true;
    }

    // Explicit administrator recovery is not a full desktop restart. It is
    // available only for a retained qualification admission and original logon.
    // A terminal grant may be replaced only on a newly available device.
    public void RetryLabCapture(Guid id)
    {
        var session = RequireSession(id);
        lock (session.LifecycleLock)
        {
            var admission = session.CaptureAdmission;
            if (session.State != SessionState.Error || !AllowsLabCapture(session) ||
                admission is null || Volatile.Read(ref _captureShutdown) != 0 ||
                Volatile.Read(ref session.CaptureRecoveryPending) != 0 || _sunshinePaused.ContainsKey(id))
                throw new InvalidOperationException("A failed, unpaused qualification seat with a retained capture admission is required.");
            RdpSessionCreator.RequireBoundLogon(session.RdpLogon, session.RdpSessionId);
            EnsurePortsAvailable(session, _sessions.Values);
            // Hold the lifecycle lock until pending is published; the monitor
            // must not start Apollo before the recovery worker verifies readiness.
            session.State = SessionState.Running;
            session.ErrorMessage = null;
            QueueLabPrimaryRecovery(session, admission, explicitRetry: true);
        }
    }

    private void QueueLabPrimaryRecovery(StreamSession session, RemoteIddAdmission admission, bool explicitRetry)
    {
        int generation = Volatile.Read(ref session.LifecycleGeneration);
        Volatile.Write(ref session.CaptureRecoveryPending, 1);
        _ = Task.Run(() => RecoverLabPrimaryWorker(session, admission, generation, explicitRetry));
    }

    private bool CaptureRecoveryStillWanted(StreamSession session, RemoteIddAdmission admission, int generation) =>
        Volatile.Read(ref session.LifecycleGeneration) == generation &&
        session.State == SessionState.Running && ReferenceEquals(Volatile.Read(ref session.CaptureAdmission), admission) &&
        Volatile.Read(ref _captureShutdown) == 0;

    private void RecoverLabPrimaryWorker(StreamSession session, RemoteIddAdmission admission, int generation, bool explicitRetry)
    {
        Logger.SetSessionContext(session.Id);
        try
        {
            RdpSessionCreator.RdpLogonBinding binding;
            lock (session.LifecycleLock)
            {
                if (!CaptureRecoveryStillWanted(session, admission, generation) || _sunshinePaused.ContainsKey(session.Id)) return;
                // Confirm the old consumer has stopped before changing its channel.
                StopTrackedSunshine(session);
                if (!AllowsLabCapture(session))
                    throw new InvalidOperationException("RemoteIdd qualification is unavailable.");
                if (!explicitRetry && !session.SunshineRecovery.TryRetry(Environment.TickCount64))
                    throw new InvalidOperationException("Apollo capture recovery limit reached; Windows desktop retained.");
                binding = session.RdpLogon ?? throw new InvalidOperationException("Missing original RemoteIdd logon.");
                // A prior attempt may have rotated successfully but timed out
                // waiting for a compositor frame. Reuse that live channel.
                if (admission.IsLive && admission.IsMonitorRetired()) admission.ReplaceRetiredMonitor(binding);
            }
            if (!admission.IsLive)
            {
                if (!explicitRetry) throw new InvalidOperationException("RemoteIdd capture admission expired; explicit recovery required.");
                RecoverTerminalLabAdmission(session, admission, generation, binding);
                return;
            }
            // Do not hold LifecycleLock (or StartGate) across the frame wait.
            // Stop/restart can invalidate the generation and revoke admission.
            // Pause can still finish; a paused seat will not launch Apollo.
            admission.WaitUntilMonitorReady(binding, () => CaptureRecoveryStillWanted(session, admission, generation));
            lock (session.LifecycleLock)
            {
                if (CaptureRecoveryStillWanted(session, admission, generation))
                    Logger.Log("RemoteIdd streaming connector replaced; Apollo will relaunch in the existing desktop.", session.Id);
            }
        }
        catch (Exception ex)
        {
            lock (session.LifecycleLock)
            {
                if (CaptureRecoveryStillWanted(session, admission, generation))
                {
                    FailIfStillRunning(session, ex.Message);
                    Logger.Warning("RemoteIdd streaming connector recovery failed; Windows desktop retained: " + ex.Message, session.Id);
                }
            }
        }
        finally
        {
            Volatile.Write(ref session.CaptureRecoveryPending, 0);
            Logger.SetSessionContext(null);
        }
    }

    // No PnP mutation or device-changing reconnect. The old grant is terminal;
    // only an independently available unused device can accept a fresh grant.
    // Keep the retained original object as the generation/ownership fence.
    private void RecoverTerminalLabAdmission(StreamSession session, RemoteIddAdmission previous,
        int generation, RdpSessionCreator.RdpLogonBinding binding)
    {
        if (!CaptureRecoveryStillWanted(session, previous, generation)) return;
        // Disposal retires the local handle even if the exact revoke fails.
        // Discovery must still independently reject any matching live device;
        // do not make a failed revoke an authorization to skip that device.
        try { previous.Dispose(); }
        catch (Exception) { Logger.Warning("RemoteIdd previous revoke not confirmed; fresh discovery will verify terminal state.", session.Id); }
        if (!CaptureRecoveryStillWanted(session, previous, generation)) return;
        RemoteIddAdmission? replacement = null;
        try
        {
            replacement = RemoteIddAdmission.Create(binding, previous.MonitorCount,
                () => CaptureRecoveryStillWanted(session, previous, generation), terminalRecovery: true);
            replacement.WaitUntilMonitorReady(binding, () => CaptureRecoveryStillWanted(session, previous, generation));
            lock (session.LifecycleLock)
            {
                if (!CaptureRecoveryStillWanted(session, previous, generation) || !AllowsLabCapture(session) ||
                    _defaultConfig.RemoteIddLabMonitorCount != previous.MonitorCount)
                    throw new InvalidOperationException("RemoteIdd replacement admission was superseded or its topology changed.");
                RdpSessionCreator.RequireBoundLogon(binding, session.RdpSessionId);
                if (!ReferenceEquals(Interlocked.CompareExchange(ref session.CaptureAdmission, replacement, previous), previous))
                    throw new InvalidOperationException("RemoteIdd replacement admission was superseded.");
                replacement = null; // ownership transferred to the retained desktop
                if (Volatile.Read(ref _captureShutdown) != 0) RevokeCapture(session);
                else Logger.Log("Fresh RemoteIdd admission established in the retained original logon.", session.Id);
            }
        }
        finally
        {
            if (replacement is not null)
                try { replacement.Dispose(); } catch (Exception) { Logger.Warning("RemoteIdd replacement revoke not confirmed; grant will expire.", session.Id); }
        }
    }

    private static void RevokeCapture(StreamSession session)
    {
        var admission = Interlocked.Exchange(ref session.CaptureAdmission, null);
        if (admission is null) return;
        try { admission.Dispose(); }
        catch (Exception) { Logger.Warning("RemoteIdd revoke not confirmed; grant will expire.", session.Id); }
    }

    // Service shutdown is not a desktop logoff. Prevent late publication of a
    // grant from an in-flight startup, then stop renewing all published grants.
    internal void RevokeAllCaptureAdmissions()
    {
        Interlocked.Exchange(ref _captureShutdown, 1);
        foreach (var session in _sessions.Values)
            RevokeCapture(session);
    }
}
