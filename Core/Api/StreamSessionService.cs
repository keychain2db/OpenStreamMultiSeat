using OpenStreamMS.Core.Helpers;
using OpenStreamMS.Services;
using OpenStreamMS.Services.Localization;
using OpenStreamMS.Services.OpenStream;
using OpenStreamMS.Services.Seats;
using OpenStreamMS.Services.Session;
using OpenStreamMS.Services.Sunshine;
using System.Collections.Concurrent;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenStreamMS.Core.Api;

/// <summary>
/// Gestiona el ciclo de vida de todas las sesiones de streaming.
/// Hilo-seguro; el estado de cada sesión se actualiza desde tareas en segundo plano.
/// Las sesiones se persisten en sessions.json para sobrevivir reinicios del servicio.
/// </summary>
public partial class StreamSessionService
{
    private readonly ServiceConfig    _defaultConfig;
    private readonly ConcurrentDictionary<Guid, StreamSession>   _sessions = new();
    private readonly ConcurrentDictionary<Guid, SunshineManager> _sunshine = new();
    /// <summary>Sesiones cuyo Sunshine se está relanzando a propósito: el monitor no las toca.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _sunshineRelaunching = new();

    private static readonly string SessionsFile =
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sessions.json");

    /// <summary>Lleva las contraseñas de los usuarios de las sesiones: solo SYSTEM y Administradores.</summary>
    public static string SessionsFilePath => SessionsFile;

    private static readonly JsonSerializerOptions JsonOpts =
        new() { WriteIndented = true };

    public StreamSessionService(ServiceConfig defaultConfig)
    {
        _defaultConfig = defaultConfig;
        LoadSessions();
    }

    // ── CRUD ─────────────────────────────────────────────────────────────────

    public StreamSession Create(string name, string username, string domain, string password,
                                string? sunshineExePath, bool rdpBackground, bool vddEnabled,
                                int rdpWidth, int rdpHeight, int rdpFrameRate, int rdpColorDepth,
                                bool enabled,
                                bool useStreamProfile = false, int sunshineStreamPort = 47989,
                                string? sunshineName = null, string? capture = null,
                                string? encoder = null, string? outputName = null,
                                string? originWebUiAllowed = null,
                                string? sunshineAuthUser = null, string? sunshineAuthPass = null,
                                bool rotateSunshineCredentials = false,
                                bool isolated = false, bool isolatedEphemeral = false,
                                StreamProtocol streamProtocol = StreamProtocol.Moonlight,
                                bool local = false, string? reuseIsolatedUser = null,
                                int rdpDisplayScale = 100,
                                RdpCompositionMode rdpComposition = RdpCompositionMode.Smooth,
                                string? gamepadType = null,
                                bool allowPower = false)
    {
        name = (StripControlChars(name) ?? "").Trim();
        if (name.Length == 0)
            throw new InvalidOperationException(RequestCulture.T("session.nameRequired"));

        // Solo hay un escritorio físico: dos sesiones locales lo capturarían a la vez.
        if (local && _sessions.Values.Any(s => s.Local))
            throw new InvalidOperationException(RequestCulture.T("error.localExists"));

        // Reutilizar un usuario dedicado conservado: solo uno osms-* que exista y no use otra sesión.
        reuseIsolatedUser = NullIfBlank(reuseIsolatedUser);
        if (reuseIsolatedUser is not null)
        {
            if (!isolated || local)
                throw new InvalidOperationException(RequestCulture.T("error.onlyIsolated"));
            if (isolatedEphemeral)
                throw new InvalidOperationException(RequestCulture.T("error.ephemeralReuse"));
            EnsureReusable(reuseIsolatedUser);
        }

        var session = new StreamSession
        {
            Name               = name,
            // La sesión local usa el usuario que tenga abierto el escritorio en cada momento.
            Username           = local ? "" : username,
            Domain             = local ? "." : domain,
            Password           = local ? "" : password,
            Local              = local,
            SunshineExePath    = ResolveExePath(sunshineExePath),
            RdpBackground      = rdpBackground,
            VddEnabled         = vddEnabled,
            RdpWidth           = rdpWidth  > 0 ? rdpWidth  : 1920,
            RdpHeight          = rdpHeight > 0 ? rdpHeight : 1080,
            RdpFrameRate       = NormalizeRdpFrameRate(rdpFrameRate),
            RdpColorDepth      = NormalizeRdpColorDepth(rdpColorDepth),
            RdpDisplayScale    = RdpDisplayScales.Normalize(rdpDisplayScale),
            RdpComposition     = rdpComposition,
            Enabled            = enabled,
            UseStreamProfile   = useStreamProfile && !local,
            SunshineStreamPort = sunshineStreamPort == 0 ? SunshinePorts.Suggest(_sessions.Values.ToList()).SunshineStreamPort : sunshineStreamPort,
            SunshineName       = NullIfBlank(sunshineName),
            Capture            = NullIfBlank(capture),
            GamepadType        = StreamSession.NormalizeGamepadType(gamepadType) ?? StreamSession.DefaultGamepadType,
            AllowPower         = allowPower && !local,
            Encoder            = NullIfBlank(encoder),
            OutputName         = NullIfBlank(outputName),
            OriginWebUiAllowed = NullIfBlank(originWebUiAllowed),
            SunshineAuthUser   = NullIfBlank(sunshineAuthUser) ?? "",
            SunshineAuthPass   = NullIfBlank(sunshineAuthPass) ?? "",
            RotateSunshineCredentials = rotateSunshineCredentials,
            Isolated           = isolated && !local,
            IsolatedEphemeral  = isolatedEphemeral && !local,
            IsolatedUsername   = reuseIsolatedUser,
            StreamProtocol     = streamProtocol,
        };
        EnsurePortsAvailable(session, _sessions.Values);
        _sessions[session.Id] = session;
        Logger.Log($"[SessionService] Sesión creada: '{name}' ({session.Id}) enabled={enabled}{(local ? " local" : "")}");
        SaveSessions();
        return session;
    }

    public IEnumerable<StreamSession> GetAll() => _sessions.Values;

    // ── Usuarios dedicados sin sesión ────────────────────────────────────────

    /// <summary>Usuarios dedicados de las sesiones aisladas (los que no se tocan).</summary>
    private List<string> IsolatedUsersInUse() =>
        _sessions.Values.Where(s => s.Isolated).Select(s => s.GetIsolatedUser()).ToList();

