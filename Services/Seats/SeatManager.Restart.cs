using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using OpenStreamMS.Core.Api;
using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services.Localization;

namespace OpenStreamMS.Services.Seats;

/// <summary>
/// Reiniciar la sesión de un puesto encendido (desde su HUD) sin apagar el puesto: el presentador
/// de la consola sigue abierto con el logo y "Reconectando…" en su monitor, la sesión se reinicia,
/// y al volver se le conecta un agente nuevo (texturas nuevas al mismo presentador), se ajusta su
/// resolución y se rehacen sus mandos y la reserva de sus dispositivos. Los ratones y teclados del
/// puesto siguen capturados, pero sus lectores se retiran antes de cambiar de sesión y se crean de nuevo.
/// </summary>
public sealed partial class SeatManager
{
    private static readonly TimeSpan SessionRestartTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Puestos cuya sesión se está reiniciando: ni la vigilancia ni el corte del agente los apagan.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _sessionRestarting = new();

    /// <summary>Puesto encendido que muestra esa sesión, o null.</summary>
    public Seat? RunningSeatOf(Guid sessionId) =>
        _seats.Values.FirstOrDefault(s => s.SessionId == sessionId && s.State is SeatState.Running or SeatState.Starting);

    /// <summary>Reinicia la sesión del puesto sin apagarlo. Vuelve al momento; el resto va en segundo plano.</summary>
    public void RestartSession(Guid seatId)
    {
        var operation = _operations.Enter(seatId);
        try
        {
            var seat = Require(seatId);
            if (seat.State != SeatState.Running || seat.SessionId is not { } sid || sessions.Get(sid) is not { } session ||
                !_activeSeats.TryGetValue(seat.Id, out var active))
                throw new InvalidOperationException(BackendText.Get("error.request"));
            if (!_sessionRestarting.TryAdd(seat.Id, 0))
                throw new InvalidOperationException("The seat is already restarting.");
            Interlocked.Increment(ref _generation);
            try { _ = Task.Run(() => { using (operation) DoRestartSession(seat, session, active); }); }
            catch { _sessionRestarting.TryRemove(seat.Id, out _); throw; }
        }
        catch { operation.Dispose(); throw; }
    }

