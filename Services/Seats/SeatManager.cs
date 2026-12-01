using Microsoft.Win32.SafeHandles;
using Microsoft.Extensions.Hosting;
using OpenStreamMS.Core.Api;
using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services.Localization;
using OpenStreamMS.Services.Session;
using System.Collections.Concurrent;
using System.Diagnostics;

using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenStreamMS.Services.Seats;

/// <summary>
/// Gestiona los puestos locales: inventario de dispositivos libres, alta/edición/borrado,
/// y el ciclo de encendido/apagado de cada puesto (monitor, sesión asignada, audio y entrada).
/// Es el punto central de las fases F0–F4. Orquesta el agente de sesión y el presentador en la consola.
/// </summary>
public sealed partial class SeatManager(StreamSessionService sessions) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, Seat> _seats =
        new(SeatStore.Load().ToDictionary(s => s.Id));
    private readonly ConcurrentDictionary<Guid, ActiveSeatSession> _activeSeats = new();
    private readonly object _saveLock = new();
    private readonly SeatOperationGate _operations = new();
    private readonly ConcurrentDictionary<Guid, Task> _retiringSeats = new();

    // Only called while owning this seat's operation lease. Do not release the
    // assignment while a former reader or virtual controller still owns it.
    private void RequireRetired(Guid id)
    {
        if (!_retiringSeats.TryGetValue(id, out var retirement)) return;
        if (!retirement.IsCompletedSuccessfully)
            throw new InvalidOperationException(retirement.IsFaulted
                ? "Peripheral retirement failed; review the retained device ownership before reusing this seat."
                : "Peripheral retirement is still pending; retry after it completes.");
        _retiringSeats.TryRemove(id, out _);
    }

    // ── Ciclo de vida ──────────────────────────────────────────────────────────

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SeatHostControl.StartServer(stoppingToken);
        try { UsbCapture.LoadJournal(); }
        catch (Exception ex) { Logger.Warning($"[Seats] USB rollback requires review: {ex.Message}"); }
        // Antes de restaurar: uno que se conecte mientras tanto también vuelve a su driver.
        using var usbArrivals = UsbCapture.WatchArrivals();
        if (usbArrivals is null)
            Logger.Warning("[Seats] No se pudo vigilar la llegada de dispositivos USB: un teclado o ratón que quedó capturado se restaurará en el próximo arranque.");
        try { UsbCapture.RestoreAll(); }
        catch (Exception ex) { Logger.Warning($"[Seats] No se pudieron restaurar los drivers USB: {ex.Message}"); }
        // Dispositivos reservados para un puesto (ACL): se liberan los que quedaran de una caída,
        // y se vigila la llegada para reservar lo que se enchufe en un puerto de un puesto encendido.
        using var accessArrivals = Gamepad.GamepadSessionIsolation.Cm.WatchEnumeration((id, _) => SeatDeviceAccess.OnDeviceArrived(id));
        try { SeatDeviceAccess.RestoreAll(); }
        catch (Exception ex) { Logger.Warning($"[Seats] No se pudieron liberar los dispositivos reservados: {ex.Message}"); }
        ConsoleLockGuard.Release();   // si el servicio se cayó con un puesto encendido
        Gamepad.SteamXboxFilter.RestoreSaved();   // ídem con el filtro de Steam quitado
        // Sin puestos exclusivos nadie necesita quedarse sin apagar: el grupo Usuarios recupera el derecho.
        if (!_seats.Values.Any(s => s.ExclusiveSession)) ShutdownRight.Restore();
        Logger.Log($"[Seats] Gestor de puestos iniciado ({_seats.Count} puesto(s)).");
        // Antes de autoarrancar, que termine la comprobación de multi-RDP/RemoteIdd: decide la
        // captura de los puestos y puede quitar RemoteIdd de RDP-Tcp.
        try { await OpenStreamMS.Services.Session.RdpWrapperManager.MultiRdpChecked.WaitAsync(TimeSpan.FromSeconds(120), stoppingToken); }
        catch (TimeoutException) { Logger.Warning("[Seats] La comprobación de multi-RDP no terminó en 120 s; se autoarrancan los puestos igualmente."); }
        catch (OperationCanceledException) { await StopAllSeats(); return; }
        foreach (var seat in _seats.Values.Where(s => s.AutoStart && s.SessionId is not null))
        {
            if (UsesConsoleUser(seat.SessionId))
            {
                Logger.Warning($"[Seats] '{seat.Name}' no se autoarranca: usa el mismo usuario que la consola.");
                continue;
            }
            if (stoppingToken.IsCancellationRequested) break;
            try { Start(seat.Id); }
            catch (Exception ex) { Logger.Warning($"[Seats] Autoarranque de '{seat.Name}' falló: {ex.Message}"); }
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(1000, stoppingToken);
                WatchSeatSessions();
            }
        }
        catch (OperationCanceledException) { }

        await StopAllSeats();
    }

    private async Task StopAllSeats()
    {
        // Do not allow a queued start/restart to publish after shutdown cleanup.
        await _operations.Close();
        foreach (var seat in _seats.Values.Where(s => s.State is SeatState.Running or SeatState.Starting || _activeSeats.ContainsKey(s.Id)))
            try { StopCore(seat.Id); } catch (Exception ex) { Logger.Warning($"[Seats] Shutdown cleanup failed: {ex.Message}"); }
        StopConsoleHalf();
    }

    // ── Consulta para el aislamiento de mandos ──────────────────────────────────

    /// <summary>
    /// Cambia cada vez que un puesto se enciende o se apaga. GamepadSessionIsolation lo
    /// vigila para reasignar los mandos sin esperar a su rescan periódico.
    /// </summary>
    private volatile int _generation;
    public int Generation => _generation;

    /// <summary>Hay algún puesto encendido (otra sesión que pudo abrir ya un mando).</summary>
    public bool AnyRunning => _seats.Values.Any(s => s.State is SeatState.Running or SeatState.Starting ||
        _retiringSeats.TryGetValue(s.Id, out var retirement) && !retirement.IsCompletedSuccessfully);

    /// <summary>
    /// Sesión de Windows con la que se vio cada puesto encendido. Si cambia (la sesión se cerró y
    /// se abrió otra, o Windows reutilizó el número) los mandos tienen que seguirla.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, uint> _seatWindowsSession = new();

    /// <summary>Usuarios a los que cada puesto encendido apagó la Game Bar del mando (ver <see cref="GuideButtonGuard"/>).</summary>
    private readonly ConcurrentDictionary<Guid, IReadOnlyList<string>> _guideUsers = new();

    /// <summary>
    /// Claimed port routing. uint.MaxValue is the existing HidHide no-session
    /// reservation, not a console fallback, while the seat is transitioning.
    /// </summary>
    public bool TryGetSeatWindowsSession(string usbPort, out uint windowsSession)
    {
        windowsSession = 0;
        foreach (var seat in _seats.Values)
        {
            bool retiring = _retiringSeats.TryGetValue(seat.Id, out var retirement) && !retirement.IsCompletedSuccessfully;
            if (seat.State is not (SeatState.Running or SeatState.Starting) && !retiring && !_sessionRestarting.ContainsKey(seat.Id)) continue;
            if (!seat.Devices.Any(d => d.UsbPort.Equals(usbPort, StringComparison.OrdinalIgnoreCase))) continue;
            windowsSession = uint.MaxValue;
            if (retiring || seat.State != SeatState.Running || _sessionRestarting.ContainsKey(seat.Id) ||
                seat.SessionId is not { } sid || sessions.Get(sid) is not { } session ||
                !_activeSeats.TryGetValue(seat.Id, out var active) || !MatchesPresentation(active, session)) return true;
            windowsSession = active.WindowsSession;
            return true;
        }
        return false;
    }

    // ── Inventario ─────────────────────────────────────────────────────────────

    public IReadOnlyList<DisplayInfo> AvailableMonitors()
    {
        // Con pantalla dividida, un monitor con una mitad en uso sigue libre para la otra.
        var used = _seats.Values.Where(s => s.State == SeatState.Running && s.Monitor is { Area: SeatScreenArea.Full })
                                .Select(s => s.Monitor!.DevicePath).ToHashSet();
        // Un monitor libre: no está en el escritorio, o está pero no lo gestiona un puesto activo.
        // El principal (activo en 0,0, ver IsPrimary) también se ofrece, pero solo para pantalla dividida.
        return ConsoleDisplay.List().Where(d => !used.Contains(d.DevicePath) && !IsConsoleHalfDisplay(d)).ToList();
    }

    public IReadOnlyList<(string Id, string Name)> AvailableAudioOutputs() => SeatAudio.Outputs();

    /// <summary>Micrófonos que no usa otro puesto (un micrófono solo puede ir a una sesión).</summary>
    /// <param name="forSeat">Puesto que se está editando: el suyo cuenta como libre.</param>
    public IReadOnlyList<(string Id, string Name)> AvailableAudioInputs(Guid? forSeat = null)
    {
        var used = _seats.Values.Where(s => s.Id != forSeat && s.AudioInId is not null)
                                .Select(s => s.AudioInId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return SeatAudio.Inputs().Where(a => !used.Contains(a.Id)).ToList();
    }

    /// <param name="forSeat">Puesto que se está editando: sus propios dispositivos cuentan como libres.</param>
    public IReadOnlyList<InputDeviceInfo> AvailableInputDevices(Guid? forSeat = null)
    {
        // Los mandos asignados a una sesión de stream tampoco se ofrecen: el mismo mando en dos
        // sitios solo confunde (si coincidieran, el puesto encendido tendría prioridad).
        var used = _seats.Values.Where(s => s.Id != forSeat)
                                .SelectMany(s => s.Devices).Select(d => d.UsbPort)
                                .Concat(sessions.GetAll().SelectMany(s => s.Gamepads).Select(g => g.UsbPort))
                                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return DeviceTopology.EnumerateInputDevices().Where(d => !used.Contains(d.UsbPort)).ToList();
    }

    /// <summary>El monitor de un puesto encendido muestra su sesión: no se puede probar.</summary>
    public void TestMonitor(string devicePath)
    {
        if (_seats.Values.FirstOrDefault(s => s.State is SeatState.Running or SeatState.Starting
                                              && s.Monitor?.DevicePath == devicePath) is { } busy)
            throw new InvalidOperationException($"El monitor lo está usando el puesto '{busy.Name}'.");
        SeatIdentify.TestMonitor(devicePath);
    }

    // ── CRUD ───────────────────────────────────────────────────────────────────

    public IEnumerable<Seat> GetAll() => _seats.Values.OrderBy(s => s.CreatedAt);
    public Seat? Get(Guid id) => _seats.GetValueOrDefault(id);

    public Seat Create(Seat seat)
    {
        if (string.IsNullOrWhiteSpace(seat.Name)) throw new ArgumentException(BackendText.Get("error.seatName"));
        seat.Id = seat.Id == Guid.Empty ? Guid.NewGuid() : seat.Id;
        using var operation = _operations.Enter(seat.Id);
        lock (_saveLock)
        {
            Validate(seat, seat.Id);
            if (!_seats.TryAdd(seat.Id, seat)) throw new ArgumentException("Seat ID already exists.");
            Save();
        }
        Logger.Log($"[Seats] Puesto creado: '{seat.Name}'.");
        return seat;
    }

    public Seat Update(Guid id, Seat changes)
    {
        using var operation = _operations.Enter(id);
        RequireRetired(id);
        lock (_saveLock) return UpdateCore(id, changes);
    }

    private Seat UpdateCore(Guid id, Seat changes)
    {
        var seat = Require(id);
        if (string.IsNullOrWhiteSpace(changes.Name)) throw new ArgumentException(BackendText.Get("error.seatName"));
        if (seat.State is SeatState.Running or SeatState.Starting)
        {
            // Encendido solo se cambia lo que no toca el hardware ni la sesión: nombre y autoarranque.
            if (!SameHardware(seat, changes))
                throw new InvalidOperationException(BackendText.Get("error.stopSeat"));
            if (changes.AutoStart && UsesConsoleUser(seat.SessionId)) throw new ArgumentException(ConsoleUserAutoStartError);
            seat.Name      = changes.Name;
            seat.AutoStart = changes.AutoStart;
            Save();
            return seat;
        }
        Validate(changes, id);
        seat.Name             = changes.Name;
        seat.Monitor          = changes.Monitor;
        seat.AudioOutId       = changes.AudioOutId;
        seat.AudioOutName     = changes.AudioOutName;
        seat.AudioInId        = changes.AudioInId;
        seat.AudioInName      = changes.AudioInName;
        seat.Devices          = changes.Devices;
        seat.SessionId        = changes.SessionId;
        seat.AutoStart        = changes.AutoStart;
        seat.ExclusiveSession = changes.ExclusiveSession;
        Save();
        return seat;
    }

    /// <summary>Misma pantalla, audio, dispositivos, sesión y modo exclusivo: lo que exige apagar el puesto para cambiarlo.</summary>
    private static bool SameHardware(Seat a, Seat b)
    {
        static string Monitor(SeatMonitor? m) =>
            m is null ? "" : $"{m.DevicePath}|{m.Area}|{m.Width}|{m.Height}|{m.RefreshHz}";
        static string Devices(Seat s) =>
            string.Join(",", s.Devices.Select(d => $"{d.Kind}:{d.UsbPort}").OrderBy(x => x, StringComparer.Ordinal));
        return Monitor(a.Monitor) == Monitor(b.Monitor) &&
               (a.AudioOutId ?? "") == (b.AudioOutId ?? "") &&
               (a.AudioInId ?? "") == (b.AudioInId ?? "") &&
               Devices(a) == Devices(b) &&
               a.SessionId == b.SessionId &&
               a.ExclusiveSession == b.ExclusiveSession;
    }

    /// <summary>El autoarranque solo afecta al próximo arranque del servicio: se puede cambiar con el puesto encendido.</summary>
    public Seat SetAutoStart(Guid id, bool autoStart)
    {
        var seat = Require(id);
        if (autoStart && UsesConsoleUser(seat.SessionId)) throw new ArgumentException(ConsoleUserAutoStartError);
        seat.AutoStart = autoStart;
        Save();
        return seat;
    }

    /// <summary>
    /// Un monitor (o una mitad, con pantalla dividida), un puerto USB o una sesión solo pueden
    /// pertenecer a un puesto: dos puestos pintando en el mismo sitio o metiendo entrada en la
    /// misma sesión se pisarían.
    /// </summary>
    private void Validate(Seat candidate, Guid selfId)
    {
        if (candidate.AutoStart && UsesConsoleUser(candidate.SessionId))
            throw new ArgumentException(ConsoleUserAutoStartError);
        if (candidate.Monitor is { Area: SeatScreenArea.Full } full &&
            ConsoleDisplay.List().Any(d => d.DevicePath == full.DevicePath && IsConsoleMonitor(d)))
            throw new ArgumentException(BackendText.Get("error.primaryMonitor"));
        foreach (var other in _seats.Values.Where(s => s.Id != selfId))
        {
            if (candidate.Monitor is { } m && other.Monitor is { } om && m.Overlaps(om))
                throw new ArgumentException(om.Area == SeatScreenArea.Full
                    ? $"El monitor ya está asignado al puesto '{other.Name}'."
                    : $"Esa parte del monitor se solapa con la del puesto '{other.Name}'.");
            if (candidate.SessionId is { } sid && other.SessionId == sid)
                throw new ArgumentException(BackendText.Get("error.assigned"));
            if (candidate.AudioInId is { } mic && string.Equals(other.AudioInId, mic, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"El micrófono ya está asignado al puesto '{other.Name}'.");
            var shared = candidate.Devices.FirstOrDefault(d =>
                other.Devices.Any(o => o.UsbPort.Equals(d.UsbPort, StringComparison.OrdinalIgnoreCase)));
            if (shared is not null)
                throw new ArgumentException(BackendText.Get("error.assigned"));
        }
    }

    public void Delete(Guid id)
    {
        using var operation = _operations.Enter(id);
        var seat = Require(id);
        if (seat.State is SeatState.Running or SeatState.Starting || _activeSeats.ContainsKey(id)) StopCore(id);
        RequireRetired(id);
        lock (_saveLock)
        {
            _seats.TryRemove(id, out _);
            Save();
        }
        Logger.Log($"[Seats] Puesto borrado: '{seat.Name}'.");
    }

    // ── Encendido / apagado ──────────────────────────────────────────────────

    public void Start(Guid id)
    {
        var operation = _operations.Enter(id);
        try
        {
            var seat = Require(id);
            if (seat.State == SeatState.Running) { operation.Dispose(); return; }
            var session = PrepareStart(seat);
            _ = Task.Run(() => { using (operation) DoStart(seat, session); });
        }
        catch { operation.Dispose(); throw; }
    }

    private StreamSession PrepareStart(Seat seat)
    {
        RequireRetired(seat.Id);
        if (seat.SessionId is not { } sessionId) throw new InvalidOperationException(BackendText.Get("error.assigned"));
        var session = sessions.Get(sessionId) ?? throw new InvalidOperationException(BackendText.Get("error.assigned"));
        if (session.CompositeOf is not null) throw new InvalidOperationException(BackendText.Get("error.compositeInUse", session.Name));
        seat.State = SeatState.Starting;
        seat.ErrorMessage = null;
        Interlocked.Increment(ref _generation);
        return session;
    }

    private void DoStart(Seat seat, StreamSession session)
    {
        try
        {
            // 1. Arrancar la sesión si hace falta.
            if (session.State is not (SessionState.Running or SessionState.Starting))
            {
                Status(seat, "Arrancando la sesión…");
                sessions.Start(session.Id);
            }
            WaitSessionRunning(session);
            int generation = Volatile.Read(ref session.LifecycleGeneration);
            var binding = RequireRunningGeneration(session, generation);

            // 2. Modo exclusivo: la sesión deja de servirse por Moonlight/Artemis.
            if (seat.ExclusiveSession)
                sessions.PauseSunshine(session.Id, $"puesto '{seat.Name}'");

            // 3. Encender el monitor del puesto (añadirlo al escritorio). Si es el principal y la
            //    consola tenía una parte, se la quita: al terminar se rehace con lo que quede libre
            //    (si no queda nada, la consola queda detrás solo como anfitriona).
            if (seat.Monitor is not null)
            {
                if (_consoleHalf?.MonitorPath == seat.Monitor.DevicePath) StopConsoleHalf();
                Status(seat, "Encendiendo el monitor…");
                if (!ConsoleDisplay.Activate(seat.Monitor.DevicePath))
                    Logger.Warning($"[Seats] '{seat.Name}': no se pudo activar el monitor; se presentará igualmente si ya estaba activo.");
            }

            // 4. Ajustar la pantalla RDP al monitor: la resolución fijada en el puesto o, si
            //    no hay, la que Windows le haya dado al encenderlo.
            //    Tras un reajuste (_resized puesto) la sesión puede estar en otro modo aunque el
            //    nuevo coincida con el suyo: se reconecta igualmente.
            //    El micrófono del puesto también va en la conexión RDP: si lo hay, se reconecta
            //    siempre (y al apagar se reconecta sin él).
            string? mic = MicrophoneFor(seat);
            var target = seat.Monitor is { } mon && ResolveMode(mon, session) is { } m
                ? m : (Width: session.RdpWidth, Height: session.RdpHeight, Hz: session.RdpFrameRate);
            bool own = target.Width == session.RdpWidth && target.Height == session.RdpHeight && target.Hz == session.RdpFrameRate;
            if (!own || mic is not null || _resized.ContainsKey(seat.Id))
            {
                Status(seat, mic is null
                    ? $"Ajustando la sesión a {target.Width}x{target.Height} @ {target.Hz} Hz…"
                    : $"Conectando la sesión a {target.Width}x{target.Height} @ {target.Hz} Hz con el micrófono…");
                sessions.ReconnectRdp(session.Id, target.Width, target.Height, target.Hz, mic);
            }
            if (own && mic is null) _resized.TryRemove(seat.Id, out _);
            else _resized[seat.Id] = 0;

            // 5. Mandos del puesto → la sesión (lo aplica GamepadSessionIsolation con los
            //    puertos USB de seat.Devices; aquí solo se registra la intención).
            Logger.Log($"[Seats] '{seat.Name}': {seat.Devices.Count} dispositivo(s) asignados a la sesión {session.RdpSessionId}.");
            // Un puerto vacío arranca el puesto sin ese aparato: que quede claro por qué.
            foreach (var d in seat.Devices.Where(d => !DeviceTopology.IsPortPresent(d.UsbPort)))
                Logger.Warning($"[Seats] '{seat.Name}': no hay nada conectado en el puerto de '{d.Label}' ({d.Kind}, {d.UsbPort}). " +
                               "Si lo cambiaste de puerto, de hub o de dock, vuelve a asignarlo.");
            RequireRunningGeneration(session, generation, binding);
            ReserveDevices(seat, session.RdpSessionId);

            // 6. Lanzar agente en la sesión y presentador en la consola.
            //    Si el puesto pide contraseña, el agente corre como SYSTEM en la sesión: es la única
            //    forma de capturar la pantalla de bloqueo (escritorio seguro) e inyectarle el teclado.
            bool requiresLogin = RequiresLogin(seat, session);
            var activeSession = OpenPresentation(seat, session.RdpSessionId, asSystem: requiresLogin, agentArgs: "",
                // Antes de que el monitor muestre nada: el puesto arranca en la pantalla de bloqueo.
                beforePresenter: requiresLogin ? () => LockSession(seat, session) : null,
                binding: binding, verify: () => RequireRunningGeneration(session, generation, binding));
            activeSession.StreamGeneration = generation;
            activeSession.WindowsSession = session.RdpSessionId;
            activeSession.LogonBinding = binding;
            _activeSeats[seat.Id] = activeSession;
            RequireRunningGeneration(session, generation, binding);
            StartBridge(activeSession, seat);

            // 7. Ratones y teclados del puesto: fuera de la consola (WinUSB) y directos a la sesión.
            CaptureInputDevices(seat, activeSession);
            RequireRunningGeneration(session, generation, binding);
            //    Y sus mandos: fuera de Windows (WinUSB) y a la sesión como mando virtual OsmsPad.
            CaptureGamepads(seat, activeSession, session.RdpSessionId);
            RequireRunningGeneration(session, generation, binding);

            // El bloqueo de la consola puede tapar los monitores de los puestos;
            // no deshabilitar las políticas de bloqueo del usuario para evitarlo.

            // El botón Guía de cualquier mando abre la Game Bar en todas las sesiones: se apaga
            // para la del puesto y la de la consola mientras el puesto esté encendido.
            var guideUsers = GuideButtonGuard.UsersFor(session.RdpSessionId);
            GuideButtonGuard.Engage(guideUsers);
            _guideUsers[seat.Id] = guideUsers;

            seat.State = SeatState.Running;
            seat.StatusDetail = "Activo: imagen, audio y periféricos conectados.";
            Interlocked.Increment(ref _generation);   // que GamepadSessionIsolation reasigne los mandos
            Logger.Log($"[Seats] Puesto '{seat.Name}' activo.");
            OpenStreamMS.Services.Extensions.ExtensionManager.Fire(
                OpenStreamMS.Services.Extensions.ExtensionEvent.SeatStart,
                StreamSessionService.HookContextFor(session) with { SeatId = seat.Id, SeatName = seat.Name });

            if (seat.Monitor is not null) TryStartConsoleArea(seat.Monitor);
        }
        catch (Exception ex)
        {
            Logger.Error($"[Seats] '{seat.Name}' no pudo arrancar: {ex.Message}");
            try { StopCore(seat.Id); } catch { /* best effort */ }
            seat.State = SeatState.Error;
            seat.ErrorMessage = ex.Message;
        }
    }

    /// <summary>Agente de captura recién conectado y las texturas que comparte.</summary>
    private sealed record AgentLink(NamedPipeServerStream Server, SeatChannel Channel, SafeProcessHandle Process,
                                    int Width, int Height, uint LuidLow, int LuidHigh, long[] Handles);

    /// <summary>Lanza el agente en una sesión de Windows y espera a que comparta sus texturas.</summary>
    private AgentLink LaunchAgent(Seat seat, uint windowsSession, bool asSystem, string agentArgs,
                                  RdpSessionCreator.RdpLogonBinding? binding = null)
    {
        Status(seat, "Iniciando agente de captura e imagen...");
        var identity = binding ?? HandleBroker.CaptureConsole();
        if (identity.SessionId != windowsSession) throw new InvalidOperationException("Agent logon does not match its destination.");
        void VerifyLogon()
        {
            if (binding is not null) RdpSessionCreator.RequireBoundLogon(binding, windowsSession);
            else HandleBroker.RequireConsole(identity);
        }
        var agentPipe = SeatPipes.NewName("agent");
        var agentServer = SeatPipes.CreateServer(agentPipe, asSystem
            ? new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) : identity.AccountSid);
        SafeProcessHandle? launched = null;
        try
        {
            VerifyLogon();
            int agentPid = new ProcessInSession().LaunchInSession(
                windowsSession,
                Environment.ProcessPath!,
                $"--seat-agent {agentPipe} {agentArgs}".TrimEnd(),
                asSystem: asSystem,
                expectedAccountSid: asSystem ? null : identity.AccountSid,
                expectedLogonId: asSystem ? null : identity.LogonId, retainProcessHandle: h => launched = h);
            var process = launched ?? throw new InvalidOperationException("Agent process handle was not retained.");

            using var agentTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            SeatPipes.AcceptFrom(agentServer, pid => pid == agentPid && HandleBroker.IsLivePeer(process, pid) && SeatPipes.ClientInSession(agentServer, windowsSession), "agente", agentTimeoutCts.Token);
            var agentChannel = new SeatChannel(agentServer);

            var texJson = agentChannel.ReceiveHandshakeAsync(agentTimeoutCts.Token).GetAwaiter().GetResult();
            if (texJson["op"]?.GetValue<string>() != "textures")
                throw new InvalidDataException("Invalid agent texture announcement.");
            int width = texJson["width"]?.GetValue<int>() ?? 0;
            int height = texJson["height"]?.GetValue<int>() ?? 0;
            if (width is < 1 or > 16384 || height is < 1 or > 16384 ||
                texJson["handles"] is not JsonArray { Count: 3 } handles)
                throw new InvalidDataException("Invalid agent texture dimensions or ring size.");
            var values = handles.Select(h => h!.GetValue<long>()).ToArray();
            if (values.Any(h => h <= 0) || values.Distinct().Count() != values.Length)
                throw new InvalidDataException("Invalid agent texture handles.");
            uint luidLow = texJson["luidLow"]?.GetValue<uint>() ?? 0;
            int luidHigh = texJson["luidHigh"]?.GetValue<int>() ?? 0;
            if (!HandleBroker.ValidAdapter(luidLow, luidHigh))
                throw new InvalidDataException("Missing agent adapter identity.");
            VerifyLogon();
            if (!HandleBroker.IsLivePeer(process, agentPid)) throw new InvalidOperationException("Agent exited during handshake.");
            return new AgentLink(agentServer, agentChannel, process, width, height,
                luidLow, luidHigh, values);
        }
        catch
        {
            try { agentServer.Dispose(); } finally { launched?.Dispose(); }
            throw;
        }
    }

    /// <summary>
    /// Lanza el agente en la sesión de Windows <paramref name="windowsSession"/> y el presentador en
    /// la consola, le pasa al presentador las texturas del agente y devuelve el conjunto conectado
    /// (sin puente: lo arranca quien lo llama).
    /// </summary>
    /// <param name="agentArgs">Argumentos extra de --seat-agent (p. ej. --output para la consola).</param>
    /// <param name="beforePresenter">Se ejecuta con el agente ya capturando y antes de mostrar nada.</param>
    /// <param name="extraInit">Campos añadidos al mensaje init del presentador.</param>
    private ActiveSeatSession OpenPresentation(Seat seat, uint windowsSession, bool asSystem, string agentArgs,
                                               Action? beforePresenter = null, JsonObject? extraInit = null,
                                               RdpSessionCreator.RdpLogonBinding? binding = null, Action? verify = null)
    {
        verify?.Invoke();
        var agent = LaunchAgent(seat, windowsSession, asSystem, agentArgs, binding);
        var (agentServer, agentChannel, agentProcess, width, height, luidLow, luidHigh, agentHandles) = agent;

        NamedPipeServerStream? hostServer = null;
        SafeProcessHandle? hostProcess = null;
        try
        {
            beforePresenter?.Invoke();

            // Preparar tubería para SeatHost
            var hostPipe = SeatPipes.NewName("host");
            var console = HandleBroker.CaptureConsole();
            hostServer = SeatPipes.CreateServer(hostPipe, console.AccountSid);

            Status(seat, "Iniciando presentador en la consola...");
            hostProcess = SeatHostControl.RequestOpenSeat(seat.Id, hostPipe, seat.Monitor, seat.AudioOutId, seat.Devices, console);

            // El presentador (icono de bandeja o --seat-host) corre en la consola. Las texturas,
            // que muestran el escritorio de la sesión, se duplican al proceso que está realmente
            // al otro lado de la tubería, no al PID que diga el mensaje.
            using var hostTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            SeatPipes.AcceptFrom(hostServer, pid => HandleBroker.IsLivePeer(hostProcess, pid) && SeatPipes.ClientInSession(hostServer, console.SessionId), "presentador", hostTimeoutCts.Token);
            var hostChannel = new SeatChannel(hostServer);

            var hostReady = hostChannel.ReceiveHandshakeAsync(hostTimeoutCts.Token).GetAwaiter().GetResult();
            if (hostReady["op"]?.GetValue<string>() != "ready")
                throw new InvalidDataException("Invalid presenter handshake.");

            verify?.Invoke();
            HandleBroker.RequirePresenter(hostProcess, console);
            // Duplicate only between the retained process objects.
            using var delivery = HandleBroker.BeginTextureDelivery(hostProcess, hostTimeoutCts.Token);
            verify?.Invoke();
            HandleBroker.RequirePresenter(hostProcess, console);
            var dupHandles = delivery.StageRing(agentProcess, agentHandles, luidLow, luidHigh);

            // Enviar handles duplicados y configuración inicial a SeatHost
            var transfer = new TextureTransferAck();
            var init = new JsonObject
            {
                ["op"] = "init",
                ["transferId"] = transfer.Id.ToString("N"),
                ["seatId"] = seat.Id.ToString(),
                ["width"] = width,
                ["height"] = height,
                ["luidLow"] = luidLow,
                ["luidHigh"] = luidHigh,
                ["handles"] = new JsonArray(dupHandles.Select(h => (JsonNode)h).ToArray()),
                // El presentador independiente (--seat-host, sin TrayApp) solo sabe esto por aquí.
                ["monitor"] = seat.Monitor is not null ? JsonSerializer.SerializeToNode(seat.Monitor) : null,
                ["audioOutId"] = seat.AudioOutId,
                ["devices"] = JsonSerializer.SerializeToNode(seat.Devices),
            };
            foreach (var (k, v) in extraInit ?? []) init[k] = v?.DeepClone();
            hostTimeoutCts.Token.ThrowIfCancellationRequested();
            delivery.MarkPublished();
            hostChannel.SendControlJson(init);
            transfer.Acknowledge(hostChannel.ReceiveHandshakeAsync(hostTimeoutCts.Token).GetAwaiter().GetResult());
            delivery.MarkAcknowledged();
            verify?.Invoke();
            HandleBroker.RequirePresenter(hostProcess, console);

            return new ActiveSeatSession
            {
                AgentServer = agentServer,
                AgentChannel = agentChannel,
                HostServer = hostServer,
                HostChannel = hostChannel,
                Cts = new CancellationTokenSource(),
                AgentProcess = agentProcess,
                HostProcess = hostProcess,
                ConsoleBinding = console,
                Width = width,
                Height = height,
                LuidLow = luidLow,
                LuidHigh = luidHigh,
            };
        }
        catch
        {
            // Failed verification/handshake before publication must not leave
            // a live agent or presenter waiting on an orphaned server pipe.
            try { hostServer?.Dispose(); } finally
            {
                try { agentServer.Dispose(); } finally { hostProcess?.Dispose(); agentProcess.Dispose(); }
            }
            throw;
        }
    }

    /// <param name="disconnectedFromSeat">
    /// El usuario pulsó Desconectar dentro del puesto. El puesto se apaga, pero la sesión se
    /// reconecta siempre en segundo plano a su resolución: desconectada, Windows le retira la
    /// pantalla y Sunshine no arranca ("Unable to find display", Moonlight da 503).
    /// </param>
    /// <param name="restarting">
    /// Se apaga para volver a encenderlo enseguida (<see cref="Readjust"/>): el monitor sigue en
    /// el escritorio, la sesión no vuelve a su resolución y Sunshine sigue en pausa.
    /// </param>
    /// <summary>
    /// Id de endpoint del micrófono del puesto para FreeRDP (<c>/microphone:sys:winmm,dev:</c>, con
    /// el parche de FreeRDP/patches); null si no tiene o no está conectado (entonces el puesto
    /// arranca sin micrófono y se avisa en el log).
    /// </summary>
    private static string? MicrophoneFor(Seat seat)
    {
        if (seat.AudioInId is not { } id) return null;
        if (SeatAudio.Inputs().Any(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase))) return id;
        Logger.Warning($"[Seats] '{seat.Name}': el micrófono '{seat.AudioInName}' no está conectado; el puesto arranca sin micrófono.");
        return null;
    }

    public void Stop(Guid id, bool disconnectedFromSeat = false, bool restarting = false)
    {
        using var operation = _operations.Enter(id);
        StopCore(id, disconnectedFromSeat, restarting);
    }

    private void StopCore(Guid id, bool disconnectedFromSeat = false, bool restarting = false)
    {
        var seat = Require(id);

        // Ganchos de extensiones: con el puesto y su sesión aún en marcha.
        if (seat.State == SeatState.Running && seat.SessionId is { } hookSid && sessions.Get(hookSid) is { } hookSession)
            OpenStreamMS.Services.Extensions.ExtensionManager.Fire(
                OpenStreamMS.Services.Extensions.ExtensionEvent.SeatStop,
                StreamSessionService.HookContextFor(hookSession) with { SeatId = seat.Id, SeatName = seat.Name });

        // Antes que nada: el monitor físico vuelve a ser el principal de la consola.
        if (seat.Monitor is { } sm && _consoleHalf?.MonitorPath == sm.DevicePath) StopConsoleHalf();

        if (_guideUsers.TryRemove(id, out var guideUsers)) GuideButtonGuard.Release(guideUsers);

        if (_activeSeats.TryRemove(id, out var active))
        {
            _retiringSeats[id] = active.Retirement;
            _ = active.Retirement.ContinueWith(_ => Interlocked.Increment(ref _generation), TaskScheduler.Default);
            active.Dispose();
        }
        if (_reservedPorts.TryRemove(id, out var reserved)) reserved.Dispose();
        SeatHostControl.RequestCloseSeat(id);

        // Con pantalla dividida, el monitor sigue en el escritorio mientras la otra mitad esté en uso.
        if (seat.Monitor is { } mon && !restarting && !SharesMonitorWithActiveSeat(seat))
            ConsoleDisplay.Deactivate(mon.DevicePath);

        if (seat.SessionId is { } sid && !restarting &&
            (active is null || sessions.Get(sid) is { } ownedStream && MatchesPresentation(active, ownedStream)))
        {
            // Devolver la sesión a su resolución propia si el puesto la cambió.
            if ((_resized.TryRemove(seat.Id, out _) | disconnectedFromSeat) && sessions.Get(sid) is { State: SessionState.Running } s)
            {
                try { sessions.ReconnectRdp(sid, s.RdpWidth, s.RdpHeight, s.RdpFrameRate); }
                catch (Exception ex) { Logger.Warning($"[Seats] '{seat.Name}': no se pudo restaurar la resolución de la sesión: {ex.Message}"); }
            }
            if (seat.ExclusiveSession) sessions.ResumeSunshine(sid);
        }

        seat.State = SeatState.Stopped;
        seat.StatusDetail = _retiringSeats.TryGetValue(id, out var retirement) && !retirement.IsCompletedSuccessfully
            ? "Peripheral retirement pending or failed; retry only after completion."
            : disconnectedFromSeat ? "Desconectado desde el puesto. Enciéndelo de nuevo desde OpenStreamMS." : null;
        if (!restarting && !_seats.Values.Any(s => s.State is SeatState.Running or SeatState.Starting))
            ConsoleLockGuard.Release();
        Interlocked.Increment(ref _generation);   // los mandos del puesto vuelven a la consola
        Logger.Log($"[Seats] Puesto '{seat.Name}' detenido.");

        // Si quedan puestos en el principal, la consola vuelve con la parte que ahora quede libre.
        if (!restarting && seat.Monitor is { } m &&
            _seats.Values.FirstOrDefault(s => s.Id != id && s.State == SeatState.Running && s.Monitor?.DevicePath == m.DevicePath) is { } other)
            TryStartConsoleArea(other.Monitor!);
    }

    /// <summary>Puertos reservados por ACL para cada puesto encendido (ver <see cref="SeatDeviceAccess"/>).</summary>
    private readonly ConcurrentDictionary<Guid, SeatDeviceAccess.Reservation> _reservedPorts = new();

    /// <summary>El mando de ese puerto se puede sacar de Windows y leer desde aquí (ver <see cref="CaptureGamepads"/>).</summary>
    private static bool CanCapturePad(string usbPort) =>
        Gamepad.PadCapture.Available && Gamepad.PadCapture.FindTargets(usbPort) is not null;

    /// <summary>
    /// Mandos del puesto fuera de Windows, como el teclado y el ratón: todas las interfaces de su
    /// USB pasan a WinUSB y el servicio los lee y los entrega a un mando X360 de ViGEmBus aislado
    /// en la sesión del puesto. Ni la consola ni otra sesión pueden abrir el físico (Steam incluido).
    /// Los que no se saben leer (no son Xbox 360, o ViGEmBus no está) siguen con HidHide y la ACL.
    /// </summary>
    private void CaptureGamepads(Seat seat, ActiveSeatSession active, uint windowsSession)
    {
        var ports = seat.Devices.Where(d => d.Kind == SeatDeviceKind.Gamepad)
                                .Select(d => d.UsbPort).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ports.Count == 0) return;
        if (!Gamepad.PadCapture.Available)
        {
            Logger.Log($"[Seats] '{seat.Name}': ViGEmBus no está instalado; los mandos se aíslan con HidHide.");
            return;
        }
        Status(seat, "Separando los mandos del puesto…");
        lock (active.DeviceGate)
        {
            active.RequireOpen();
            active.Pads = new Gamepad.SeatPadCapture(seat.Name, windowsSession, ports);
            active.Pads.Start();
        }
    }

    /// <summary>
    /// Reserva para el usuario del puesto (ACL del dispositivo) sus otros dispositivos USB y sus
    /// mandos. A los mandos HidHide solo los oculta en sus nodos HID y Xbox: Steam los abre también
    /// por el dispositivo USB compuesto (acceso USB directo), donde HidHide no está, y los seguía
    /// leyendo desde la consola. Teclados y ratones no: van por WinUSB.
    /// </summary>
    private void ReserveDevices(Seat seat, uint windowsSession)
    {
        var ports = seat.Devices
            .Where(d => d.Kind == SeatDeviceKind.Other ||
                        (d.Kind == SeatDeviceKind.Gamepad && !CanCapturePad(d.UsbPort)))
            .Select(d => d.UsbPort).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ports.Count == 0) return;

        if (SeatDeviceAccess.UserSidOfSession(windowsSession) is not { } sid)
        {
            Logger.Warning($"[Seats] '{seat.Name}': no se pudo saber el usuario de la sesión {windowsSession}; " +
                           "sus otros dispositivos USB quedan visibles en todas las sesiones.");
            return;
        }
        Status(seat, "Reservando los dispositivos USB del puesto…");
        var reservation = new SeatDeviceAccess.Reservation();
        // Publish the lifecycle before changing devices, so a concurrent stop
        // can retire it even if the first reservation has not yet started.
        if (!_reservedPorts.TryAdd(seat.Id, reservation))
        {
            reservation.Dispose();
            throw new InvalidOperationException("A device reservation lifecycle is already tracked for this seat.");
        }
        foreach (var port in ports)
            reservation.Reserve(port, sid, seat.Name);
    }

    /// <summary>
    /// Pasa los ratones y teclados del puesto a WinUSB y los lee desde aquí: la consola deja de
    /// recibirlos por completo. Si alguno no se puede capturar, sigue por Raw Input (el
    /// presentador de la consola lo reenvía, con el escudo).
    /// </summary>
    private void CaptureInputDevices(Seat seat, ActiveSeatSession active)
    {
        var nodes = seat.Devices.Where(d => d.Kind is SeatDeviceKind.Mouse or SeatDeviceKind.Keyboard)
                                .SelectMany(d => UsbCapture.FindTargets(d.UsbPort))
                                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (nodes.Count == 0) return;

        Status(seat, "Separando el ratón y el teclado del puesto…");
        lock (active.DeviceGate)
        {
            active.RequireOpen();
            foreach (var node in nodes)
            {
                if (!UsbCapture.Capture(node, active.CaptureOwner))
                {
                    Logger.Warning($"[Seats] '{seat.Name}': {node} sigue compartido con la consola (Raw Input).");
                    continue;
                }
                active.Captured.Add(node);
                AddInputReader(seat, active, node);
            }
        }
        Logger.Log($"[Seats] '{seat.Name}': {active.Captured.Count} de {nodes.Count} interfaz(es) de entrada separadas de la consola.");
    }

    // Called under DeviceGate. Never retarget a running reader to a newer agent.
    private static void AddInputReader(Seat seat, ActiveSeatSession active, string node)
    {
        var channel = active.AgentChannel;
        int sent = 0;
        bool failLogged = false;
        active.Readers.Add(new UsbHidReader(node, ev =>
        {
            try
            {
                ev.Qpc = Stopwatch.GetTimestamp();
                channel.Send(SeatMsg.Input, MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref ev, 1)));
                if (++sent is 1 or 100 or 1000)
                    Logger.Log($"[SeatUsb] {sent} evento(s) enviados al agente de '{seat.Name}' (sin datos de entrada).");
            }
            catch (Exception ex) when (!active.Cts.IsCancellationRequested)
            {
                if (!failLogged) { failLogged = true; Logger.Warning($"[SeatUsb] No se pudo enviar la entrada al agente de '{seat.Name}': {ex.Message}"); }
            }
            catch { /* el puesto se está apagando */ }
        }));
    }

    // ── Parte de la consola ─────────────────────────────────────────────────────
    //
    // Los puestos del monitor principal dejan el resto a la consola. Para que la consola tenga un
    // escritorio de verdad de ese tamaño (barra de tareas, Inicio, notificaciones, pantalla
    // completa), se le crea una pantalla virtual (SudoVDA) de esa parte y se hace principal; un
    // agente la captura y el presentador la pinta en su parte del monitor físico, igual que un
    // puesto. El cursor de la consola se queda en la pantalla virtual (ConsoleShare).
    // La consola se queda la parte libre más grande (SeatAreas.Cover); si lo libre tiene forma de
    // L, lo que sobra se tapa de negro para que no asome el escritorio físico de detrás.
    // Cada vez que un puesto del principal se enciende o se apaga, se rehace.
    // Sin SudoVDA, con mitades queda el respaldo de la barra de aplicación (ConsoleShare.Set).

    private sealed class ConsoleHalf
    {
        public required string MonitorPath { get; init; }
        public required VirtualDisplay Display { get; init; }
        public required Seat Presentation { get; init; }
        public ActiveSeatSession? Active { get; set; }
    }

    private readonly object _consoleHalfLock = new();
    private ConsoleHalf? _consoleHalf;

    /// <summary>La pantalla virtual de la consola: no es un monitor que se pueda asignar.</summary>
    private bool IsConsoleHalfDisplay(DisplayInfo d) =>
        _consoleHalf is { } h && d.AdapterLow == h.Display.AdapterLow && d.TargetId == h.Display.TargetId;

    /// <summary>
    /// Monitor principal de la consola: el que está en (0,0) o, con la parte de la consola activa,
    /// el físico que la pantalla virtual ha desplazado.
    /// </summary>
    public bool IsConsoleMonitor(DisplayInfo d) =>
        _consoleHalf?.MonitorPath == d.DevicePath || (IsPrimary(d) && !IsConsoleHalfDisplay(d));

    /// <summary>
    /// Si el monitor es el principal y le quedan celdas libres, la consola pasa a la parte libre
    /// más grande con su propia pantalla virtual. Si algo falla, los puestos siguen igual.
    /// </summary>
    private void TryStartConsoleArea(SeatMonitor mon)
    {
        lock (_consoleHalfLock)
        {
            if (_consoleHalf is not null) return;
            var on = _seats.Values.Where(s => s.State is SeatState.Running or SeatState.Starting
                                              && s.Monitor?.DevicePath == mon.DevicePath).ToList();
            int free = SeatAreas.AllCells;
            foreach (var s in on) free &= ~SeatAreas.Cells(s.Monitor!.Area);
            var parts = SeatAreas.Cover(free);
            if (on.Count == 0 || parts.Count == 0) return;
            var live = ConsoleDisplay.List().FirstOrDefault(d => d.DevicePath == mon.DevicePath);
            if (live is null || !IsPrimary(live) || live.Width <= 0 || live.Height <= 0) return;
            if (!ConsoleSession.TryGetUser(out var consoleId, out _, out _)) return;

            var area = parts[0];
            var presentation = new Seat
            {
                Id = Guid.NewGuid(), Name = "Consola", State = SeatState.Running,
                Monitor = new SeatMonitor { DevicePath = mon.DevicePath, FriendlyName = mon.FriendlyName, Area = area },
            };
            var (_, _, w, h) = presentation.Monitor.Region(0, 0, live.Width, live.Height);
            var display = VirtualDisplay.TryCreate(w, h, live.RefreshHz > 0 ? live.RefreshHz : 60);
            if (display is null) return;   // respaldo: barra de aplicación

            var half = new ConsoleHalf { MonitorPath = mon.DevicePath, Display = display, Presentation = presentation };
            _consoleHalf = half;
            try
            {
                // La pantalla tarda un poco en aparecer en la consola.
                string id = $"target:{display.AdapterLow}:{display.TargetId}";
                DisplayInfo? vdd = null;
                for (int i = 0; i < 25 && vdd is not { Active: true, Gdi: not null }; i++)
                {
                    Thread.Sleep(200);
                    vdd = ConsoleDisplay.List().FirstOrDefault(IsConsoleHalfDisplay);
                }
                if (vdd is not { Active: true, Gdi: { } gdi })
                    throw new InvalidOperationException("la pantalla virtual no apareció en la consola");
                if (!ConsoleDisplay.MakePrimary(id, gatherFrom: mon.DevicePath))
                    throw new InvalidOperationException("no se pudo hacer principal la pantalla virtual");

                // Agente como SYSTEM: también captura el escritorio seguro (UAC) de la consola.
                // "blank": partes libres que no son de la consola (forma de L), tapadas de negro.
                half.Active = OpenPresentation(presentation, consoleId, asSystem: true, agentArgs: $"--output {gdi} --no-audio",
                    extraInit: new JsonObject
                    {
                        ["consoleClip"] = new JsonObject { ["x"] = 0, ["y"] = 0, ["w"] = vdd.Width, ["h"] = vdd.Height },
                        ["blank"] = new JsonArray(parts.Skip(1).Select(p => (JsonNode)p.ToString()).ToArray()),
                    });
                StartBridge(half.Active, presentation);
                Logger.Log($"[Seats] La consola ocupa la parte {area} de '{mon.FriendlyName}' con su propia pantalla de {vdd.Width}x{vdd.Height}" +
                           (parts.Count > 1 ? $"; tapado: {string.Join(", ", parts.Skip(1))}." : "."));
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Seats] No se pudo dar a la consola su parte ({ex.Message}); queda el respaldo.");
                StopConsoleHalf();
            }
        }
    }

    /// <summary>Devuelve el monitor físico a la consola y quita la pantalla virtual.</summary>
    private void StopConsoleHalf()
    {
        lock (_consoleHalfLock)
        {
            if (_consoleHalf is not { } half) return;
            half.Presentation.State = SeatState.Stopped;
            half.Active?.Dispose();
            SeatHostControl.RequestCloseSeat(half.Presentation.Id);
            // Primero el físico vuelve a ser el principal; después se quita la virtual.
            if (!ConsoleDisplay.MakePrimary(half.MonitorPath))
                Logger.Warning("[Seats] No se pudo devolver el monitor principal a la consola; se recupera al quitar la pantalla virtual.");
            half.Display.Dispose();
            _consoleHalf = null;
            Logger.Log("[Seats] La consola vuelve a tener su monitor entero.");
        }
    }

    // ── Usuario del puesto: contraseña y autoarranque ──────────────────────────

    private const string ConsoleUserAutoStartError =
        "This seat uses the same user as the console: it cannot start on its own. Start it from OpenStreamMS or assign it another session.";

    /// <summary>Usuario de la consola: el que tiene sesión ahora o, si aún no, el del inicio automático.</summary>
    private static string? ConsoleUserName()
    {
        if (ConsoleSession.TryGetUser(out _, out _, out var user)) return user;
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon");
        return key?.GetValue("DefaultUserName") as string is { Length: > 0 } u ? u : null;
    }

    /// <summary>La sesión del puesto es del mismo usuario de Windows que la consola (no aislada).</summary>
    private bool UsesConsoleUser(Guid? sessionId)
    {
        if (sessionId is not { } sid || sessions.Get(sid) is not { } s || s.Isolated) return false;
        var console = ConsoleUserName();
        string user = s.Username.Contains('\\') ? s.Username[(s.Username.LastIndexOf('\\') + 1)..] : s.Username;
        return console is not null && string.Equals(user, console, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Pide la contraseña al encender: puesto exclusivo con un usuario normal de Windows que no
    /// es el de la consola. Con usuario aislado/efímero no hay contraseña que pedir; si la sesión
    /// no es exclusiva se comparte con Moonlight y no se bloquea; tampoco se bloquea
    /// automáticamente al usuario de consola, que conserva sus políticas de bloqueo.
    /// </summary>
    private bool RequiresLogin(Seat seat, StreamSession session) =>
        seat.ExclusiveSession && !session.Isolated && !UsesConsoleUser(seat.SessionId);

    /// <summary>Bloquea la sesión del puesto desde dentro (LockWorkStation con el usuario de la sesión).</summary>
    private void LockSession(Seat seat, StreamSession session)
    {
        try
        {
            Status(seat, "Bloqueando la sesión: el puesto pedirá la contraseña…");
            var binding = session.RdpLogon ?? throw new InvalidOperationException("Missing bound logon for seat lock.");
            RdpSessionCreator.RequireBoundLogon(binding, session.RdpSessionId);
            new ProcessInSession().LaunchInSession(binding.SessionId,
                Path.Combine(Environment.SystemDirectory, "rundll32.exe"), "user32.dll,LockWorkStation",
                waitForExit: true, waitTimeoutMs: 5000,
                expectedAccountSid: binding.AccountSid, expectedLogonId: binding.LogonId);
            Logger.Log($"[Seats] '{seat.Name}': sesión bloqueada; pedirá la contraseña de '{session.Username}'.");
        }
        catch (Exception ex)
        {
            Logger.Warning($"[Seats] '{seat.Name}': no se pudo bloquear la sesión: {ex.Message}");
        }
    }

    // ── Desconexión desde el puesto ─────────────────────────────────────────────

    private const int WTSConnectState = 8, WTSActive = 0;
    private const int DisconnectGraceMs = 3000;   // el propio ReconnectRdp desconecta ~1,5 s
    private readonly ConcurrentDictionary<Guid, long> _disconnectedSince = new();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    /// <summary>Sesión con un cliente conectado (false si está desconectada o ya no existe).</summary>
    private static bool IsSessionConnected(uint windowsSession)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, windowsSession, WTSConnectState, out var buf, out _)) return false;
        try { return Marshal.ReadInt32(buf) == WTSActive; }
        finally { WTSFreeMemory(buf); }
    }

    /// <summary>
    /// Pulsar Desconectar (o cerrar sesión) dentro de un puesto lo apaga entero: monitor fuera,
    /// ratón y teclado devueltos a la consola, y queda apagado hasta que se encienda desde aquí.
    /// </summary>
    private static bool PresenterStillCurrent(ActiveSeatSession presentation)
    {
        try
        {
            HandleBroker.RequireConsole(presentation.ConsoleBinding);
            _ = HandleBroker.LivePid(presentation.HostProcess);
            return true;
        }
        catch (Exception) { return false; }
    }

    private void WatchSeatSessions()
    {
        lock (_consoleHalfLock)
        {
            if (_consoleHalf?.Active is { } half && !PresenterStillCurrent(half))
                try { StopConsoleHalf(); } catch (Exception ex) { Logger.Warning($"[Seats] Console presentation cleanup failed: {ex.Message}"); }
        }
        foreach (var seat in _seats.Values)
        {
            TrackSeatWindowsSession(seat);
            if (_sessionRestarting.ContainsKey(seat.Id)) { _disconnectedSince.TryRemove(seat.Id, out _); continue; }
            if (seat.State == SeatState.Running && _activeSeats.TryGetValue(seat.Id, out var presentation) &&
                (!PresenterStillCurrent(presentation) || seat.SessionId is not { } observedId || sessions.Get(observedId) is not { } observed || !MatchesPresentation(presentation, observed)))
            {
                OnPresentationLost(seat, presentation, null, "stream or console lifecycle changed outside the seat", presentation.StreamGeneration);
                continue;
            }
            if (seat.State != SeatState.Running || seat.SessionId is not { } sid ||
                sessions.Get(sid) is not { RdpSessionId: > 0 } session || IsSessionConnected(session.RdpSessionId))
            {
                _disconnectedSince.TryRemove(seat.Id, out _);
                continue;
            }
            long now = Environment.TickCount64;
            if (now - _disconnectedSince.GetOrAdd(seat.Id, now) < DisconnectGraceMs) continue;

            _disconnectedSince.TryRemove(seat.Id, out _);
            Logger.Log($"[Seats] '{seat.Name}': su sesión se desconectó desde el puesto; se apaga hasta que se encienda desde OpenStreamMS.");
            try
            {
                using var operation = _operations.Enter(seat.Id);
                if (ReferenceEquals(Get(seat.Id), seat) && seat.State == SeatState.Running &&
                    ReferenceEquals(sessions.Get(sid), session) && !IsSessionConnected(session.RdpSessionId))
                    StopCore(seat.Id, disconnectedFromSeat: true);
            }
            catch (Exception ex) { Logger.Warning($"[Seats] '{seat.Name}': no se pudo apagar tras la desconexión: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Sube <see cref="Generation"/> si la sesión de Windows de un puesto encendido cambia, para
    /// que GamepadSessionIsolation mueva sus mandos al momento en vez de en su rescan de 30 s.
    /// </summary>
    private static bool MatchesPresentation(ActiveSeatSession active, StreamSession session) =>
        session.State == SessionState.Running && session.RdpSessionId != 0 &&
        active.StreamGeneration == Volatile.Read(ref session.LifecycleGeneration) && active.WindowsSession == session.RdpSessionId &&
        (session.Local || active.LogonBinding is not null && active.LogonBinding == session.RdpLogon);

    private void TrackSeatWindowsSession(Seat seat)
    {
        uint current = seat.State == SeatState.Running && seat.SessionId is { } sid &&
                       sessions.Get(sid) is { } s && !_sessionRestarting.ContainsKey(seat.Id) &&
                       _activeSeats.TryGetValue(seat.Id, out var active) && MatchesPresentation(active, s) ? active.WindowsSession : 0;
        if (current == 0)
        {
            _seatWindowsSession.TryRemove(seat.Id, out _);
            return;
        }
        uint previous = _seatWindowsSession.GetOrAdd(seat.Id, current);
        if (previous == current) return;
        _seatWindowsSession[seat.Id] = current;
        Logger.Log($"[Seats] '{seat.Name}': la sesión de Windows pasa de {previous} a {current}; se reasignan sus mandos.");
        Interlocked.Increment(ref _generation);
    }

    /// <summary>
    /// El presentador avisa de que el monitor del puesto cambió de tamaño (PIP, otro modo):
    /// se rehace el puesto sin apagar el monitor, y al encenderse la sesión toma su modo nuevo.
    /// </summary>
    private void Readjust(Guid id, ActiveSeatSession expected)
    {
        try
        {
            using var operation = _operations.Enter(id);
            var seat = Require(id);
            if (seat.State != SeatState.Running || !_activeSeats.TryGetValue(id, out var current) || !ReferenceEquals(current, expected)) return;
            if (!_sessionRestarting.TryAdd(id, 0)) return;
            Interlocked.Increment(ref _generation);
            try
            {
                Logger.Log($"[Seats] '{seat.Name}': el monitor cambió de modo; se reajusta la sesión.");
                StopCore(id, restarting: true);
                if (_retiringSeats.TryGetValue(id, out var retirement) && !retirement.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Peripheral retirement is incomplete; readjust refused.");
                DoStart(seat, PrepareStart(seat));
            }
            finally
            {
                _sessionRestarting.TryRemove(id, out _);
                Interlocked.Increment(ref _generation);
            }
        }
        catch (Exception ex) { Logger.Warning($"[Seats] No se pudo reajustar el puesto: {ex.Message}"); }
    }

    /// <summary>Agente -> Anfitrión (vídeo, audio, cursor, control), con el agente que haya ahora.</summary>
    private void StartAgentBridge(ActiveSeatSession active, Seat seat)
    {
        var channel = active.AgentChannel;
        active.AgentBridge = Task.Run(() =>
        {
            try
            {
                while (!active.Cts.IsCancellationRequested)
                {
                    var msg = channel.Receive(SeatBridgePolicy.AgentHeader);
                    if (msg is null) break;
                    if (!SeatBridgePolicy.AgentPayload(msg.Value.Type, msg.Value.Data))
                        throw new InvalidDataException("Unauthorized agent message.");
                    active.HostChannel.Send(msg.Value.Type, msg.Value.Data);
                }
            }
            catch { }
            finally
            {
                // Un agente sustituido (reinicio de la sesión del puesto) no apaga el puesto.
                if (!active.Cts.IsCancellationRequested &&
                    ReferenceEquals(channel, active.AgentChannel))
                {
                    Logger.Warning($"[Seats] '{seat.Name}': el agente de sesión se desconectó.");
                    OnPresentationLost(seat, active, channel, "se cerró el agente de captura de la sesión");
                }
            }
        }, active.Cts.Token);
    }

    private void StartBridge(ActiveSeatSession active, Seat seat)
    {
        StartAgentBridge(active, seat);

        // Anfitrión -> Agente (entrada, control)
        Task.Run(() =>
        {
            try
            {
                while (!active.Cts.IsCancellationRequested)
                {
                    var msg = active.HostChannel.Receive(SeatBridgePolicy.HostHeader);
                    if (msg is null) break;
                    if (msg.Value.Type == SeatMsg.Json)
                    {
                        var control = SeatChannel.ParseJson(msg.Value.Data);
                        if (control["op"]?.GetValue<string>() == "textures_opened")
                        {
                            active.AcknowledgeTransfer(control);
                            continue;
                        }
                        if (!SeatBridgePolicy.HostMonitorMode(control))
                            throw new InvalidDataException("Unauthorized presenter control message.");
                        // Para el servicio, no para el agente. Fuera de este hilo: Stop cierra el canal.
                        _ = Task.Run(() => Readjust(seat.Id, active));
                        continue;
                    }
                    // Snapshot the destination before checking restart intent; never
                    // redirect a pending input write to a newly attached agent.
                    var channel = active.AgentChannel;
                    if (msg.Value.Type == SeatMsg.Input && _sessionRestarting.ContainsKey(seat.Id)) continue;
                    try { channel.Send(msg.Value.Type, msg.Value.Data); }
                    catch (Exception) when (_sessionRestarting.ContainsKey(seat.Id)) { }
                }
            }
            catch { }
            finally
            {
                if (!active.Cts.IsCancellationRequested)
                {
                    Logger.Warning($"[Seats] '{seat.Name}': el presentador de la consola se desconectó.");
                    OnPresentationLost(seat, active, null, "se cerró el presentador de la consola (icono de bandeja)");
                }
            }
        }, active.Cts.Token);
    }

    /// <summary>
    /// El agente o el presentador se cortaron sin que nadie lo pidiera (Salir en el icono de
    /// bandeja, proceso cerrado o caído): el puesto no puede seguir a medias, se apaga del todo
    /// (teclado y ratón devueltos, resolución restaurada y, si la consola tenía su mitad, el
    /// monitor físico vuelve a ser el principal). Se enciende de nuevo desde OpenStreamMS.
    /// Los cortes pedidos (Stop, Readjust) cancelan antes el puente y no llegan aquí.
    /// </summary>
    private void OnPresentationLost(Seat seat, ActiveSeatSession expected, SeatChannel? expectedAgent, string why, int? expectedGeneration = null)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                lock (_consoleHalfLock)
                {
                    if (_consoleHalf is { } half && ReferenceEquals(half.Presentation, seat) && ReferenceEquals(half.Active, expected))
                    {
                        StopConsoleHalf();
                        return;
                    }
                }
                await _operations.WhenIdle(seat.Id);
                using var operation = _operations.Enter(seat.Id);
                if (!ReferenceEquals(Get(seat.Id), seat) || seat.State != SeatState.Running ||
                    !_activeSeats.TryGetValue(seat.Id, out var current) || !ReferenceEquals(current, expected) ||
                    (expectedAgent is not null && !ReferenceEquals(current.AgentChannel, expectedAgent)) ||
                    (expectedGeneration.HasValue && current.StreamGeneration != expectedGeneration.Value)) return;
                Logger.Warning($"[Seats] '{seat.Name}' se apaga: {why}.");
                StopCore(seat.Id);
                seat.StatusDetail = $"Apagado: {why}. Enciéndelo de nuevo desde OpenStreamMS.";
            }
            catch (Exception ex) { Logger.Warning($"[Seats] '{seat.Name}': no se pudo apagar tras el corte: {ex.Message}"); }
        });
    }

    private sealed class ActiveSeatSession : IDisposable
    {
        // Se cambian al reiniciar la sesión del puesto (agente nuevo, mismo presentador).
        public required NamedPipeServerStream AgentServer { get; set; }
        public required SeatChannel AgentChannel { get; set; }
        internal Task AgentBridge { get; set; } = Task.CompletedTask;
        public required NamedPipeServerStream HostServer { get; init; }
        public required SeatChannel HostChannel { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required SafeProcessHandle AgentProcess { get; set; }
        public required SafeProcessHandle HostProcess { get; init; }
        public required RdpSessionCreator.RdpLogonBinding ConsoleBinding { get; init; }
        public int StreamGeneration { get; set; }
        public uint WindowsSession { get; set; }
        public RdpSessionCreator.RdpLogonBinding? LogonBinding { get; set; }
        /// <summary>Tamaño de las texturas del agente (y del presentador).</summary>
        public int Width { get; init; }
        public int Height { get; init; }
        public uint LuidLow { get; init; }
        public int LuidHigh { get; init; }
        /// <summary>Nodos USB pasados a WinUSB (hay que devolverlos a su driver al apagar).</summary>
        public List<string> Captured { get; } = [];
        public Guid CaptureOwner { get; } = Guid.NewGuid();
        public List<UsbHidReader> Readers { get; } = [];
        /// <summary>Mandos del puesto fuera de Windows, entregados a la sesión como mandos OsmsPad.</summary>
        public Gamepad.SeatPadCapture? Pads { get; set; }

        internal readonly object DeviceGate = new();
        private bool _disposed;
        private readonly TaskCompletionSource _retirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Retirement => _retirement.Task;
        internal void RequireOpen()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ActiveSeatSession));
        }

        // Keep the physical HID capture owner across restart, but retire every
        // old reader and virtual pad before starting a different Windows logon.
        internal void QuiesceReadersForRestart()
        {
            Task completion;
            lock (DeviceGate)
            {
                RequireOpen();
                foreach (var r in Readers) r.Dispose();
                Pads?.Dispose();
                completion = Task.WhenAll(Readers.Select(r => r.Completion).Append(Pads?.Retirement ?? Task.CompletedTask));
            }
            if (!completion.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Old peripheral readers are still retiring; session restart refused.");
            lock (DeviceGate)
            {
                RequireOpen();
                Readers.Clear();
                Pads = null;
            }
        }

        private TextureTransferAck? _pendingTransfer;
        internal TextureTransferAck BeginTransfer()
        {
            var transfer = new TextureTransferAck();
            if (Interlocked.CompareExchange(ref _pendingTransfer, transfer, null) is not null)
                throw new InvalidOperationException("A presentation transfer is already pending.");
            return transfer;
        }
        internal void AcknowledgeTransfer(JsonObject control) =>
            (Volatile.Read(ref _pendingTransfer) ?? throw new InvalidDataException("No pending presentation transfer.")).Acknowledge(control);
        internal void FinishTransfer(TextureTransferAck transfer)
        {
            transfer.Wait(Cts.Token);
            Interlocked.CompareExchange(ref _pendingTransfer, null, transfer);
        }

        internal void RetireAgentBridge()
        {
            // After input-reader retirement, interrupt the old receive and
            // wait for any in-flight host write. No old media may follow a
            // waiting or reattach command on the same presenter channel.
            AgentChannel.Dispose();
            if (!AgentBridge.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("The previous agent relay is still active.");
        }

        private void RestoreCaptured()
        {
            bool restored = true;
            foreach (var node in Captured)
            {
                try { if (!UsbCapture.Release(node, CaptureOwner)) restored = false; }
                catch (Exception ex) { restored = false; Logger.Warning($"[SeatUsb] Device restoration failed: {ex.Message}"); }
            }
            if (!restored) throw new InvalidOperationException("HID driver restoration was not confirmed; rollback evidence retained.");
        }

        public void Dispose()
        {
            Task readers, pads;
            lock (DeviceGate)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var r in Readers) r.Dispose();
                readers = Task.WhenAll(Readers.Select(r => r.Completion));
                try
                {
                    Pads?.Dispose();
                    pads = Pads?.Retirement ?? Task.CompletedTask;
                }
                catch (Exception ex) { pads = Task.FromException(ex); }
            }
            // Allow release events to reach the old agent, but never wait on
            // another synchronous pipe write when closing the presentation.
            try { readers.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
            try { Cts.Cancel(); } catch { }
            try { AgentChannel.Dispose(); } catch { }
            try { AgentServer.Dispose(); } catch { }
            try { HostChannel.Dispose(); } catch { }
            try { HostServer.Dispose(); } catch { }
            AgentProcess.Dispose();
            HostProcess.Dispose();
            try { Cts.Dispose(); } catch { }
            _ = FinishRetirement(readers, pads);
        }

        private async Task FinishRetirement(Task readers, Task pads)
        {
            // Even if one subsystem faults, independently retire the other.
            var hid = readers.ContinueWith(t =>
            {
                t.GetAwaiter().GetResult();
                RestoreCaptured();
            }, TaskScheduler.Default);
            try
            {
                await Task.WhenAll(hid, pads);
                _retirement.TrySetResult();
            }
            catch (Exception ex)
            {
                Logger.Warning($"[SeatUsb] Peripheral retirement failed; review retained rollback evidence: {ex.Message}");
                _retirement.TrySetException(ex);
                _ = _retirement.Task.Exception;
            }
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    /// <summary>Puestos que reconectaron su sesión a otra resolución (hay que restaurarla al apagar).</summary>
    private readonly ConcurrentDictionary<Guid, byte> _resized = new();

    /// <summary>
    /// Modo a usar para la sesión: el fijado en el puesto, o el que tiene el monitor ya
    /// encendido (su mitad, con pantalla dividida). La frecuencia, si no está fijada, es la
    /// configurada en la sesión.
    /// </summary>
    private static (int Width, int Height, int Hz)? ResolveMode(SeatMonitor mon, StreamSession session)
    {
        int hz = mon.RefreshHz > 0 ? mon.RefreshHz : session.RdpFrameRate;
        if (mon.Width > 0 && mon.Height > 0) return (mon.Width, mon.Height, hz);
        var live = ConsoleDisplay.List().FirstOrDefault(d => d.DevicePath == mon.DevicePath && d.Active);
        if (live is not { Width: > 0, Height: > 0 }) return null;
        var (_, _, w, h) = mon.Region(0, 0, live.Width, live.Height);
        return (w, h, hz);
    }

    /// <summary>El monitor principal de la consola: activo en (0,0).</summary>
    public static bool IsPrimary(DisplayInfo d) => d.Active && d.PosX == 0 && d.PosY == 0;

    /// <summary>Otro puesto encendido (o encendiéndose) usa la otra mitad del mismo monitor.</summary>
    private bool SharesMonitorWithActiveSeat(Seat seat) =>
        _seats.Values.Any(s => s.Id != seat.Id && s.State is SeatState.Running or SeatState.Starting
                               && s.Monitor?.DevicePath == seat.Monitor?.DevicePath);

    private static void WaitSessionRunning(StreamSession session, int timeoutMs = 45000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (session.State == SessionState.Running && session.RdpSessionId > 0) return;
            if (session.State == SessionState.Error) throw new Exception(session.ErrorMessage ?? "La sesión falló al arrancar.");
            Thread.Sleep(250);
        }
        throw new TimeoutException("La sesión no llegó a estar activa a tiempo.");
    }

    private void Status(Seat seat, string detail)
    {
        seat.StatusDetail = detail;
        Logger.Log($"[Seats] '{seat.Name}': {detail}");
    }

    private Seat Require(Guid id) => _seats.GetValueOrDefault(id)
        ?? throw new KeyNotFoundException($"No existe el puesto {id}.");

    private void Save() { lock (_saveLock) SeatStore.Save(_seats.Values); }
}