    /// <summary>
    /// Un usuario dedicado conservado se puede asignar a una sesión si existe, no lo usa otra
    /// sesión y no tiene una sesión de Windows abierta: la sesión nueva se colgaría de esa en vez
    /// de crear la suya (con otra resolución, sin su Sunshine). Esa se cierra antes desde
    /// <see cref="LogoffOrphanUser"/>.
    /// </summary>
    private void EnsureReusable(string username)
    {
        var entry = IsolatedUserManager.ListOrphans(IsolatedUsersInUse(), withSizes: false)
            .FirstOrDefault(e => e.AccountExists && string.Equals(e.Name, username, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(RequestCulture.T("error.reuseUser"));
        if (entry.SignedIn)
            throw new InvalidOperationException(RequestCulture.T("error.reuseUserSignedIn"));
    }

    /// <summary>Usuarios osms-* conservados y perfiles o carpetas que ya no usa ninguna sesión.</summary>
    internal List<IsolatedUserManager.OrphanEntry> ListOrphanUsers(bool withSizes) =>
        IsolatedUserManager.ListOrphans(IsolatedUsersInUse(), withSizes);

    /// <summary>Borra uno de <see cref="ListOrphanUsers"/> (la clave se valida contra la lista).</summary>
    internal void DeleteOrphanUser(string key) =>
        IsolatedUserManager.DeleteOrphan(key, IsolatedUsersInUse());

    /// <summary>
    /// Cierra la sesión de Windows que le quedó abierta a un usuario dedicado sin sesión de
    /// OpenStreamMS (se borró o se le cambió el usuario a su sesión con ella iniciada, o el
    /// servicio se cayó). Sin esto no se podía ni reutilizar ni borrar. Usa el cierre de Windows
    /// (WTSLogoffSession): lo que tenga abierto se cierra sin guardar.
    /// </summary>
    internal void LogoffOrphanUser(string key)
    {
        var entry = ListOrphanUsers(withSizes: false).FirstOrDefault(e => e.Key == key && e.AccountExists)
            ?? throw new InvalidOperationException(RequestCulture.T("error.reuseUser"));
        var sid = IsolatedUserManager.RequireOwnedAccount(entry.Name);
        RdpSessionCreator.LogoffLocalAccountSessions(entry.Name, sid);
    }

    /// <summary>
    /// Estado del login de Steam del usuario de Windows de una sesión RDP ("saved"/"missing"),
    /// o null si no aplica (sesión local, Steam no instalado, no se sabe).
    /// </summary>
    internal static string? SteamLoginState(StreamSession s)
    {
        if (s.Local) return null;
        if (s.Isolated) return SteamLoginProbe.GetState(s.GetIsolatedUser());
        if (string.IsNullOrWhiteSpace(s.Username)) return null;
        var account = string.IsNullOrWhiteSpace(s.Domain) || s.Domain == "."
            ? s.Username : $"{s.Domain}\\{s.Username}";
        return SteamLoginProbe.GetState(account);
    }

    /// <summary>Sesiones en marcha con su sesión de Windows y la ruta del sunshine.log.</summary>
    public IReadOnlyList<(Guid Id, string Name, uint RdpSessionId, string SunshineLog)> GetRunningSunshineSessions() =>
        _sessions.Values
            .Where(s => s.State == SessionState.Running && s.RdpSessionId > 0)
            .Select(s => (s.Id, s.Name, s.RdpSessionId,
                          Path.Combine(GetSunshineInstanceDir(s.Id), "config", "sunshine.log")))
            .ToList();

    public StreamSession? Get(Guid id) => _sessions.GetValueOrDefault(id);

    /// <param name="keepUser">
    /// Solo sesiones aisladas: conservar el usuario dedicado y su perfil (login de Steam,
    /// partidas, ajustes) para reutilizarlo al crear otra sesión.
    /// </param>
    public bool Delete(Guid id, bool keepUser = false)
    {
        if (!_sessions.TryGetValue(id, out var session)) return false;
        if (session.State is SessionState.Starting or SessionState.Running or SessionState.Stopping)
            throw new InvalidOperationException(RequestCulture.T("error.stopSession"));
        if (CompositesUsing(id).FirstOrDefault() is { } composite)
            throw new InvalidOperationException(RequestCulture.T("error.compositeMemberDelete", session.Name, composite.Name));

        // Una sesión que acabó en Error puede conservar la sesión de Windows, el cliente RDP o
        // Sunshine: se cierran antes de borrarla, o quedarían sin dueño (y la carpeta, bloqueada).
        if (session.RdpSessionId > 0 || session.FreeRdpPid > 0 || _sunshine.ContainsKey(id))
        {
            Interlocked.Increment(ref session.LifecycleGeneration);
            ForceStopInternal(session);
            if (session.State == SessionState.Error)
                throw new InvalidOperationException(session.ErrorMessage ?? "Windows session cleanup failed.");
        }

        _sessions.TryRemove(id, out _);
        _sunshine.TryRemove(id, out _);
        RemoveFirewallRule(id);

        // Aislamiento nativo: eliminar usuario dedicado + perfil + registro, o conservarlos.
        if (session.Isolated && keepUser)
            Logger.Log($"[SessionService] Usuario dedicado '{session.GetIsolatedUser()}' conservado para reutilizarlo.");
        else if (session.Isolated)
            try { IsolatedUserManager.RemoveUser(session.GetIsolatedUser()); }
            catch (Exception ex) { Logger.Warning($"[SessionService] No se pudo eliminar el usuario aislado: {ex.Message}"); }

        var instanceDir = GetSunshineInstanceDir(id);
        if (Directory.Exists(instanceDir))
            try { Directory.Delete(instanceDir, recursive: true); }
            catch (Exception ex) { Logger.Warning($"[SessionService] No se pudo eliminar instancia Sunshine: {ex.Message}"); }

        Logger.Log($"[SessionService] Sesión eliminada: {id}");
        SaveSessions();
        return true;
    }

    /// <summary>Mandos físicos de la sesión; GamepadSessionIsolation los mueve en su siguiente pasada.</summary>
    public StreamSession SetGamepads(Guid id, List<OpenStreamMS.Services.Seats.SeatDevice> gamepads)
    {
        var session = RequireSession(id);
        session.Gamepads = gamepads;
        Logger.Log($"[{session.Name}] Mandos físicos asignados: {(gamepads.Count == 0 ? "ninguno" : string.Join(", ", gamepads.Select(g => g.Label)))}.", id);
        SaveSessions();
        return session;
    }

    /// <summary>
    /// Sesión de Windows de la sesión de stream en marcha que tiene ese mando asignado, o false.
    /// Las sesiones locales corren en la consola: no cuentan (el mando ya va a la consola).
    /// </summary>
    public bool TryGetGamepadWindowsSession(string usbPort, out uint windowsSession)
    {
        windowsSession = 0;
        foreach (var s in _sessions.Values)
        {
            if (s.Local || s.State != SessionState.Running || s.RdpSessionId == 0) continue;
            if (!s.Gamepads.Any(g => g.UsbPort.Equals(usbPort, StringComparison.OrdinalIgnoreCase))) continue;
            windowsSession = s.RdpSessionId;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Huella de las asignaciones de mandos en vigor (puerto → sesión de Windows): si cambia
    /// (sesión arrancada o parada, mandos editados), GamepadSessionIsolation reasigna al momento.
    /// </summary>
    public string GamepadAssignmentSignature() =>
        string.Join('|', _sessions.Values
            .Where(s => !s.Local && s.State == SessionState.Running && s.RdpSessionId != 0 && s.Gamepads.Count > 0)
            .OrderBy(s => s.Id)
            .Select(s => $"{s.RdpSessionId}:{string.Join(',', s.Gamepads.Select(g => g.UsbPort))}"));

    public StreamSession SetEnabled(Guid id, bool enabled)
    {
        var session = RequireSession(id);
        session.Enabled = enabled;
        Logger.Log($"[{session.Name}] Sesión {(enabled ? "habilitada" : "deshabilitada")} para auto-arranque.");
        SaveSessions();
        return session;
    }

    public StreamSession UpdateConfig(Guid id, string name, string? sunshineExePath,
                                      bool rdpBackground, bool vddEnabled,
                                      int rdpWidth, int rdpHeight,
                                      int rdpFrameRate, int rdpColorDepth,
                                      int sunshineStreamPort, bool useStreamProfile,
                                      string? sunshineName, string? capture,
                                      string? encoder, string? outputName,
                                      string? originWebUiAllowed,
                                      string? sunshineAuthUser, string? sunshineAuthPass,
                                      bool rotateSunshineCredentials,
                                      bool isolated = false, bool isolatedEphemeral = false,
                                      StreamProtocol? streamProtocol = null,
                                      int rdpDisplayScale = 100,
                                      RdpCompositionMode rdpComposition = RdpCompositionMode.Smooth,
                                      bool restartIfActive = false,
                                      string? reuseIsolatedUser = null,
                                      string? gamepadType = null,
                                      bool? allowPower = null)
    {
        var session = RequireSession(id);
        var executable = ResolveExePath(sunshineExePath);

        bool active = session.State is SessionState.Starting or SessionState.Running;
        if (session.State == SessionState.Stopping)
            throw new InvalidOperationException(RequestCulture.T("session.stoppingWait"));
        if (active && !restartIfActive)
            throw new InvalidOperationException(RequestCulture.T("session.stopBeforeConfig"));

        // La sesión local corre con el usuario del escritorio: ni perfil de stream ni usuario dedicado.
        if (session.Local)
        {
            useStreamProfile  = false;
            isolated          = false;
            isolatedEphemeral = false;
        }

        name = (StripControlChars(name) ?? "").Trim();
        if (name.Length == 0)
            throw new InvalidOperationException(RequestCulture.T("session.nameRequired"));

        // Quitar el aislamiento a una sesión que se creó aislada la dejaría sin usuario con el que
        // iniciar (y borraría el dedicado y su perfil): no arrancaría nunca más.
        if (session.Isolated && !isolated && !session.Local && string.IsNullOrWhiteSpace(session.Username))
            throw new InvalidOperationException(RequestCulture.T("session.usernameRequired"));

        // Cambiar el usuario dedicado por otro conservado (null = mantener el que tiene). El
        // anterior no se borra: queda entre los usuarios sin sesión, con su perfil.
        reuseIsolatedUser = NullIfBlank(reuseIsolatedUser);
        if (reuseIsolatedUser is not null && session.Isolated &&
            string.Equals(reuseIsolatedUser, session.GetIsolatedUser(), StringComparison.OrdinalIgnoreCase))
            reuseIsolatedUser = null;
        if (reuseIsolatedUser is not null)
        {
            if (!isolated || session.Local)
                throw new InvalidOperationException(RequestCulture.T("error.onlyIsolated"));
            if (isolatedEphemeral)
                throw new InvalidOperationException(RequestCulture.T("error.ephemeralReuse"));
            EnsureReusable(reuseIsolatedUser);
        }

        // Validar los puertos nuevos antes de tocar nada (0/null = mantener el valor actual).
        var candidate = new StreamSession
        {
            Id                 = session.Id,
            Name               = name,
            SunshineStreamPort = sunshineStreamPort == 0 ? session.SunshineStreamPort : sunshineStreamPort,
            StreamProtocol     = streamProtocol ?? session.StreamProtocol,
        };
        EnsurePortsAvailable(candidate, _sessions.Values);

        // Con la sesión iniciada (y confirmado en el panel): se detiene antes de tocar nada, porque
        // los cambios de Sunshine, del usuario aislado o de la pantalla RDP no se aplican en
        // caliente. La validación va antes: un error no deja la sesión detenida.
        if (active)
        {
            Logger.Log($"[{session.Name}] Deteniendo la sesión para aplicar la nueva configuración...", session.Id);
            Stop(id);
            if (session.State == SessionState.Error)
                throw new InvalidOperationException(session.ErrorMessage ?? "Apollo cleanup failed.");
        }
        if (_sunshine.ContainsKey(id) || session.RdpSessionId != 0 || session.FreeRdpPid != 0)
            throw new InvalidOperationException("An earlier session requires cleanup before editing.");

        if (PortSignature(session) != PortSignature(candidate))
            RemoveFirewallRule(id);
        session.Name               = name;
        session.SunshineExePath    = executable;
        session.RdpBackground      = rdpBackground;
        session.VddEnabled         = vddEnabled;
        session.RdpWidth           = rdpWidth  > 0 ? rdpWidth  : 1920;
        session.RdpHeight          = rdpHeight > 0 ? rdpHeight : 1080;
        session.RdpFrameRate       = NormalizeRdpFrameRate(rdpFrameRate);
        session.RdpColorDepth      = NormalizeRdpColorDepth(rdpColorDepth);
        session.RdpDisplayScale    = RdpDisplayScales.Normalize(rdpDisplayScale);
        session.RdpComposition     = rdpComposition;
        session.SunshineStreamPort = candidate.SunshineStreamPort;
        session.UseStreamProfile   = useStreamProfile;
        session.SunshineName       = NullIfBlank(sunshineName);
        session.Capture            = NullIfBlank(capture);
        if (allowPower is { } power && power != session.AllowPower)
        {
            session.AllowPower = power && !session.Local;
            Logger.Warning($"[{session.Name}] Apagar y reiniciar el PC desde la sesión: {(session.AllowPower ? "permitido" : "no permitido")}.", session.Id);
        }
        if (StreamSession.NormalizeGamepadType(gamepadType) is { } gp && gp != session.GamepadType)
        {
            session.GamepadType = gp;
            WriteGamepadType(session);
        }
        session.Encoder            = NullIfBlank(encoder);
        session.OutputName         = NullIfBlank(outputName);
        session.OriginWebUiAllowed = NullIfBlank(originWebUiAllowed);
        session.RotateSunshineCredentials = rotateSunshineCredentials;
        session.StreamProtocol     = candidate.StreamProtocol;

        // Si se desactiva el aislamiento, limpiar el usuario dedicado que quedaba
        if (session.Isolated && !isolated)
        {
            try { IsolatedUserManager.RemoveUser(session.GetIsolatedUser()); }
            catch (Exception ex) { Logger.Warning($"[{session.Name}] No se pudo limpiar el usuario aislado: {ex.Message}"); }
            session.IsolatedUsername = null;
        }
        session.Isolated          = isolated;
        session.IsolatedEphemeral = isolatedEphemeral;
        if (reuseIsolatedUser is not null)
        {
            Logger.Log($"[{session.Name}] Usuario dedicado: '{session.GetIsolatedUser()}' → '{reuseIsolatedUser}' " +
                       "(el anterior se conserva con su perfil).", session.Id);
            session.IsolatedUsername = reuseIsolatedUser;
        }

        // Credenciales del panel: vacío = mantener las actuales (no las pisamos con "" sin querer).
        // Para forzar regeneración hay un endpoint dedicado (POST .../sunshine-credentials/reset).
        var newUser = NullIfBlank(sunshineAuthUser);
        var newPass = NullIfBlank(sunshineAuthPass);
        if (newUser is not null) session.SunshineAuthUser = newUser;
        if (newPass is not null) session.SunshineAuthPass = newPass;

        Logger.Log($"[{session.Name}] Configuración actualizada.");
        SaveSessions();

        if (active)
        {
            // Pausa breve para que Windows libere el sessionId y los locks del usuario (como Restart).
            Thread.Sleep(1500);
            try { Start(id); }
            catch (InvalidOperationException ex)
            {
                // La configuración ya está guardada: la sesión se queda detenida con el motivo.
                session.ErrorMessage = ex.Message;
                Logger.Warning($"[{session.Name}] No se pudo volver a iniciar tras cambiar la configuración: {ex.Message}", session.Id);
            }
        }
        return session;
    }

    // ── CONTROL ──────────────────────────────────────────────────────────────

    public void Start(Guid id)
    {
        var session = RequireSession(id);

        int generation;
        lock (session.LifecycleLock)
        {
            // También mientras se detiene: arrancar a la vez que se cierra dejaba dos operaciones
            // peleando por la misma sesión de Windows.
            if (session.State is SessionState.Starting or SessionState.Running or SessionState.Stopping)
                throw new InvalidOperationException($"La sesión ya está en estado '{session.State}'.");

            if (_sunshine.ContainsKey(id) || session.CaptureAdmission is not null || session.FreeRdpPid != 0 ||
                (!session.Local && !session.IsComposite && session.RdpSessionId != 0))
                throw new InvalidOperationException("An earlier session still requires cleanup; use Restart after recovery.");

            // Configured ports remain reserved even for stopped sessions.
            EnsurePortsAvailable(session, _sessions.Values);

            session.State        = SessionState.Starting;
            session.ErrorMessage = null;
            generation = Interlocked.Increment(ref session.LifecycleGeneration);
        }

        // Operación bloqueante (hasta 30 s) → ejecutar en hilo del pool
        _ = Task.Run(() => DoStart(session, generation));
    }

    /// <summary>
    /// Guarda la intención y las reservas de una sesión detenida. La disponibilidad
    /// del transporte se valida por separado al arrancar.
    /// </summary>
    public StreamSession SetStreamProtocol(Guid id, StreamProtocol protocol,
        int? webRtcPort = null, int? webRtcMediaPortMin = null, int? webRtcMediaPortMax = null)
    {
        var session = RequireSession(id);
        lock (session.LifecycleLock)
        {
            if (protocol == StreamProtocol.Moonlight && session.StreamProtocol == protocol &&
                !webRtcPort.HasValue && !webRtcMediaPortMin.HasValue && !webRtcMediaPortMax.HasValue)
                return session;
            if (session.State is SessionState.Starting or SessionState.Running or SessionState.Stopping ||
                _sunshine.ContainsKey(id) || session.CaptureAdmission is not null ||
                session.RdpSessionId != 0 || session.FreeRdpPid != 0)
                throw new InvalidOperationException("An earlier session requires cleanup before changing its protocol.");

            // Do not change dormant values during native-only conversion. To edit
            // the WebRTC allocation, explicitly request a pending WebRTC mode.
            if (protocol == StreamProtocol.Moonlight &&
                (webRtcPort.HasValue || webRtcMediaPortMin.HasValue || webRtcMediaPortMax.HasValue))
                throw new InvalidOperationException("Select WebRtc or Both to edit the pending WebRTC allocation.");
            var candidate = new StreamSession
            {
                Id = id,
                Name = session.Name,
                SunshineStreamPort = session.SunshineStreamPort,
                StreamProtocol = protocol,
                WebRtcPort = webRtcPort ?? session.WebRtcPort,
                WebRtcMediaPortMin = webRtcMediaPortMin ?? session.WebRtcMediaPortMin,
                WebRtcMediaPortMax = webRtcMediaPortMax ?? session.WebRtcMediaPortMax,
            };
            var problem = SunshinePorts.ValidateConfiguration(candidate) ??
                SunshinePorts.FindConflict(candidate, _sessions.Values);
            if (problem is not null) throw new InvalidOperationException(problem);
            if (session.StreamProtocol == protocol && session.WebRtcPort == candidate.WebRtcPort &&
                session.WebRtcMediaPortMin == candidate.WebRtcMediaPortMin &&
                session.WebRtcMediaPortMax == candidate.WebRtcMediaPortMax) return session;

            // Saving a reservation is not a start request. Only the verified launch
            // path may create scoped firewall rules.
            RemoveFirewallRule(id);
            session.StreamProtocol = protocol;
            session.WebRtcPort = candidate.WebRtcPort;
            session.WebRtcMediaPortMin = candidate.WebRtcMediaPortMin;
            session.WebRtcMediaPortMax = candidate.WebRtcMediaPortMax;
            SaveSessions();
            Logger.Log($"[{session.Name}] Protocolo de streaming: {protocol}.", session.Id);
            return session;
        }
    }

    /// <summary>Puertos libres para una sesión nueva.</summary>
    public SuggestedPortsResponse SuggestPorts() => SunshinePorts.Suggest(_sessions.Values.ToList());

    /// <summary>
    /// Para el Sunshine de una sesión activa y deja que el monitor lo relance con la configuración
    /// actual. Mientras dura, el monitor no lo toca, así no arranca un segundo Sunshine con la
    /// configuración vieja ni con los puertos aún ocupados.
    /// </summary>
    // Keep ownership until Stop confirms termination. The caller serializes the
    // lifecycle transition; a failed stop must never make a second host eligible.
    private void StopTrackedSunshine(StreamSession session)
    {
        if (_sunshine.TryGetValue(session.Id, out var mgr))
        {
            mgr.Stop();
            if (!_sunshine.TryRemove(new KeyValuePair<Guid, SunshineManager>(session.Id, mgr)))
                throw new InvalidOperationException("Apollo manager changed during stop.");
        }
        session.SunshinePid = 0;
    }

    private void RetainStreamingStopFailure(StreamSession session, Exception ex)
    {
        session.State = SessionState.Error;
        session.ErrorMessage = "Apollo stop could not be confirmed: " + ex.Message;
        Logger.Warning(session.ErrorMessage, session.Id);
    }

    private void RelaunchSunshine(StreamSession session, string reason)
    {
        lock (session.LifecycleLock)
        {
            _sunshineRelaunching[session.Id] = 0;
            try
            {
                StopTrackedSunshine(session);
                Logger.Log($"[{session.Name}] Apollo detenido por {reason}; se relanzará automáticamente.", session.Id);
            }
            catch (Exception ex)
            {
                RetainStreamingStopFailure(session, ex);
                throw;
            }
            finally { _sunshineRelaunching.TryRemove(session.Id, out _); }
        }
    }

    // ── PUESTOS LOCALES ──────────────────────────────────────────────────────

    /// <summary>Sesiones con Sunshine en pausa porque un puesto local las usa en exclusiva.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _sunshinePaused = new();

    public bool IsSunshinePaused(Guid id) => _sunshinePaused.ContainsKey(id);

    /// <summary>
    /// Para el Sunshine de la sesión y evita que el monitor lo relance: la sesión deja de
    /// servirse por Moonlight/Artemis mientras un puesto local la usa en exclusiva.
    /// </summary>
    public void PauseSunshine(Guid id, string reason)
    {
        var session = RequireSession(id);
        lock (session.LifecycleLock)
        {
            if (!_sunshinePaused.TryAdd(id, 0)) return;
            try
            {
                StopTrackedSunshine(session);
                Logger.Log($"[{session.Name}] Apollo en pausa ({reason}).", id);
            }
            catch (Exception ex)
            {
                _sunshinePaused.TryRemove(id, out _);
                RetainStreamingStopFailure(session, ex);
                throw;
            }
        }
    }

    /// <summary>Quita la pausa: el monitor relanza Sunshine en su siguiente pasada.</summary>
    public void ResumeSunshine(Guid id)
    {
        if (_sunshinePaused.TryRemove(id, out _) && _sessions.TryGetValue(id, out var session))
            Logger.Log($"[{session.Name}] Sunshine reanudado; se relanzará automáticamente.", id);
    }

    /// <summary>
    /// Vuelve a conectar la sesión RDP con otra resolución y frecuencia (las de un puesto
    /// local, o las propias de la sesión al liberarlo). Bloquea ~1-2 s.
    /// </summary>
    /// <param name="microphone">
    /// Id de endpoint del micrófono que se redirige a la sesión (el de un puesto local); null, ninguno.
    /// </param>
    public void ReconnectRdp(Guid id, int width, int height, int frameRate, string? microphone = null)
    {
        var session = RequireSession(id);
        if (session.State != SessionState.Running || session.RdpSessionId == 0 || session.Local)
            throw new InvalidOperationException(RequestCulture.T("error.request"));

        if (session.CaptureAdmission is not null)
            throw new InvalidOperationException("RemoteIdd qualification does not support device-changing RDP reconnects.");
        var binding = session.RdpLogon ?? throw new InvalidOperationException("[RDP] No original logon binding.");
        RdpSessionCreator.RequireBoundLogon(binding, session.RdpSessionId);
        var user = ResolveUser(session);
        var rdpId = RdpSessionCreator.Reconnect(user, session.RdpSessionId, binding, width, height,
                                                frameRate, session.RdpColorDepth, out int clientPid,
                                                preferMstsc: !string.Equals(_defaultConfig.RdpClient, "freerdp", StringComparison.OrdinalIgnoreCase),
                                                remoteIdd: UsesRemoteIdd(session),
                                                microphone: microphone,
                                                display: DisplayOptions(session));
        session.RdpSessionId = rdpId;
        session.FreeRdpPid   = clientPid;
        if (clientPid > 0) MuteRdpClientOnHost(session, clientPid);
        RdpSessionCreator.ApplyDisplayFrequency(rdpId, frameRate);
        Logger.Log($"[{session.Name}] Pantalla RDP: {width}x{height} @ {frameRate} fps" +
                   (microphone is null ? "." : $", micrófono '{microphone}'."), id);
    }

    /// <summary>Usuario de Windows de la sesión (el dedicado si está aislada).</summary>
    /// <summary>
    /// Evita que el host oiga el audio de la sesión. mstsc reproduce el audio redirigido, así
    /// que se silencia su sesión de audio (por proceso, no toca el volumen global). wfreerdp
    /// ya lo descarta con <c>/sound:sys:fake</c> y no necesita nada.
    /// </summary>
    private static void MuteRdpClientOnHost(StreamSession session, int clientPid)
    {
        if (RdpSessionCreator.IsFreeRdpProcess(clientPid)) return;
        Logger.Log($"[{session.Name}] Silenciando el cliente RDP (PID={clientPid}) en el host...", session.Id);
        AudioSessionMuter.StartPersistentMute((uint)clientPid);
    }

    /// <summary>Lo que reciben los ganchos de extensiones de esta sesión.</summary>
    internal static OpenStreamMS.Services.Extensions.HookContext HookContextFor(StreamSession session, string? windowsUser = null)
    {
        if (windowsUser is null && !session.Local)
        {
            try
            {
                var u = ResolveUser(session);
                windowsUser = string.IsNullOrWhiteSpace(u.Domain) || u.Domain == "." ? u.Username : $"{u.Domain}\\{u.Username}";
            }
            catch { }
        }
        return new(session.Id, session.Name, session.RdpSessionId, windowsUser, session.Local);
    }

    private static StreamUserConfig ResolveUser(StreamSession session)
    {
        if (session.Isolated)
        {
            var creds = IsolatedUserManager.EnsureUser(session.GetIsolatedUser(), session.Name);
            return new StreamUserConfig { Username = creds.Username, Domain = ".", Password = creds.Password };
        }
        return new StreamUserConfig { Username = session.Username, Domain = session.Domain, Password = session.Password };
    }

    public void Stop(Guid id)
    {
        var session = RequireSession(id);

        int generation;
        lock (session.LifecycleLock)
        {
            if (session.State is not (SessionState.Starting or SessionState.Running))
                throw new InvalidOperationException(RequestCulture.T("error.request"));

            session.State = SessionState.Stopping;
            generation = Interlocked.Increment(ref session.LifecycleGeneration);
        }
        Logger.Log($"[{session.Name}] Deteniendo...", session.Id);
        lock (session.StartGate)
        {
            if (Volatile.Read(ref session.LifecycleGeneration) == generation)
                ForceStopLocked(session, restarting: false);
        }
    }

    /// <summary>
    /// Reinicia una sesión: mata todos sus procesos (FreeRDP, Sunshine, logoff) y la vuelve a iniciar.
    /// No comprueba precondiciones de estado — funciona aunque la sesión esté colgada en Starting/Stopping/Error.
    /// </summary>
    public void Restart(Guid id) => RestartWithGeneration(id);

    // Seat restart must observe the exact requested generation, not an
    // unrelated subsequent stream start which happens to reach Running.
    internal int RestartWithGeneration(Guid id)
    {
        var session = RequireSession(id);
        Logger.Log($"[{session.Name}] Reinicio solicitado (estado actual: {session.State}).", session.Id);
        int generation;
        lock (session.LifecycleLock)
        {
            session.State        = SessionState.Stopping;
            session.ErrorMessage = null;
            generation = Interlocked.Increment(ref session.LifecycleGeneration);
        }

        _ = Task.Run(() => DoRestart(session, generation));
        return generation;
    }

    private void DoRestart(StreamSession session, int generation)
    {
        Logger.SetSessionContext(session.Id);
        try
        {
            lock (session.StartGate)
            {
                if (Volatile.Read(ref session.LifecycleGeneration) != generation) return;
                ForceStopLocked(session, restarting: true);
            }
            if (session.State == SessionState.Error) return;

            // Pausa breve para que Windows libere el sessionId y los locks del usuario
            Thread.Sleep(1500);

            lock (session.LifecycleLock)
            {
                // Otra orden (detener, otro reinicio) llegó mientras tanto: manda ella.
                if (Volatile.Read(ref session.LifecycleGeneration) != generation)
                {
                    Logger.Log($"[{session.Name}] Reinicio abandonado: llegó otra orden mientras se detenía.", session.Id);
                    return;
                }
                session.State        = SessionState.Starting;
                session.ErrorMessage = null;
            }
            DoStart(session, generation);
        }
        finally
        {
            Logger.SetSessionContext(null);
        }
    }

    /// <summary>
    /// Lógica de force-kill compartida por Stop y Restart. Mata FreeRDP, Sunshine y hace logoff
    /// de la sesión Windows. Conserva el estado Error si no puede confirmar el cierre.
    /// </summary>
    private void ForceStopInternal(StreamSession session, bool restarting = false)
    {
        lock (session.StartGate) ForceStopLocked(session, restarting);
    }

    private void ForceStopLocked(StreamSession session, bool restarting)
    {
        bool cleanupFailed = false;
        RevokeCapture(session);
        try
        {
            // Ganchos de extensiones: antes de cerrar nada, con la sesión de Windows aún viva.
            if (session.RdpSessionId > 0 && !session.IsComposite)
                OpenStreamMS.Services.Extensions.ExtensionManager.Fire(
                    OpenStreamMS.Services.Extensions.ExtensionEvent.SessionStop, HookContextFor(session));

            // Sunshine corre dentro de la sesión RDP. Si matamos FreeRDP primero,
            // Windows puede tirar abajo Sunshine antes de que escriba named_devices.
            // Pararlo primero permite /api/restart -> save_state -> mirror.
            if (_sunshine.TryGetValue(session.Id, out var mgr))
            {
                var killTask = Task.Run(mgr.Stop);
                if (!killTask.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Sunshine termination could not be confirmed; Windows session retained.");
            }
            // Forzar recreación del SunshineManager en el próximo Start
            _sunshine.TryRemove(session.Id, out _);

            // Cerrar la sesión Windows del usuario con el logoff de Windows y esperar a que
            // termine ANTES de cortar el cliente RDP: el logoff cierra la conexión en orden. Cortar
            // el cliente a la vez que se cierra la sesión la dejaba a medio desconectar y
            // bloqueaba TermService (y el apagado del equipo). La sesión local es el escritorio de
            // quien usa el PC: de ella solo se para Sunshine.
            if (session.RdpSessionId > 0)
            {
                // La compuesta corre en la sesión de Windows de uno de sus miembros: tampoco se cierra.
                if (!session.Local && !session.IsComposite &&
                    !RdpSessionCreator.LogoffBoundSession(session.RdpSessionId, session.RdpLogon, TimeSpan.FromSeconds(30)))
                    throw new InvalidOperationException("[RDP] Windows logoff could not be safely authorized or confirmed. Recover the original session manually.");
                session.RdpSessionId = 0;
                session.RdpLogon = null;
            }

            if (session.FreeRdpPid > 0)
            {
                try
                {
                    using var client = System.Diagnostics.Process.GetProcessById(session.FreeRdpPid);
                    if (!client.WaitForExit(2_000))
                    {
                        client.Kill();
                        Logger.Log($"[{session.Name}] FreeRDP (PID {session.FreeRdpPid}) detenido.", session.Id);
                    }
                }
                catch { }
                session.FreeRdpPid = 0;
            }

            if (session.IsComposite)
                ReleaseComposite(session, restarting);

            // Never queue username-based deletion that can outlive this lifecycle.
            // If profsvc has not released the hive, the next startup must retry before logon.
            if (session.Isolated && session.IsolatedEphemeral &&
                !IsolatedUserManager.TryDeleteProfile(session.GetIsolatedUser(), out var profileError))
                Logger.Warning($"[{session.Name}] Ephemeral profile cleanup deferred: {profileError}", session.Id);
        }
        catch (Exception ex)
        {
            cleanupFailed = true;
            session.ErrorMessage = ex.Message;
            Logger.Warning($"[{session.Name}] Aviso al detener: {ex.Message}", session.Id);
        }
        finally
        {
            // A restart still owns the desktop transition during its settle delay.
            // Do not expose Stopped to concurrent edit/delete/start requests.
            session.State     = cleanupFailed ? SessionState.Error :
                restarting ? SessionState.Stopping : SessionState.Stopped;
            session.StoppedAt = DateTime.UtcNow;
            if (!cleanupFailed) session.SunshinePid = 0;
            if (!cleanupFailed) Logger.Log($"[{session.Name}] Detenida.", session.Id);
        }
    }

    /// <summary>
    /// Sunshine persiste los clientes emparejados en <c>sunshine_state.json</c> al finalizar
    /// el handshake real con Moonlight. <c>/api/pin</c> sólo entrega el PIN a esa negociación,
    /// así que reiniciar Sunshine aquí corta el pairing antes de que <c>save_state()</c> se
    /// ejecute. En su lugar hacemos mirrors diferidos del state activo al backup persistente;
    /// el FileSystemWatcher normalmente lo hará antes, y estos flushes cubren eventos perdidos.
    /// </summary>
    public void ScheduleSunshineStateMirror(Guid id)
    {
        if (!_sessions.TryGetValue(id, out var session)) return;
        if (session.State != SessionState.Running) return;
        if (!_sunshine.TryGetValue(id, out var mgr)) return;

        _ = Task.Run(async () =>
        {
            Logger.SetSessionContext(id);
            try
            {
                foreach (var delay in new[]
                {
                    TimeSpan.FromSeconds(2),
                    TimeSpan.FromSeconds(8),
                    TimeSpan.FromSeconds(20)
                })
                {
                    await Task.Delay(delay);
                    if (session.State != SessionState.Running ||
                        !_sunshine.TryGetValue(id, out var current) || !ReferenceEquals(current, mgr)) return;
                    mgr.FlushStateMirror();
                    Logger.Log($"[{session.Name}] Mirror diferido de sunshine_state.json ejecutado tras mutación de pareos.", id);
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"[{session.Name}] Error en mirror diferido tras mutación de pareos: {ex.Message}", id);
            }
            finally
            {
                Logger.SetSessionContext(null);
            }
        });
    }

    // ── RECUPERACIÓN ──────────────────────────────────────────────────────────

    /// <summary>
    /// Recover Sunshine without logging off Windows: OBS and other applications
    /// belong to the desktop, not to the streaming process.
    /// </summary>
    private void RecoverSunshineFault(StreamSession session, string? reason)
    {
        var message = string.IsNullOrWhiteSpace(reason) ? BackendText.Get("error.request") : reason;
        lock (session.LifecycleLock)
        {
            if (session.State != SessionState.Running) return;
            session.SunshinePid = 0;
            if (!session.SunshineRecovery.TryRetry(Environment.TickCount64))
            {
                session.State = SessionState.Error;
                session.ErrorMessage = $"{message} Automatic Sunshine recovery limit reached; Windows session retained.";
                Logger.Warning(session.ErrorMessage, session.Id);
                return;
            }
            // EnsureRunning has cleared the failed process ID. On the next monitor
            // tick it can launch Sunshine in the same verified logon. Do not invoke
            // DoRestart/ForceStopInternal, which would log off the desktop.
            Logger.Warning($"[{session.Name}] {message} Retrying Sunshine without logging off Windows.", session.Id);
        }
    }

    // ── AUTO-ARRANQUE (llamado al iniciar el servicio) ────────────────────────

    /// <summary>
    /// Lanza en segundo plano todas las sesiones con <c>Enabled = true</c>.
    /// Llamado por <see cref="OpenStreamService"/> al arrancar.
    /// </summary>
    public void AutoStartEnabled()
    {
        var toStart = _sessions.Values.Where(s => s.Enabled).ToList();
        if (toStart.Count == 0) return;

        Logger.Log($"[SessionService] Auto-arrancando {toStart.Count} sesión(es) habilitada(s)...");
        foreach (var session in toStart)
        {
            try { Start(session.Id); }
            catch (Exception ex)
            {
                Logger.Log($"[{session.Name}] No se pudo auto-arrancar: {ex.Message}");
            }
        }
    }

    // ── MONITORIZACIÓN (llamado por el BackgroundService cada 5 s) ───────────

    public void MonitorAll()
    {
        WatchComposites();
        try { EnsureHuds(); }
        catch (Exception ex) { Logger.Warning($"[HUD] {ex.Message}"); }
        foreach (var session in _sessions.Values.Where(s => s.State == SessionState.Running &&
                                                             !_sunshineRelaunching.ContainsKey(s.Id) &&
                                                             !_sunshinePaused.ContainsKey(s.Id)))
        {
            // Never wait for a seat whose recovery/lifecycle operation owns the lock.
            if (Volatile.Read(ref session.CaptureRecoveryPending) != 0 ||
                !Monitor.TryEnter(session.LifecycleLock)) continue;
            Logger.SetSessionContext(session.Id);
            try
            {
                if (session.State != SessionState.Running || _sunshinePaused.ContainsKey(session.Id) ||
                    _sunshineRelaunching.ContainsKey(session.Id) || Volatile.Read(ref session.CaptureRecoveryPending) != 0 ||
                    (AllowsLabCapture(session) && Volatile.Read(ref _captureShutdown) != 0)) continue;
                if (!session.Local && !session.IsComposite)
                    RdpSessionCreator.RequireBoundLogon(session.RdpLogon, session.RdpSessionId);
                if (RecoverRetiredLabPrimary(session)) continue;
                var mgr = GetOrCreateSunshineManager(session);
                var result = mgr.EnsureRunning(session.RdpSessionId);
                session.SunshinePid = result.Pid;

                if (result.Status == SunshineRunStatus.UnexpectedExit)
                {
                    RecoverSunshineFault(session, result.Message);
                    continue;
                }

                if (result.Status == SunshineRunStatus.LaunchFailed)
                {
                    // Retirement may have been observed inside EnsureRunning
                    // or its launch query, after the initial recovery check.
                    if (RecoverRetiredLabPrimary(session)) continue;
                    // Preserve the terminal admission identity for explicit recovery.
                    // Never renew it or start Apollo against it; normal stop still
                    // removes the desktop-owned reference.
                    if (session.CaptureAdmission is { IsLive: false } terminal)
                        try { terminal.Dispose(); } catch (Exception) { Logger.Warning("RemoteIdd terminal revoke not confirmed; grant will expire.", session.Id); }
                    var launchError = result.Message ?? BackendText.Get("error.request");
                    if (FailIfStillRunning(session, launchError))
                        Logger.Error($"[{session.Name}] Sunshine no pudo arrancar: {launchError}", session.Id);
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"[{session.Name}] Error en monitorización: {ex.Message}", session.Id);
                // A token or device check can throw before EnsureRunning gets
                // a chance to stop an unauthorized capture consumer. Preserve
                // its process handle on termination failure, not just Error.
                if (session.CaptureAdmission is not null || AllowsLabCapture(session))
                {
                    try { StopTrackedSunshine(session); }
                    catch (Exception stopError)
                    {
                        RetainStreamingStopFailure(session, stopError);
                        continue;
                    }
                }
                FailIfStillRunning(session, ex.Message);
            }
            finally
            {
                Monitor.Exit(session.LifecycleLock);
                Logger.SetSessionContext(null);
            }
        }
    }

    /// <summary>
    /// Marca la sesión como fallida solo si sigue en marcha: la comprobación del monitor puede
    /// tardar, y mientras tanto la sesión pudo detenerse o reiniciarse (no se pisa ese estado).
    /// </summary>
    private static bool FailIfStillRunning(StreamSession session, string message)
    {
        lock (session.LifecycleLock)
        {
            if (session.State != SessionState.Running) return false;
            session.State        = SessionState.Error;
            session.ErrorMessage = message;
            return true;
        }
    }

    // ── LOGS ─────────────────────────────────────────────────────────────────

    public string[] GetLogs(Guid id, int lines)
    {
        RequireSession(id);
        return Logger.ReadSessionLogs(id, lines);
    }

    // ── PERSISTENCIA ─────────────────────────────────────────────────────────

    private void SaveSessions()
    {
        try
        {
            // Serialize enumeration as well as writing. ConcurrentDictionary.Values
            // captures a collection snapshot: taking it before the lock allows an
            // older save to overwrite a newer create/delete with stale membership.
            lock (_saveLock)
            {
                var data = _sessions.Values.Select(s => new SessionData(
                    s.Id, s.Name, s.Username, s.Domain, s.Password,
                    s.SunshineExePath, s.RdpBackground, s.VddEnabled,
                    s.RdpWidth, s.RdpHeight, s.Enabled,
                    s.CreatedAt, s.UseStreamProfile,
                    SunshineWebPort:    0, // legacy: no se usa, el valor autoritativo es SunshineStreamPort
                    s.SunshineName, s.Capture, s.Encoder, s.OutputName, s.OriginWebUiAllowed,
                    s.SunshineAuthUser, s.SunshineAuthPass, s.RotateSunshineCredentials,
                    SunshineStreamPort: s.SunshineStreamPort,
                    RdpFrameRate: s.RdpFrameRate,
                    RdpColorDepth: s.RdpColorDepth,
                    Isolated: s.Isolated,
                    IsolatedEphemeral: s.IsolatedEphemeral,
                    StreamProtocol: s.StreamProtocol,
                    WebRtcPort: s.WebRtcPort,
                    WebRtcMediaPortMin: s.WebRtcMediaPortMin,
                    WebRtcMediaPortMax: s.WebRtcMediaPortMax,
                    Local: s.Local,
                    IsolatedUsername: s.IsolatedUsername,
                    RdpDisplayScale: s.RdpDisplayScale,
                    RdpComposition: s.RdpComposition,
                    Composite: s.Composite,
                    CompositeInput: s.CompositeInput,
                    GamepadType: s.GamepadType,
                    AllowPower: s.AllowPower));
                SecureFile.WriteAllText(SessionsFile, JsonSerializer.Serialize(data, JsonOpts));
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"[SessionService] No se pudieron guardar las sesiones: {ex.Message}");
        }
    }

    private readonly object _saveLock = new();

    private void LoadSessions()
    {
        if (!File.Exists(SessionsFile)) return;
        try
        {
            var json = File.ReadAllText(SessionsFile);
            var data = JsonSerializer.Deserialize<SessionData[]>(json)
                       ?? throw new JsonException("Invalid sessions file.");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.EnumerateArray().Any(item =>
                    ProtectedSecretConverter.IsLegacy(item, nameof(SessionData.Password)) ||
                    ProtectedSecretConverter.IsLegacy(item, nameof(SessionData.SunshineAuthPass))))
                SecureFile.WriteAllText(SessionsFile, JsonSerializer.Serialize(data, JsonOpts));


            foreach (var d in data)
            {
                // Migración: si la sesión es antigua y trae SunshineWebPort pero no
                // SunshineStreamPort, derivamos stream = web - 1.
                int streamPort = d.SunshineStreamPort > 0
                    ? d.SunshineStreamPort
                    : (d.SunshineWebPort > 0 ? d.SunshineWebPort - 1 : 47989);

                var session = new StreamSession
                {
                    Id                 = d.Id,
                    Name               = d.Name,
                    Username           = d.Username,
                    Domain             = d.Domain,
                    Password           = d.Password,
                    SunshineExePath    = ApolloPayload.ExecutablePath,
                    RdpBackground      = d.RdpBackground,
                    VddEnabled         = d.VddEnabled,
                    RdpWidth           = d.RdpWidth  > 0 ? d.RdpWidth  : 1920,
                    RdpHeight          = d.RdpHeight > 0 ? d.RdpHeight : 1080,
                    RdpFrameRate       = NormalizeRdpFrameRate(d.RdpFrameRate),
                    RdpColorDepth      = NormalizeRdpColorDepth(d.RdpColorDepth),
                    RdpDisplayScale    = RdpDisplayScales.Normalize(d.RdpDisplayScale),
                    RdpComposition     = d.RdpComposition ?? RdpCompositionMode.Smooth,
                    Enabled            = d.Enabled,
                    CreatedAt          = d.CreatedAt,
                    UseStreamProfile   = d.UseStreamProfile,
                    SunshineStreamPort = streamPort,
                    SunshineName       = d.SunshineName,
                    Capture            = d.Capture,
                    Encoder            = d.Encoder,
                    OutputName         = d.OutputName,
                    OriginWebUiAllowed = d.OriginWebUiAllowed,
                    SunshineAuthUser   = d.SunshineAuthUser ?? "",
                    SunshineAuthPass   = d.SunshineAuthPass ?? "",
                    RotateSunshineCredentials = d.RotateSunshineCredentials,
                    Isolated           = d.Isolated,
                    IsolatedEphemeral  = d.IsolatedEphemeral,
                    IsolatedUsername   = IsolatedUserManager.IsManagedName(d.IsolatedUsername) ? d.IsolatedUsername : null,
                    // Keep the requested mode and allocation, including Both. Never silently
                    // replace a requested transport with another one during deserialization.
                    StreamProtocol     = d.StreamProtocol ?? StreamProtocol.Moonlight,
                    WebRtcPort         = d.WebRtcPort,
                    WebRtcMediaPortMin = d.WebRtcMediaPortMin,
                    WebRtcMediaPortMax = d.WebRtcMediaPortMax,
                    Local              = d.Local,
                    Composite          = d.Composite is { Count: > 0 } slots ? slots.ToList() : null,
                    CompositeInput     = d.CompositeInput,
                    GamepadType        = StreamSession.NormalizeGamepadType(d.GamepadType),
                    AllowPower         = d.AllowPower,
                    State              = SessionState.Stopped,
                };

                _sessions[session.Id] = session;
            }
            Logger.Log($"[SessionService] {data.Length} sesión(es) cargadas desde disco.");
        }
        catch (Exception ex)
        {
            Logger.Warning($"[SessionService] No se pudieron cargar las sesiones: {ex.Message}");
            // No sobrescribir ni copiar en claro un fichero ilegible (p. ej. DPAPI de otra cuenta).
            // Conservar el original y abortar el servicio hasta que un administrador lo recupere.
            throw;
        }
    }

    // ── PRIVATE ──────────────────────────────────────────────────────────────

    /// <summary>Si este arranque sigue siendo el vigente: nadie lo ha detenido ni sustituido.</summary>
    private bool StartStillWanted(StreamSession session, int generation) =>
        _sessions.TryGetValue(session.Id, out var registered) && ReferenceEquals(registered, session) &&
        Volatile.Read(ref session.LifecycleGeneration) == generation &&
        session.State == SessionState.Starting;

    /// <summary>
    /// Recoge lo que un arranque abandonado dejó a medias. Quien lo detuvo ya limpió lo que
    /// conocía en ese momento; aquí se cierra lo que apareció después (la sesión de Windows
    /// recién creada, su cliente RDP, el Sunshine lanzado).
    /// </summary>
    private void CleanUpAbandonedStart(StreamSession session, uint rdpId, int freeRdpPid,
                                       RdpSessionCreator.RdpLogonBinding? binding = null)
    {
        RevokeCapture(session);
        try { StopTrackedSunshine(session); }
        catch (Exception ex)
        {
            if (rdpId > 0)
            {
                session.RdpSessionId = rdpId;
                session.RdpLogon = binding;
                session.FreeRdpPid = freeRdpPid;
            }
            RetainStreamingStopFailure(session, ex);
            return;
        }

        if (session.Local)   // el escritorio del usuario no se cierra
        {
            session.RdpSessionId = 0;
            return;
        }

        if (rdpId > 0)
        {
            if (!RdpSessionCreator.LogoffBoundSession(rdpId, binding, TimeSpan.FromSeconds(30)))
            {
                session.RdpSessionId = rdpId;
                session.RdpLogon = binding;
                session.FreeRdpPid = freeRdpPid;
                session.ErrorMessage = "[RDP] Abandoned start could not safely close the Windows session.";
                session.State = SessionState.Error;
                Logger.Warning(session.ErrorMessage, session.Id);
                return;
            }
            if (session.RdpSessionId == rdpId)
            {
                session.RdpSessionId = 0;
                session.RdpLogon = null;
            }
        }
        if (freeRdpPid > 0)
        {
            try
            {
                using var client = System.Diagnostics.Process.GetProcessById(freeRdpPid);
                if (!client.WaitForExit(2_000)) client.Kill();
            }
            catch { }
            if (session.FreeRdpPid == freeRdpPid) session.FreeRdpPid = 0;
        }
    }

    private void DoStart(StreamSession session, int generation)
    {
        // Un arranque a la vez por sesión: si llega otro mientras este espera a RDP, entra cuando
        // este termina (o se abandona) y encuentra la sesión limpia.
        lock (session.StartGate)
            DoStartLocked(session, generation);
    }

    private void DoStartLocked(StreamSession session, int generation)
    {
        Logger.SetSessionContext(session.Id);
        uint startedRdpId = 0;
        RdpSessionCreator.RdpLogonBinding? startedBinding = null;
        int  startedClientPid = 0;
        try
        {
            if (!StartStillWanted(session, generation))
            {
                Logger.Log($"[{session.Name}] Inicio abandonado antes de empezar (llegó otra orden).", session.Id);
                return;
            }

            if (!session.Local && !session.IsComposite && session.RdpSessionId != 0)
                throw new InvalidOperationException("An earlier Windows session still requires cleanup.");
            // Restart enters this path directly. Recheck reservations before any
            // desktop or process side effects, including persisted conflicts.
            EnsurePortsAvailable(session, _sessions.Values);
            lock (session.LifecycleLock) session.SunshineRecovery.Reset();

            // Ordinary builds remain gated. A separate qualification build can
            // exercise the admitted path, never composite or automatic capture.
            bool labCapture = AllowsLabCapture(session);
            if (session.IsComposite || IsRemoteIddCapture(session) || UsesRemoteIdd(session))
            {
                if (!labCapture) throw new InvalidOperationException(SunshineManager.PrivilegedCaptureUnavailable);
            }

            if (session.StreamProtocol != StreamProtocol.Moonlight)
                throw new InvalidOperationException("The requested transport is not available in the current verified Apollo payload.");
            ApolloPayload.ValidateTemplate(ApolloPayload.Root);

            if (session.Local)
            {
                StartLocal(session, generation);
                return;
            }
            if (session.IsComposite)
            {
                StartComposite(session, generation);
                return;
            }

            session.StartPhase = "user";

            StreamUserConfig user;
            // Un puesto exclusivo no puede apagar ni reiniciar el equipo; una sesión remota sí.
            bool canShutdown = !OpenStreamMS.Services.Seats.SeatStore.Load()
                .Any(s => s.SessionId == session.Id && s.ExclusiveSession);
            if (session.Isolated)
            {
                // Aislamiento nativo: usuario local dedicado con contraseña rotada.
                // Si el modo efímero dejó un perfil sin borrar (p.ej. servicio
                // reiniciado a mitad), intentarlo ahora antes de re-logar.
                if (session.IsolatedEphemeral &&
                    !IsolatedUserManager.TryDeleteProfile(session.GetIsolatedUser(), out var profileError))
                    throw new InvalidOperationException($"Ephemeral profile cleanup incomplete: {profileError}");

                var creds = IsolatedUserManager.EnsureUser(session.GetIsolatedUser(), session.Name);
                ShutdownRight.SetForUser(creds.Username, canShutdown);   // antes del inicio de sesión: va en el token
                user = new StreamUserConfig
                {
                    Username = creds.Username,
                    Domain   = ".",
                    Password = creds.Password,
                };
                Logger.Log($"[{session.Name}] Aislamiento nativo activo: usuario dedicado '{creds.Username}' " +
                           $"(perfil {(session.IsolatedEphemeral ? "efímero" : "persistente")}).", session.Id);
            }
            else
            {
                user = new StreamUserConfig
                {
                    Username = session.Username,
                    Domain   = session.Domain,
                    Password = session.Password,
                };
                IsolatedUserManager.EnsureRemoteLogonForOwnAccount(session.Username, session.Domain);
            }

            Logger.Log($"[{session.Name}] Iniciando sesión RDP para usuario '{user.Username}'...", session.Id);
            session.StartPhase = "rdp";

            var rdpId = RdpSessionCreator.GetOrCreateSession(user,
                                                              session.RdpWidth, session.RdpHeight,
                                                              session.RdpFrameRate, session.RdpColorDepth,
                                                              out int freeRdpPid,
                                                              preferMstsc: !string.Equals(
                                                                  _defaultConfig.RdpClient, "freerdp",
                                                                  StringComparison.OrdinalIgnoreCase),
                                                              remoteIdd: UsesRemoteIdd(session),
                                                              display: DisplayOptions(session));

            startedRdpId     = rdpId;
            startedClientPid = freeRdpPid;
            startedBinding = RdpSessionCreator.CaptureLogonBinding(user, rdpId);

            // Stop() pudo haber sido llamado mientras esperábamos la sesión RDP. Quien detuvo no
            // conocía aún esta sesión de Windows: se cierra aquí, o quedaría abierta sin dueño.
            if (!StartStillWanted(session, generation))
            {
                Logger.Log($"[{session.Name}] Inicio abortado (sesión detenida durante la creación RDP).", session.Id);
                CleanUpAbandonedStart(session, rdpId, freeRdpPid, startedBinding);
                return;
            }

            session.RdpLogon = startedBinding;
            session.RdpSessionId = rdpId;
            session.FreeRdpPid   = freeRdpPid;

            // ── Audio: que el host no oiga la sesión ──────────────────────────
            // Con audio redirigido, el servidor RDP saca el audio de la sesión por
            // "Remote Audio" (donde Sunshine hace loopback: Moonlight oye) y además lo
            // manda por el canal al cliente RDP del host. wfreerdp lo descarta
            // (/sound:sys:fake); mstsc lo reproduciría, así que se silencia su sesión
            // de audio (ver MuteRdpClientOnHost).
            if (freeRdpPid > 0)
            {
                MuteRdpClientOnHost(session, freeRdpPid);
            }
            else
            {
                // Sesión RDP reutilizada: el cliente original sigue conectado y, si era
                // mstsc, su hilo de silenciado sigue activo.
                Logger.Log($"[{session.Name}] Sesión RDP reutilizada: no se lanzó cliente RDP nuevo.", session.Id);
            }

            session.StartPhase = "profile";
            Dictionary<string, string>? profileOverrides = null;
            if (session.UseStreamProfile && session.Isolated)
            {
                // El usuario dedicado ya tiene perfil/HKCU propios: la redirección
                // de env vars es redundante y solo añade rutas raras. Omitida.
                Logger.Log($"[{session.Name}] UseStreamProfile omitido: el aislamiento nativo ya proporciona perfil propio.", session.Id);
            }
            if (session.Isolated)
            {
                IsolatedSessionPolicy.Apply(user.Username, startedBinding, session.Id, canShutdown);
                SteamIsolation.PrepareSession(startedBinding, user.Username, session.Id);
            }
            else if (session.UseStreamProfile)
            {
                Logger.Log($"[{session.Name}] Configurando perfil de stream independiente...", session.Id);
                profileOverrides = StreamProfileSetup.BuildOverrides(startedBinding);
                StreamProfileSetup.RestartExplorer(startedBinding, profileOverrides);
            }

            RdpSessionCreator.ApplyDisplayFrequency(rdpId, session.RdpFrameRate);

            // Esperar al escritorio antes de sondear el encoder, sin cambiar las
            // políticas de bloqueo del equipo ni de otros usuarios.
            session.StartPhase = "unlock";
            RdpSessionCreator.WaitForSessionUnlocked(rdpId);

            session.StartPhase = "sunshine";
            RdpSessionCreator.RequireBoundLogon(session.RdpLogon, rdpId);
            if (labCapture) PrepareLabCapture(session, generation, startedBinding);
            EnsureSunshineInstance(session, user.Domain, user.Username);
            var mgr = GetOrCreateSunshineManager(session, profileOverrides);
            var sunshineResult = mgr.EnsureRunning(rdpId);
            session.SunshinePid = sunshineResult.Pid;

            if (sunshineResult.Status == SunshineRunStatus.LaunchFailed)
                throw new Exception(sunshineResult.Message ?? RequestCulture.T("error.request"));

            if (!StartStillWanted(session, generation))
            {
                Logger.Log($"[{session.Name}] Inicio abortado (sesión detenida durante el lanzamiento de Sunshine).", session.Id);
                CleanUpAbandonedStart(session, rdpId, freeRdpPid, startedBinding);
                return;
            }

            // NOTA: no desconectar el cliente FreeRDP aunque haya VDD. En una sesion
            // RDP desconectada Windows retira el stack de display completo y Sunshine
            // falla con ERROR_ACCESS_DENIED en QueryDisplayConfig ("failed to query
            // display paths and modes"), asi que el VDD per-app nunca llega a crearse.
            // El throttle de frame-acks se mitiga en el cliente (ver /frame-ack en
            // RdpSessionCreator).

            bool running;
            lock (session.LifecycleLock)
            {
                running = StartStillWanted(session, generation);
                if (running)
                {
                    session.State     = SessionState.Running;
                    session.StartedAt = DateTime.UtcNow;
                }
            }
            if (running)
            {
                Logger.Log($"[{session.Name}] Sesión activa (RDP={rdpId}).", session.Id);
                OpenStreamMS.Services.Extensions.ExtensionManager.Fire(
                    OpenStreamMS.Services.Extensions.ExtensionEvent.SessionStart, HookContextFor(session));
            }
            else
            {
                Logger.Log($"[{session.Name}] Inicio abortado (sesión detenida al terminar el arranque).", session.Id);
                CleanUpAbandonedStart(session, rdpId, freeRdpPid, startedBinding);
            }
        }
        catch (Exception ex)
        {
            bool failed;
            lock (session.LifecycleLock)
            {
                failed = StartStillWanted(session, generation);
                if (failed)
                {
                    if (startedRdpId != 0 && session.RdpSessionId == 0)
                    {
                        session.RdpSessionId = startedRdpId;
                        session.RdpLogon = startedBinding;
                        session.FreeRdpPid = startedClientPid;
                    }
                    session.State        = SessionState.Error;
                    session.ErrorMessage = ex.Message;
                    session.FailedPhase  = session.StartPhase ?? (session.Local ? "sunshine" : "user");
                }
            }
            RevokeCapture(session);
            Logger.Error($"[{session.Name}] Error al iniciar: {ex.Message}", session.Id);
            // Detenida mientras arrancaba: el fallo es consecuencia de eso; se recoge lo que quedara.
            if (!failed) CleanUpAbandonedStart(session, startedRdpId, startedClientPid, startedBinding);
        }
        finally
        {
            session.StartPhase = null;
            Logger.SetSessionContext(null);
        }
    }

    /// <summary>
    /// Arranca la sesión local: lanza Sunshine directamente en la sesión de Windows del escritorio
    /// físico, con el usuario que la tenga abierta. Sin RDP.
    /// </summary>
    private void StartLocal(StreamSession session, int generation)
    {
        if (!ConsoleSession.TryGetUser(out var consoleId, out var domain, out var username))
            throw new Exception(RequestCulture.T("error.noConsoleUser"));

        Logger.Log($"[{session.Name}] Sesión local: escritorio de '{domain}\\{username}' (sesión de Windows {consoleId}).", session.Id);
        session.RdpSessionId = consoleId;

        session.StartPhase = "sunshine";
        EnsureSunshineInstance(session, domain, username);
        var result = GetOrCreateSunshineManager(session).EnsureRunning(consoleId);
        session.SunshinePid = result.Pid;
        if (result.Status == SunshineRunStatus.LaunchFailed)
            throw new Exception(result.Message ?? RequestCulture.T("error.request"));

        bool running;
        lock (session.LifecycleLock)
        {
            running = StartStillWanted(session, generation);
            if (running)
            {
                session.State     = SessionState.Running;
                session.StartedAt = DateTime.UtcNow;
            }
        }
        if (!running)
        {
            Logger.Log($"[{session.Name}] Inicio abortado (sesión detenida durante el lanzamiento de Sunshine).", session.Id);
            CleanUpAbandonedStart(session, 0, 0);
            return;
        }

        Logger.Log($"[{session.Name}] Sesión local activa (sesión de Windows {consoleId}).", session.Id);
        OpenStreamMS.Services.Extensions.ExtensionManager.Fire(
            OpenStreamMS.Services.Extensions.ExtensionEvent.SessionStart, HookContextFor(session, $"{domain}\\{username}"));
    }

    internal string? GetSunshineCertificatePin(Guid sessionId) =>
        _sunshine.TryGetValue(sessionId, out var manager) ? manager.CertificatePin : null;

    private SunshineManager GetOrCreateSunshineManager(StreamSession session,
        Dictionary<string, string>? profileOverrides = null) =>
        _sunshine.GetOrAdd(session.Id, _ =>
        {
            AdoptGamepadTypeFromSunshine(session);
            EnsureSunshineCredentials(session, session.RotateSunshineCredentials);
            profileOverrides ??= BuildProfileOverridesForProcessLaunch(session);
            var admission = session.CaptureAdmission;
            if ((IsRemoteIddCapture(session) || UsesRemoteIdd(session)) &&
                (admission is null || !AllowsLabCapture(session) || !admission.IsLive))
                throw new InvalidOperationException(SunshineManager.PrivilegedCaptureUnavailable);
            var config = BuildSunshineConfig(session);
            if (admission is not null)
                config = config with { Capture = "remoteidd", AdapterName = _defaultConfig.RemoteIddLabAdapterName, OutputName = null };
            var manager = new SunshineManager(
                GetSunshineInstanceExe(session.Id),
                session.Local && session.VddEnabled,
                config,
                new SunshineConfigurator.SunshineCredentials(session.SunshineAuthUser, session.SunshineAuthPass),
                profileOverrides,
                GetSunshineStatePersistPath(session.Id),
                GetSunshineStateAliasPath(session),
                runAsSystem: false,
                uniqueIdTaken: id => UniqueIdTakenByOther(session.Id, id));
            if (!session.Local && !session.IsComposite)
                manager.BindExpectedLogon(session.RdpLogon ??
                    throw new InvalidOperationException("No original isolated logon binding."));
            if (admission is not null) manager.BindCaptureAdmission(admission);
            return manager;
        });

    /// <summary>
    /// Ruta persistente del <c>sunshine_state.json</c> fuera del instance dir. Vive en
    /// <c>%ProgramData%\OpenStreamMS\state\&lt;sessionId&gt;\sunshine_state.json</c>: SYSTEM tiene
    /// permisos, sobrevive a borrados de la carpeta sessions y a reinstalaciones del
    /// servicio. SunshineManager lo usa como backup/restore para conservar named_devices.
    /// </summary>
    private static string GetSunshineStatePersistPath(Guid sessionId) =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "OpenStreamMS", "apollo-state", sessionId.ToString(), "sunshine_state.json");

    /// <summary>
    /// Ruta alternativa independiente del Guid. Si una sesion se elimina y se crea
    /// otra vez con la misma identidad logica, este backup permite recuperar el
    /// sunshine_state.json anterior.
    /// </summary>
    private static string GetSunshineStateAliasPath(StreamSession session) =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "OpenStreamMS", "apollo-state-index", BuildSunshineStateKey(session), "sunshine_state.json");

    private static string BuildSunshineStateKey(StreamSession session)
    {
        static string Norm(string? value) => (value ?? "").Trim().ToLowerInvariant();

        var identity = string.Join("|",
            Norm(session.Domain),
            Norm(session.Username),
            Norm(session.Name),
            session.SunshineStreamPort.ToString());

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static Dictionary<string, string>? BuildProfileOverridesForProcessLaunch(StreamSession session)
    {
        // Con aislamiento nativo el usuario dedicado ya tiene perfil propio
        if (!session.UseStreamProfile || session.Isolated || session.RdpSessionId == 0)
            return null;

        return StreamProfileSetup.BuildOverrides(session.RdpLogon ??
            throw new InvalidOperationException("A retained Windows logon is required for profile overrides."));
    }

    /// <summary>
    /// Si la sesión todavía no tiene credenciales para el panel web de Sunshine,
    /// las genera y las persiste. Idempotente: nunca regenera si ya existen.
    /// </summary>
    private void EnsureSunshineCredentials(StreamSession session, bool rotate)
    {
        if (!rotate &&
            !string.IsNullOrEmpty(session.SunshineAuthUser) &&
            !string.IsNullOrEmpty(session.SunshineAuthPass)) return;

        var creds = SunshineConfigurator.GenerateCredentials();
        session.SunshineAuthUser = creds.Username;
        session.SunshineAuthPass = creds.PlainPassword;
        Logger.Log(rotate
            ? $"[{session.Name}] Credenciales de Sunshine rotadas (user={creds.Username})."
            : $"[{session.Name}] Credenciales de Sunshine generadas (user={creds.Username}).",
            session.Id);
        SaveSessions();
    }

    /// <summary>
    /// Borra las credenciales internas de Sunshine para esta sesión y **mata el proceso
    /// de Sunshine** para forzar su relanzamiento con credenciales nuevas. El monitor
    /// periódico (<see cref="MonitorAll"/>, cada 5 s) lo relanzará automáticamente si
    /// la sesión sigue en estado <c>Running</c>: creará un nuevo <see cref="SunshineManager"/>,
    /// generará credenciales frescas vía <see cref="EnsureSunshineCredentials"/>, escribirá
    /// <c>sunshine_state.json</c> y arrancará Sunshine con todo sincronizado.
    /// </summary>
    public void ResetSunshineCredentials(Guid id)
    {
        var session = RequireSession(id);
        lock (session.LifecycleLock)
        {
            if (session.State is SessionState.Starting or SessionState.Stopping)
                throw new InvalidOperationException("Cannot rotate Apollo credentials during a session transition.");
            try { StopTrackedSunshine(session); }
            catch (Exception ex)
            {
                RetainStreamingStopFailure(session, ex);
                throw;
            }
            session.SunshineAuthUser = "";
            session.SunshineAuthPass = "";
            SaveSessions();
            Logger.Log($"[{session.Name}] Credenciales Apollo reseteadas; el proceso anterior está detenido.", id);
        }
    }

    private static SunshineConfigurator.SunshineConfig BuildSunshineConfig(StreamSession s) =>
        new(
            StreamPort:               s.SunshineStreamPort,
            Name:                     string.IsNullOrWhiteSpace(s.SunshineName) ? s.Name : s.SunshineName,
            Capture:                  EffectiveCapture(s),
            Encoder:                  s.Encoder,
            OutputName:               s.OutputName,
            OriginWebUiAllowed:       "pc",
            // Sin audio_sink → Sunshine usa el default de la sesión RDP donde corre.
            // Con el audio redirigido (mstsc, o FreeRDP /audio-mode:redirect), es "Remote Audio"
            // (endpoint que crea Windows para el redirect). Loopback ahí captura el
            // source del juego.
            AudioSink: null,
            ExternalDisplay:          !s.Local,
            MinLogLevel:              SunshineConfigurator.ToSunshineLogLevel(Logger.Threshold),
            Gamepad:                  s.GamepadType);

    /// <summary>
    /// Lanza <see cref="InvalidOperationException"/> si los puertos de <paramref name="session"/> no son
    /// válidos o chocan con los de <paramref name="others"/>.
    /// </summary>
    private static void EnsurePortsAvailable(StreamSession session, IEnumerable<StreamSession> others)
    {
        if (session.StreamProtocol != StreamProtocol.Moonlight)
            throw new InvalidOperationException("The requested transport is not available in the current verified Apollo payload.");
        var problem = SunshinePorts.Validate(session) ?? SunshinePorts.FindConflict(session, others);
        if (problem is not null)
            throw new InvalidOperationException(problem);
    }

    private static string PortSignature(StreamSession s) =>
        $"{s.StreamProtocol}|{s.SunshineStreamPort}";

    /// <summary>
    /// El tipo de mando también se puede cambiar desde el panel de Sunshine: si su sunshine.conf
    /// dice otro, gana ese (es el último que se tocó, porque el panel de OpenStreamMS lo escribe
    /// al momento). Sin clave es "auto", el valor por defecto de Sunshine, que su panel borra al guardar.
    /// </summary>
    private void AdoptGamepadTypeFromSunshine(StreamSession session)
    {
        var exe = GetSunshineInstanceExe(session.Id);
        string? value = null;
        if (File.Exists(exe))
        {
            try { value = SunshineConfigurator.ReadConfigValue(exe, SunshineConfigurator.GamepadKey); }
            catch (Exception ex)
            {
                Logger.Warning($"[{session.Name}] No se pudo leer gamepad de sunshine.conf: {ex.Message}", session.Id);
                return;
            }
        }
        else if (session.GamepadType is not null) return;   // instancia nueva: se escribe la de la sesión

        var fromConf = StreamSession.NormalizeGamepadType(value) ?? "auto";
        if (fromConf == session.GamepadType) return;
        Logger.Log($"[{session.Name}] Tipo de mando: {session.GamepadType ?? "sin ajuste"} → {fromConf} (sunshine.conf).", session.Id);
        session.GamepadType = fromConf;
        SaveSessions();
    }

    /// <summary>Escribe al momento el tipo de mando en el sunshine.conf de la sesión, si ya existe.</summary>
    private static void WriteGamepadType(StreamSession session)
    {
        var exe = GetSunshineInstanceExe(session.Id);
        if (session.GamepadType is not { } type || !File.Exists(exe)) return;
        try
        {
            SunshineConfigurator.SetConfigValues(exe, new Dictionary<string, string> { [SunshineConfigurator.GamepadKey] = type });
        }
        catch (Exception ex)
        {
            Logger.Warning($"[{session.Name}] No se pudo escribir el tipo de mando en sunshine.conf: {ex.Message}", session.Id);
        }
    }

    private static string? NullIfBlank(string? s)
    {
        s = StripControlChars(s);
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    /// <summary>
    /// Quita saltos de línea y demás caracteres de control: estos textos acaban como
    /// <c>clave = valor</c> en sunshine.conf, y un salto de línea pegado sin querer añadiría
    /// claves o rompería el fichero.
    /// </summary>
    private static string? StripControlChars(string? s) =>
        s is null || !s.Any(char.IsControl) ? s : new string(s.Where(c => !char.IsControl(c)).ToArray());

    /// <summary>
    /// Captura RemoteIdd: el proveedor de RDP-Tcp da a la sesión del puesto el driver propio
    /// de pantalla y Sunshine lee sus frames con capture = remoteidd. Es la captura de los
    /// puestos RDP en auto-detección y con remoteidd elegido. Si el proveedor no está en
    /// RDP-Tcp (no instalado, o se quitó al arrancar porque RDP-Tcp no escuchaba con él), el puesto usa la
    /// captura por defecto.
    /// </summary>
    private static bool UsesRemoteIdd(StreamSession session) =>
        WantsRemoteIdd(session) && RdpWrapperManager.IsRemoteIddUsable();

    /// <summary>La sesión se captura con RemoteIdd (requisito de las sesiones compuestas).</summary>
    public static bool CapturesWithRemoteIdd(StreamSession session) => UsesRemoteIdd(session);

    /// <summary>Carpeta <c>config</c> del Sunshine de la sesión (la de <c>sunshine.conf</c>).</summary>
    public static string SunshineConfigDir(Guid sessionId) =>
        Path.Combine(GetSunshineInstanceDir(sessionId), "config");

    private static bool WantsRemoteIdd(StreamSession session) =>
        !session.Local &&
        (string.IsNullOrWhiteSpace(session.Capture) || IsRemoteIddCapture(session));

    private static bool IsRemoteIddCapture(StreamSession session) =>
        string.Equals(session.Capture, "remoteidd", StringComparison.OrdinalIgnoreCase);

    private static string? EffectiveCapture(StreamSession session)
    {
        if (UsesRemoteIdd(session)) return "remoteidd";
        if (!IsRemoteIddCapture(session)) return session.Capture;
        Logger.Warning($"[{session.Name}] Captura remoteidd sin RemoteIdd activo en RDP-Tcp: se usa la captura por defecto.", session.Id);
        return null;
    }

    private static RdpDisplayOptions DisplayOptions(StreamSession session) =>
        new(session.RdpDisplayScale, session.RdpComposition);

    private static int NormalizeRdpFrameRate(int frameRate) =>
        Math.Clamp(frameRate > 0 ? frameRate : 60, 1, RdpSessionCreator.MaxFrameRate);

    private static int NormalizeRdpColorDepth(int colorDepth) => colorDepth switch
    {
        8 or 15 or 16 or 24 or 32 => colorDepth,
        _ => 32
    };

    private static string GetSunshineInstanceDir(Guid sessionId) =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sessions", sessionId.ToString(), "Apollo");

    private static string GetSunshineInstanceExe(Guid sessionId) =>
        Path.Combine(GetSunshineInstanceDir(sessionId), ApolloPayload.ExecutableName);

    private void EnsureSunshineInstance(StreamSession session,
                                               string effectiveDomain, string effectiveUsername)
    {
        var instanceDir = GetSunshineInstanceDir(session.Id);
        // Secure an existing instance before any privileged binary refresh, not after it.
        // A missing instance is created below and secured before it can be launched.
        bool existingInstance = Directory.Exists(instanceDir);
        if (!existingInstance) Directory.CreateDirectory(instanceDir);
        GrantSunshineInstanceWriteAccess(instanceDir, effectiveDomain, effectiveUsername, session.Id);

        var payload = ApolloPayload.ValidateTemplate(ApolloPayload.Root);
        // A new dedicated directory prevents old standalone backend binaries from being reused.
        // Refresh only verified source files. Never continue after a partial update.
        CopyDirectory(ApolloPayload.Root, instanceDir, skipTopLevelDir: "config");
        ApolloPayload.ValidateFiles(instanceDir, payload, instance: true);

        // El instance dir hereda los ACL restrictivos de Program Files (Usuarios=RX).
        // Sunshine corre como el usuario de sesión (no elevado) y necesita escribir
        // sunshine_state.json, sunshine.log, etc. El servicio corre como SYSTEM y puede
        // conceder el permiso aquí antes de lanzar el proceso.
        GrantSunshineInstanceWriteAccess(instanceDir, effectiveDomain, effectiveUsername, session.Id);

        // Siempre garantizar la regla de firewall, independientemente de si la instancia
        // ya existía (p.ej. sesiones creadas antes de que se añadiera este código).
        AddFirewallRule(session);
    }

    /// <summary>
    /// true si otra sesión ya usa ese uniqueid de Sunshine (mira el sunshine_state.json de
    /// su instancia).
    /// </summary>
    private bool UniqueIdTakenByOther(Guid sessionId, string uniqueId) =>
        _sessions.Keys.Any(other => other != sessionId &&
            string.Equals(SunshineManager.ReadUniqueId(
                              Path.Combine(GetSunshineInstanceDir(other), "config", "sunshine_state.json")),
                          uniqueId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Permisos de la instancia de Sunshine de una sesión:
    /// <list type="bullet">
    /// <item>Sin herencia de Program Files (Usuarios=RX): <c>config\</c> guarda la clave TLS de
    /// Sunshine, los certificados de los clientes pareados y las credenciales del panel, y los
    /// usuarios de otras sesiones o puestos no deben poder leerlos.</item>
    /// <item>El usuario de la sesión lee y ejecuta los binarios pero solo escribe en
    /// <c>config\</c>, que es donde Sunshine deja estado, log y credenciales. Si pudiera
    /// cambiar sunshine.exe o sus DLL, el código que pusiera ahí lo acabaría ejecutando otro.</item>
    /// </list>
    /// Se hace de arriba abajo y sin seguir puntos de reanálisis (junctions): cuando se toca
    /// una carpeta, la de encima ya no deja al usuario cambiar lo que contiene. Lo que haya
    /// dentro de <c>config\</c> no se toca: hereda de ella.
    /// </summary>
    private static void GrantSunshineInstanceWriteAccess(
        string dir, string domain, string username, Guid sessionId)
    {
        var account = string.IsNullOrWhiteSpace(domain) || domain == "."
            ? username
            : $"{domain}\\{username}";
        try
        {
            var user = (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
            var root = new DirectoryInfo(dir);
            for (DirectoryInfo? ancestor = root; ancestor is not null; ancestor = ancestor.Parent)
                if (ancestor.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"Refusing a reparse point in the Sunshine instance path: {ancestor.FullName}");
            const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            var top = new DirectorySecurity();
            top.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            top.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            top.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            top.AddAccessRule(new FileSystemAccessRule(user,
                FileSystemRights.ReadAndExecute, all, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(dir).SetAccessControl(top);

            var configDir = Path.Combine(dir, "config");
            ResetToInherited(new DirectoryInfo(dir), configDir);

            var config = Directory.CreateDirectory(configDir);
            if (config.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Refusing a reparse point at the Sunshine config directory.");
            var cs = new DirectorySecurity();
            cs.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
            cs.AddAccessRule(new FileSystemAccessRule(user,
                FileSystemRights.Modify, all, PropagationFlags.None, AccessControlType.Allow));
            config.SetAccessControl(cs);

            Logger.Log($"[SessionService] Permisos de la instancia ajustados para '{account}' (escritura solo en config): {dir}", sessionId);
        }
        catch (Exception ex)
        {
            Logger.Warning($"[SessionService] No se pudieron ajustar los permisos de '{account}' en {dir}: {ex.Message}", sessionId);
            throw new InvalidOperationException("Could not secure the Sunshine instance; refusing to launch or refresh it.", ex);
        }
    }

    /// <summary>
    /// Quita los permisos explícitos (p. ej. el Modificar que se daba antes al usuario en todo
    /// el árbol) para que cada elemento herede de su carpeta. No entra en <paramref name="skipDir"/>
    /// y rechaza junctions o enlaces en el árbol que se está protegiendo.
    /// </summary>
    private static void ResetToInherited(DirectoryInfo parent, string skipDir)
    {
        foreach (var entry in parent.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Refusing a reparse point in the Sunshine instance: {entry.FullName}");
            if (entry is DirectoryInfo sub)
            {
                if (string.Equals(sub.FullName.TrimEnd('\\'), skipDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    continue;
                var ds = new DirectorySecurity();
                ds.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
                sub.SetAccessControl(ds);
                ResetToInherited(sub, skipDir);
            }
            else if (entry is FileInfo file)
            {
                var fs = new FileSecurity();
                fs.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
                file.SetAccessControl(fs);
            }
        }
    }

    // The service creates only explicitly scoped rules; failures prevent startup.
    private void AddFirewallRule(StreamSession session) =>
        StreamingFirewall.Apply(session, _defaultConfig, GetSunshineInstanceExe(session.Id));

    private static void RemoveFirewallRule(Guid sessionId) => StreamingFirewall.Remove(sessionId);

    // Nunca copiar la identidad de la plantilla: evitar que otra sesión reciba sus
    // claves privadas, pareos o logs, incluso si la copia se interrumpe.
    internal static bool SkipSunshineTemplatePath(string relative, string? skipTopLevelDir = null)
    {
        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        if (string.Equals(parts[0], skipTopLevelDir, StringComparison.OrdinalIgnoreCase)) return true;
        if (parts.Length < 2 || !string.Equals(parts[0], "config", StringComparison.OrdinalIgnoreCase)) return false;
        return string.Equals(parts[1], "credentials", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(parts[1], "sunshine_state.json", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(parts[1], "webrtc_tv_clients.json", StringComparison.OrdinalIgnoreCase) ||
               parts[1].StartsWith("sunshine.log", StringComparison.OrdinalIgnoreCase);
    }

    private static void CopyDirectory(string src, string dst, string? skipTopLevelDir = null)
    {
        void CopyTree(DirectoryInfo source, string destination)
        {
            if (source.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"Refusing a reparse point in the Sunshine template: {source.FullName}");
            Directory.CreateDirectory(destination);
            foreach (var entry in source.EnumerateFileSystemInfos())
            {
                var relative = Path.GetRelativePath(src, entry.FullName);
                if (SkipSunshineTemplatePath(relative, skipTopLevelDir)) continue;
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"Refusing a reparse point in the Sunshine template: {entry.FullName}");
                var target = Path.Combine(destination, entry.Name);
                if (entry is DirectoryInfo directory)
                    CopyTree(directory, target);
                else
                {
                    File.Copy(entry.FullName, target, overwrite: true);
                    // Preserve the source timestamp.
                    File.SetLastWriteTimeUtc(target, entry.LastWriteTimeUtc);
                }
            }
        }
        CopyTree(new DirectoryInfo(src), dst);
    }

    private StreamSession RequireSession(Guid id) =>
        _sessions.TryGetValue(id, out var s) ? s
        : throw new KeyNotFoundException(RequestCulture.T("error.request"));

    private static string ResolveExePath(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) &&
            !string.Equals(Path.GetFullPath(path), ApolloPayload.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only the installed Apollo backend is supported.");
        return ApolloPayload.ExecutablePath;
    }

    // ── DTO de persistencia (solo uso interno) ────────────────────────────────

    private record SessionData(
        Guid     Id,
        string   Name,
        string   Username,
        string   Domain,
        [property: JsonConverter(typeof(ProtectedSecretConverter))] string Password,
        string   SunshineExePath,
        bool     RdpBackground,
        bool     VddEnabled,
        int      RdpWidth,
        int      RdpHeight,
        bool     Enabled,
        DateTime CreatedAt,
        bool     UseStreamProfile   = false,
        /// <summary>Campo legacy: antes se guardaba el puerto del panel web. Si &gt; 0 se usa para derivar StreamPort (WebPort-1) al cargar.</summary>
        int      SunshineWebPort    = 0,
        string?  SunshineName       = null,
        string?  Capture            = null,
        string?  Encoder            = null,
        string?  OutputName         = null,
        string?  OriginWebUiAllowed = null,
        string?  SunshineAuthUser   = null,
        [property: JsonConverter(typeof(ProtectedSecretConverter))] string? SunshineAuthPass = null,
        bool     RotateSunshineCredentials = false,
        /// <summary>Puerto base Moonlight (autoritativo). Si falta, se deriva de SunshineWebPort-1.</summary>
        int      SunshineStreamPort = 0,
        int      RdpFrameRate = 60,
        int      RdpColorDepth = 32,
        /// <summary>Aislamiento nativo: usuario local dedicado gestionado por el servicio.</summary>
        bool     Isolated = false,
        /// <summary>Solo con Isolated: borrar el perfil del usuario dedicado al detener.</summary>
        bool     IsolatedEphemeral = false,
        /// <summary>Protocolos de streaming. Null en sesiones anteriores a WebRTC = Moonlight.</summary>
        StreamProtocol? StreamProtocol = null,
        int WebRtcPort = 0,
        int WebRtcMediaPortMin = 0,
        int WebRtcMediaPortMax = 0,
        /// <summary>Sesión local: Sunshine en el escritorio físico, sin RDP.</summary>
        bool     Local = false,
        /// <summary>Usuario dedicado reutilizado de otra sesión. Null = el que sale del Id.</summary>
        string?  IsolatedUsername = null,
        /// <summary>Escala de la pantalla en %. 0 en sesiones anteriores = 100.</summary>
        int      RdpDisplayScale = 100,
        /// <summary>Ritmo de composición. Null en sesiones anteriores = Smooth.</summary>
        RdpCompositionMode? RdpComposition = null,
        /// <summary>Huecos de una sesión compuesta. Null en las sesiones normales.</summary>
        List<CompositeSlot>? Composite = null,
        /// <summary>Sesión del teclado, el ratón y el audio de una compuesta.</summary>
        Guid?    CompositeInput = null,
        /// <summary>Mando que emula Sunshine (auto, x360, ds4); null en sesiones de antes del ajuste.</summary>
        string?  GamepadType = null,
        /// <summary>Se puede apagar y reiniciar el PC desde la sesión (HUD y apps de Moonlight).</summary>
        bool     AllowPower = false);
}