    private void DoRestartSession(Seat seat, StreamSession session, ActiveSeatSession active)
    {
        try
        {
            Logger.Log($"[Seats] '{seat.Name}': se reinicia su sesión '{session.Name}' sin apagar el puesto.");

            // Do not start a new Windows logon while any old USB reader or
            // virtual pad can still deliver input to the previous destination.
            active.QuiesceReadersForRestart();
            active.RetireAgentBridge();
            ShowWaiting(seat, session, active);
            int generation;
            lock (active.DeviceGate)
            {
                active.RequireOpen();
                if (!_activeSeats.TryGetValue(seat.Id, out var current) || !ReferenceEquals(current, active))
                    throw new InvalidOperationException("The seat was stopped during peripheral retirement.");
                if (_reservedPorts.TryRemove(seat.Id, out var reserved)) reserved.Dispose();
                generation = sessions.RestartWithGeneration(session.Id);
            }
            WaitSessionBack(session, generation);
            var binding = RequireRunningGeneration(session, generation);

            // Sunshine vuelve a arrancar con la sesión: en modo exclusivo se pausa otra vez.
            if (seat.ExclusiveSession)
                sessions.PauseSunshine(session.Id, $"puesto '{seat.Name}'");

            // La sesión vuelve a su resolución propia: al tamaño de las texturas del presentador.
            string? mic = MicrophoneFor(seat);
            var hz = seat.Monitor is { } mon && ResolveMode(mon, session) is { } m ? m.Hz : session.RdpFrameRate;
            if (active.Width != session.RdpWidth || active.Height != session.RdpHeight || hz != session.RdpFrameRate || mic is not null)
            {
                Status(seat, $"Ajustando la sesión a {active.Width}x{active.Height} @ {hz} Hz…");
                sessions.ReconnectRdp(session.Id, active.Width, active.Height, hz, mic);
            }
            RequireRunningGeneration(session, generation, binding);

            lock (active.DeviceGate)
            {
                active.RequireOpen();
                if (!_activeSeats.TryGetValue(seat.Id, out var current) || !ReferenceEquals(current, active))
                    throw new InvalidOperationException("The seat changed during restart.");
                ReserveDevices(seat, session.RdpSessionId);
            }
            bool requiresLogin = RequiresLogin(seat, session);
            var agent = LaunchAgent(seat, session.RdpSessionId, requiresLogin, agentArgs: "", binding: binding);
            bool published = false;
            try
            {
                SeatChannel oldChannel;
                System.IO.Pipes.NamedPipeServerStream oldServer;
                Microsoft.Win32.SafeHandles.SafeProcessHandle oldProcess;
                long[] dup;
                TextureTransferAck transfer;
                using var deliveryTimeout = CancellationTokenSource.CreateLinkedTokenSource(active.Cts.Token);
                deliveryTimeout.CancelAfter(TimeSpan.FromSeconds(25));
                using var delivery = HandleBroker.BeginTextureDelivery(active.HostProcess, deliveryTimeout.Token);
                lock (active.DeviceGate)
                {
                    active.RequireOpen();
                    RequireRunningGeneration(session, generation, binding);
                    if (!_activeSeats.TryGetValue(seat.Id, out var current) || !ReferenceEquals(current, active))
                        throw new InvalidOperationException("The seat changed before agent publication.");
                    if (agent.Width != active.Width || agent.Height != active.Height)
                        throw new InvalidOperationException($"la sesión volvió a {agent.Width}x{agent.Height} en vez de {active.Width}x{active.Height}");
                    if (!HandleBroker.MatchesAdapter(active.LuidLow, active.LuidHigh, agent.LuidLow, agent.LuidHigh))
                        throw new InvalidOperationException("Replacement agent uses a different render adapter; reopen the presentation.");
                    if (requiresLogin) LockSession(seat, session);
                    RequireRunningGeneration(session, generation, binding);

                    // Texturas del agente nuevo → el mismo presentador.
                    HandleBroker.RequirePresenter(active.HostProcess, active.ConsoleBinding);
                    transfer = active.BeginTransfer();
                    dup = delivery.StageRing(agent.Process, agent.Handles, active.LuidLow, active.LuidHigh);
                    oldProcess = active.AgentProcess;
                    oldChannel = active.AgentChannel;
                    oldServer = active.AgentServer;
                    active.AgentServer = agent.Server;
                    active.AgentChannel = agent.Channel;
                    active.AgentProcess = agent.Process;
                    active.StreamGeneration = generation;
                    active.WindowsSession = session.RdpSessionId;
                    active.LogonBinding = binding;
                    published = true;
                }
                try { oldChannel.Dispose(); } catch { }
                try { oldServer.Dispose(); } catch { }
                oldProcess.Dispose();
                // Never hold DeviceGate across a potentially blocking channel write.
                var announcement = new JsonObject
                {
                    ["op"] = "reattach",
                    ["transferId"] = transfer.Id.ToString("N"),
                    ["width"] = agent.Width,
                    ["height"] = agent.Height,
                    ["handles"] = new JsonArray(dup.Select(h => (JsonNode)h).ToArray()),
                };
                deliveryTimeout.Token.ThrowIfCancellationRequested();
                delivery.MarkPublished();
                active.HostChannel.SendControlJson(announcement);
                active.FinishTransfer(transfer);
                delivery.MarkAcknowledged();
                lock (active.DeviceGate)
                {
                    active.RequireOpen();
                    RequireRunningGeneration(session, generation, binding);
                    StartAgentBridge(active, seat);
                    // Recreate translators with empty input state, using the
                    // original capture owner and the newly published channel.
                    foreach (var node in active.Captured) AddInputReader(seat, active, node);
                }
            }
            finally
            {
                if (!published)
                {
                    try { agent.Channel.Dispose(); } finally
                    {
                        try { agent.Server.Dispose(); } finally { agent.Process.Dispose(); }
                    }
                }
            }

            RequireRunningGeneration(session, generation, binding);
            CaptureGamepads(seat, active, session.RdpSessionId);
            if (_guideUsers.TryRemove(seat.Id, out var oldGuide)) GuideButtonGuard.Release(oldGuide);
            var guideUsers = GuideButtonGuard.UsersFor(session.RdpSessionId);
            GuideButtonGuard.Engage(guideUsers);
            _guideUsers[seat.Id] = guideUsers;

            seat.StatusDetail = "Activo: imagen, audio y periféricos conectados.";
            Interlocked.Increment(ref _generation);   // que GamepadSessionIsolation reasigne los mandos
            Logger.Log($"[Seats] '{seat.Name}': sesión reiniciada; el puesto sigue en la sesión de Windows {session.RdpSessionId}.");
        }
        catch (Exception ex)
        {
            Logger.Error($"[Seats] '{seat.Name}': restart failed ({ex.Message}); explicit recovery required.");
            _sessionRestarting.TryRemove(seat.Id, out _);
            try
            {
                // Check the currently published seat before best-effort cleanup.
                // Never automatically reopen a failed input lifecycle.
                if (_activeSeats.TryGetValue(seat.Id, out var current) && ReferenceEquals(current, active))
                {
                    StopCore(seat.Id);
                    seat.State = SeatState.Error;
                    seat.ErrorMessage = ex.Message;
                }
            }
            catch (Exception ex2) { Logger.Error($"[Seats] '{seat.Name}': cleanup after restart failure failed: {ex2.Message}"); }
            return;
        }
        _sessionRestarting.TryRemove(seat.Id, out _);
        Interlocked.Increment(ref _generation);
    }

    /// <summary>Logo y "Reconectando…" en el monitor del puesto mientras su sesión no está.</summary>
    private void ShowWaiting(Seat seat, StreamSession session, ActiveSeatSession active)
    {
        // Render in the authenticated console presenter, not via a privileged
        // write to a predictable path or a cross-session file read.
        var subtitle = BackendText.Get("composite.reconnecting");
        active.HostChannel.SendControlJson(new JsonObject
        {
            ["op"] = "waiting",
            ["title"] = session.Name.Length <= 256 ? session.Name : session.Name[..256],
            ["subtitle"] = subtitle.Length <= 256 ? subtitle : subtitle[..256],
        });
        Status(seat, "Reiniciando la sesión…");
    }

    /// <summary>Espera a que la sesión vuelva a estar en marcha tras el reinicio.</summary>
    internal static void WaitSessionBack(StreamSession session, int generation)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (elapsed.Elapsed < SessionRestartTimeout)
        {
            if (Volatile.Read(ref session.LifecycleGeneration) != generation)
                throw new InvalidOperationException("The requested stream restart was superseded.");
            if (session.State == SessionState.Running && session.RdpSessionId > 0) return;
            // A restart remains Stopping until its settle delay has elapsed.
            if (session.State == SessionState.Error)
                throw new InvalidOperationException(session.ErrorMessage ?? "la sesión no volvió a arrancar");
            Thread.Sleep(200);
        }
        throw new TimeoutException("la sesión tarda demasiado en volver");
    }

    private static RdpSessionCreator.RdpLogonBinding? RequireRunningGeneration(StreamSession session,
        int generation, RdpSessionCreator.RdpLogonBinding? expected = null)
    {
        if (Volatile.Read(ref session.LifecycleGeneration) != generation ||
            session.State != SessionState.Running || session.RdpSessionId == 0)
            throw new InvalidOperationException("The stream lifecycle changed during seat operation.");
        var binding = session.RdpLogon;
        if (!session.Local)
        {
            if (expected is not null && binding != expected)
                throw new InvalidOperationException("The bound Windows logon changed during seat operation.");
            RdpSessionCreator.RequireBoundLogon(binding, session.RdpSessionId);
        }
        return binding;
    }
}
