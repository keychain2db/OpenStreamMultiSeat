using OpenStreamMS.Core.Helpers;
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http.Headers;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace OpenStreamMS.Services.Sunshine
{
    public enum SunshineRunStatus
    {
        Running,
        Started,
        UnexpectedExit,
        LaunchFailed
    }

    public sealed record SunshineRunResult(
        SunshineRunStatus Status,
        int Pid = 0,
        string? Message = null);

    public class SunshineManager
    {
        private readonly string _sunshineExe;
        private readonly bool   _vddEnabled;
        private readonly SunshineConfigurator.SunshineConfig _cfg;
        private readonly SunshineConfigurator.SunshineCredentials? _creds;
        private readonly Dictionary<string, string>? _envOverrides;
        public const string PrivilegedCaptureUnavailable =
            "RemoteIdd capture is disabled until the admitted Apollo capture path has been qualified on Windows.";

        private readonly string? _statePersistPath;
        private readonly string? _stateAliasPath;
        private FileSystemWatcher? _stateWatcher;
        private System.Threading.Timer? _statePollTimer;
        private DateTime _lastMirrorUtc = DateTime.MinValue;
        private readonly object _mirrorLock = new();
        private int  _sunshinePid = 0;
        private readonly object _processLock = new();
        private SafeProcessHandle? _processHandle;
        private Process? _debugProcess;
        private bool _retired;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(SafeProcessHandle handle, uint exitCode);

        private bool WaitForOwnedProcessExit(uint milliseconds)
        {
            var handle = _processHandle ?? throw new InvalidOperationException("Missing Sunshine creation handle.");
            return WaitForSingleObject(handle, milliseconds) switch
            {
                0 => true,
                0x102 => false,
                _ => throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()),
            };
        }

        private void ReleaseOwnedProcess()
        {
            if (_debugProcess is not null) _debugProcess.Dispose();
            else _processHandle?.Dispose();
            _debugProcess = null;
            _processHandle = null;
            _sunshinePid = 0;
        }

        private void TerminateOwnedProcess()
        {
            if (WaitForOwnedProcessExit(0)) return;
            if (!TerminateProcess(_processHandle!, 1))
            {
                var error = Marshal.GetLastWin32Error();
                if (!WaitForOwnedProcessExit(0))
                    throw new System.ComponentModel.Win32Exception(error);
            }
            if (!WaitForOwnedProcessExit(5000))
                throw new TimeoutException("Sunshine did not exit after termination.");
        }

        private string? _certificatePin;
        internal string? CertificatePin => _sunshinePid > 0 ? _certificatePin : null;
        private bool _configured  = false;
        private uint _boundSessionId;
        private SecurityIdentifier? _boundUserSid;
        private ulong? _boundLogonId;
        private RemoteIddAdmission? _captureAdmission;

        // Qualification-build integration only: normal service startup still refuses RemoteIdd.
        // The session owner, not the Apollo process manager, owns the grant lifetime.
        internal void BindCaptureAdmission(RemoteIddAdmission admission)
        {
            lock (_processLock)
            {
                if (_captureAdmission is not null || _sunshinePid != 0 || _configured ||
                    _boundSessionId == 0 || _boundUserSid is null || _boundLogonId is null ||
                    !_cfg.ExternalDisplay || !string.Equals(_cfg.Capture, "remoteidd", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("An isolated RemoteIdd manager must be bound before launch.");
                _captureAdmission = admission ?? throw new ArgumentNullException(nameof(admission));
            }
        }

        internal static string RemoteIddLaunchArguments(string channel, RemoteIddAdmission.MonitorTarget target)
        {
            if (target.AdapterLuid == 0 || target.RenderAdapterLuid == 0 || target.ContainerId == Guid.Empty || channel.Length != 32 || channel.All(c => c == '0') ||
                channel.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
                throw new ArgumentException("Invalid admitted RemoteIdd channel.");
            return FormattableString.Invariant($" capture=remoteidd remoteidd_channel={channel} remoteidd_display_binding={target.AdapterLuid:x16}:{target.TargetId:x8}:{target.RenderAdapterLuid:x16}:{Convert.ToHexString(target.ContainerId.ToByteArray()).ToLowerInvariant()}");
        }


        internal void BindExpectedLogon(RdpSessionCreator.RdpLogonBinding binding)
        {
            if (_boundUserSid is not null)
                throw new InvalidOperationException("Sunshine logon is already bound.");
            _boundSessionId = binding.SessionId;
            _boundUserSid = binding.AccountSid;
            _boundLogonId = binding.LogonId;
        }
        private DateTime _lastStartLocal = DateTime.MinValue;

        public SunshineManager(string sunshineExePath,
                               bool vddEnabled,
                               SunshineConfigurator.SunshineConfig cfg,
                               SunshineConfigurator.SunshineCredentials? credentials = null,
                               Dictionary<string, string>? envOverrides = null,
                               string? statePersistPath = null,
                               string? stateAliasPath = null,
                               bool runAsSystem = false,
                               Func<string, bool>? uniqueIdTaken = null)
        {
            if (runAsSystem)
                throw new InvalidOperationException(PrivilegedCaptureUnavailable);
            _uniqueIdTaken         = uniqueIdTaken;
            _sunshineExe           = sunshineExePath;
            _vddEnabled            = vddEnabled;
            _cfg                   = cfg;
            _creds                 = credentials;
            _envOverrides          = envOverrides;
            _statePersistPath      = statePersistPath;
            _stateAliasPath        = stateAliasPath;
        }

        /// <summary>
        /// Dice si otra sesión ya usa ese <c>uniqueid</c> de Sunshine. Moonlight identifica el
        /// equipo por él: dos instancias con el mismo se confunden en un solo host.
        /// </summary>
        private readonly Func<string, bool>? _uniqueIdTaken;

        private string ActiveStatePath =>
            Path.Combine(Path.GetDirectoryName(_sunshineExe)!, "config", "sunshine_state.json");

        /// <summary>
        /// Lanza sunshine.exe en la sesión RDP indicada si no está ya corriendo.
        /// Si VDD está habilitado, parchea apps.json antes del primer arranque.
        /// </summary>
        public SunshineRunResult EnsureRunning(uint sessionId)
        {
            lock (_processLock) return EnsureRunningCore(sessionId);
        }

        private SunshineRunResult EnsureRunningCore(uint sessionId)
        {
            if (_retired)
                return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, "Sunshine manager has been retired.");
            if (string.Equals(_cfg.Capture, "remoteidd", StringComparison.OrdinalIgnoreCase) && _captureAdmission is null)
                return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, PrivilegedCaptureUnavailable);
            if (_captureAdmission is not null && !_captureAdmission.IsLive)
            {
                // Stop the owned streaming process, not the Windows desktop.
                // If termination fails, retain the manager/handle for recovery.
                Stop();
                return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, "RemoteIdd capture admission expired; Windows session retained.");
            }
            if (_captureAdmission is not null && _captureAdmission.IsMonitorRetired())
            {
                // Do not revoke the desktop-owned grant: the native extended desktop remains owned by the session.
                Stop();
                return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, "RemoteIdd streaming monitor retired; Windows session and native displays retained.");
            }
            // Camino caliente: el monitor pasa por aqui cada 5 s por sesion. Sin log:
            // antes escribia una linea por tick (~17k/dia) en disco y en el log de sesion.
            if (_sunshinePid > 0 && !WaitForOwnedProcessExit(0))
                return new SunshineRunResult(SunshineRunStatus.Running, _sunshinePid);

            if (_sunshinePid > 0)
            {
                var deadPid = _sunshinePid;
                ReleaseOwnedProcess();

                var crash = SunshineCrashDetector.TryFindRecentFault(_sunshineExe, deadPid, _lastStartLocal);
                var message = crash ??
                    $"Sunshine exited unexpectedly (PID={deadPid}); no recent Application Error event found.";

                Logger.Log($"[Sunshine] {message}");
                return new SunshineRunResult(SunshineRunStatus.UnexpectedExit, 0, message);
            }

            if (!File.Exists(_sunshineExe))
            {
                var message = $"sunshine.exe not found at: {_sunshineExe}";
                Logger.Error($"[Sunshine] {message}");
                return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, message);
            }

            // Bind filesystem access to the original user; a recycled WTS session ID is not
            // enough to authorize delayed mirror or configuration callbacks.
            try
            {
                RunAsSunshineUser(sessionId, () => { });
                foreach (var path in GetStatePathCandidates())
                    SecureFile.EnsureAdminDirectory(Path.GetDirectoryName(path)!);
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Sunshine] Could not verify the session identity: {ex.Message}");
                return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, "Could not verify Sunshine session identity.");
            }

            if (!_configured)
            {
                // El estado de emparejamiento es independiente de credentials_file.
                RestoreStateBackup();


                try
                {
                    RunAsSunshineUser(sessionId, () => SunshineConfigurator.WriteConfig(_sunshineExe, _cfg));
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] No se pudo actualizar sunshine.conf: {ex.Message}");
                    return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, "Could not configure Sunshine.");
                }

                if (_creds is not null)
                {
                    try
                    {
                        RunAsSunshineUser(sessionId, () => SunshineConfigurator.WriteCredentials(_sunshineExe, _creds));
                    }
                    catch (Exception)
                    {
                        Logger.Warning("[Sunshine] No se pudo provisionar credenciales.");
                        return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, "Could not provision Sunshine credentials.");
                    }
                }

                EnsureOwnUniqueId();

                if (_vddEnabled)
                {
                    try
                    {
                        RunAsSunshineUser(sessionId, () => SunshineConfigurator.EnableVirtualDisplay(_sunshineExe));
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"[Sunshine] No se pudo configurar VDD en apps.json: {ex.Message}");
                    }
                }

                try
                {
                    RunAsSunshineUser(sessionId, () => SunshineConfigurator.ConfigureAppEnvironment(_sunshineExe, _envOverrides));
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] No se pudo configurar entorno aislado en apps.json: {ex.Message}");
                }

                try
                {
                    RunAsSunshineUser(sessionId, () => SunshineConfigurator.ConfigureSteamEntry(_sunshineExe));
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] No se pudo configurar la entrada de Steam en apps.json: {ex.Message}");
                }

                try
                {
                    RunAsSunshineUser(sessionId, () => SunshineConfigurator.ConfigurePowerEntries(_sunshineExe));
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] No se pudieron configurar las entradas Reboot/Power Off en apps.json: {ex.Message}");
                }

                try
                {
                    var apps = OpenStreamMS.Services.Extensions.ExtensionManager.Instance?.GetSunshineApps() ?? [];
                    RunAsSunshineUser(sessionId, () => SunshineConfigurator.ConfigureExtensionApps(_sunshineExe, apps));
                }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] No se pudieron configurar las apps de extensiones en apps.json: {ex.Message}");
                    return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, "Could not reconcile Sunshine extension apps.");
                }

                _configured = true;
            }

            // Capturar la identidad local antes de abrir el puerto. No confiar en un
            // certificado presentado por el primer proceso que responda en localhost.
            try
            {
                _certificatePin = null;
                var configDir = Path.Combine(Path.GetDirectoryName(_sunshineExe)!, "config");
                RunAsSunshineUser(sessionId, () => _certificatePin = SunshineTlsIdentity.Prepare(configDir));
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Sunshine] No se pudo preparar identidad TLS: {ex.Message}");
                return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, "Could not prepare Sunshine TLS identity.");
            }

            // Pasar el .conf como argv[1] fuerza a Sunshine a no usar %APPDATA% como fuente
            // de configuración/estado. Dentro del conf, file_state/file_apps/pkey/cert son
            // rutas absolutas a la carpeta de la sesión, así la instancia queda totalmente
            // aislada y persistente entre reinicios del servicio.
            var configPath = Path.Combine(Path.GetDirectoryName(_sunshineExe)!, "config", "sunshine.conf");
            var argQuoted = $"\"{configPath}\" upnp=disabled origin_web_ui_allowed=pc restrict_new_clients=enabled" +
                (_cfg.ExternalDisplay ? " external_display=enabled headless_mode=disabled" : "");

            // Marca el final del log ANTES de lanzar: la verificacion del encoder solo
            // mira las lineas del arranque nuevo (Sunshine sondea encoders nada mas
            // arrancar y escribe el veredicto al instante).
            var logMark = CaptureLogMark();

            var result = StartSunshineProcess(sessionId, argQuoted);

            if (result.Status == SunshineRunStatus.Started && result.Pid > 0)
            {
                // Si el sondeo cayo a encode por software (libx264) — porque la sesion
                // estaba bloqueada en ese instante — relanza UNA vez con la sesion ya
                // desbloqueada para forzar la GPU (amdvce/h264_amf). Evita el 4K diente
                // de sierra 60→8 por CPU.
                result = VerifyHardwareEncoderOrRelaunch(sessionId, argQuoted, logMark, result);
                if (result.Pid > 0)
                    StartStateMirror();
            }

            return result;
        }

        private void RunAsSunshineUser(uint sessionId, Action action)
        {
            using var identity = WindowsIdentity.GetCurrent();
            void VerifyAndRun()
            {
                using var caller = WindowsIdentity.GetCurrent();
                if (identity.IsSystem && !ProcessInSession.TokenBelongsToSession(caller.AccessToken, sessionId))
                    throw new InvalidOperationException("Apollo impersonation token belongs to another session.");
                var sid = caller.User ?? throw new InvalidOperationException("Missing session SID.");
                var logon = ProcessInSession.GetTokenLogonId(caller.AccessToken, sid) ??
                    throw new InvalidOperationException("Missing session logon identity.");
                if (_boundUserSid is null)
                {
                    _boundSessionId = sessionId;
                    _boundUserSid = sid;
                    _boundLogonId = logon;
                }
                if (_boundSessionId != sessionId || !_boundUserSid.Equals(sid) || _boundLogonId != logon)
                    throw new InvalidOperationException("Sunshine session identity changed.");
                action();
            }

            if (identity.IsSystem)
                ProcessInSession.RunAsSessionUser(sessionId, VerifyAndRun);
            else
                VerifyAndRun();
        }

        private T ReadAsBoundUser<T>(Func<T> read)
        {
            if (_boundUserSid is null) throw new InvalidOperationException("Sunshine session identity is not bound.");
            T result = default!;
            RunAsSunshineUser(_boundSessionId, () => { result = read(); });
            return result;
        }

        private void WriteAsBoundUser(Action write)
        {
            if (_boundUserSid is null) throw new InvalidOperationException("Sunshine session identity is not bound.");
            RunAsSunshineUser(_boundSessionId, write);
        }

        private string SunshineLogPath =>
            Path.Combine(Path.GetDirectoryName(_sunshineExe)!, "config", "sunshine.log");

        /// <summary>
        /// Posicion del final del log + sus primeros bytes. Sunshine 2026.9+ rota el log
        /// al arrancar (sunshine.log → .1): si la cabecera cambia, el fichero es nuevo y
        /// hay que leerlo desde 0 (solo con la longitud se saltaria el inicio del log
        /// nuevo si ya supera el tamaño del anterior, que es donde sale el encoder).
        /// </summary>
        private readonly record struct LogMark(long Offset, byte[] Head);

        private const int LogHeadBytes = 256;
        internal const int MaximumEncoderLogBytes = 1024 * 1024;

        // Sunshine 2026.9+ tarda ~16 s desde el arranque hasta sondear encoders (display
        // manager + enumeracion de pantallas); con 12 s el veredicto salia siempre Unknown.
        private const int EncoderVerdictTimeoutMs = 30_000;

        private LogMark CaptureLogMark()
        {
            try
            {
                return ReadAsBoundUser(() =>
                {
                    if (!File.Exists(SunshineLogPath)) return new LogMark(0, []);
                    using var fs = OpenEncoderLog(SunshineLogPath);
                    return new LogMark(fs.Length, ReadHead(fs, LogHeadBytes));
                });
            }
            catch { return new LogMark(0, []); }
        }

        private static byte[] ReadHead(FileStream fs, int count)
        {
            var buf = new byte[count];
            fs.Seek(0, SeekOrigin.Begin);
            int n = fs.ReadAtLeast(buf, count, throwOnEndOfStream: false);
            return n == count ? buf : buf[..n];
        }

        /// <summary>
        /// Lanza sunshine.exe en la sesión RDP (SYSTEM → ProcessInSession; debug → directo).
        /// No arranca el state mirror: lo hace el llamante una vez fijado el PID definitivo
        /// para no duplicarlo si hay que relanzar.
        /// </summary>
        private SunshineRunResult StartSunshineProcess(uint sessionId, string argQuoted)
        {
            if (_captureAdmission is not null)
            {
                try
                {
                    if (sessionId != _boundSessionId || _boundUserSid is null || _boundLogonId is null)
                        throw new InvalidOperationException("Apollo launch does not match the admitted logon.");
                    var binding = new RdpSessionCreator.RdpLogonBinding(sessionId, _boundUserSid, _boundLogonId.Value);
                    var capture = _captureAdmission.GetReadyCapture(binding);
                    argQuoted += RemoteIddLaunchArguments(capture.Channel, capture.Target);
                }
                catch (Exception)
                {
                    return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, "Admitted RemoteIdd channel is unavailable.");
                }
            }
            // Do not write runtime capture identifiers or other launch arguments to logs.
            Logger.Log($"[Apollo] Lanzando en sesión {sessionId}: {_sunshineExe}");
            try
            {
                _lastStartLocal = DateTime.Now;

                if (WindowsIdentity.GetCurrent().IsSystem)
                {
                    // Producción (SYSTEM): lanzar en la sesión RDP usando ProcessInSession.
                    // Prioridad Normal: Sunshine ya eleva sus hilos de captura/encode por su
                    // cuenta; AboveNormal en todo el proceso coincidio con microsaltos.
                    _sunshinePid = new ProcessInSession().LaunchInSession(
                        sessionId, _sunshineExe, argQuoted, _envOverrides,
                        expectedAccountSid: _boundUserSid, expectedLogonId: _boundLogonId,
                        retainProcessHandle: handle => _processHandle = handle);
                }
                else
                {
                    // Debug (no SYSTEM): WTSQueryUserToken no está disponible, lanzar directo
                    RunAsSunshineUser(sessionId, () => { });
                    var psi = new ProcessStartInfo(_sunshineExe, argQuoted)
                    {
                        WorkingDirectory = Path.GetDirectoryName(_sunshineExe),
                        UseShellExecute = _envOverrides is not { Count: > 0 }
                    };

                    if (_envOverrides is { Count: > 0 })
                    {
                        foreach (var (key, value) in _envOverrides)
                            psi.Environment[key] = value;
                    }

                    _debugProcess = Process.Start(psi);
                    if (_debugProcess is not null)
                    {
                        _processHandle = _debugProcess.SafeHandle;
                        _sunshinePid = _debugProcess.Id;
                    }
                }

                if (_sunshinePid > 0)
                    Logger.Info($"[Sunshine] Started with PID {_sunshinePid}");
                else
                    Logger.Error("[Sunshine] Could not launch");

                return _sunshinePid > 0
                    ? new SunshineRunResult(SunshineRunStatus.Started, _sunshinePid)
                    : new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, "Could not launch sunshine.exe.");
            }
            catch (Exception ex)
            {
                Logger.Error($"[Sunshine] Error al lanzar: {ex.Message}");
                ReleaseOwnedProcess();
                return new SunshineRunResult(SunshineRunStatus.LaunchFailed, 0, ex.Message);
            }
        }

        private enum EncoderVerdict { Unknown, Hardware, Software }

        /// <summary>
        /// Comprueba el veredicto del sondeo de encoders en el log. Si fue SOFTWARE
        /// (libx264 / "Couldn't find any working encoder"), mata y relanza Sunshine UNA
        /// vez (la sesión ya está desbloqueada → debería encontrar h264_amf). Si fue
        /// hardware o no se pudo determinar, deja el proceso como está.
        /// </summary>
        private SunshineRunResult VerifyHardwareEncoderOrRelaunch(
            uint sessionId, string argQuoted, LogMark logMark, SunshineRunResult current)
        {
            var verdict = WaitForEncoderVerdict(logMark, timeoutMs: EncoderVerdictTimeoutMs);

            if (verdict == EncoderVerdict.Hardware)
            {
                Logger.Log("[Sunshine] Encoder hardware confirmado (amdvce/h264_amf).");
                return current;
            }
            if (verdict == EncoderVerdict.Unknown)
            {
                Logger.Warning("[Sunshine] No se pudo confirmar el encoder en el log; se deja como está.");
                return current;
            }

            Logger.Warning("[Sunshine] El sondeo cayó a encode SOFTWARE (libx264 → 4K diente de sierra). " +
                           "Relanzando una vez con la sesión ya desbloqueada para forzar GPU...");
            if (_sunshinePid > 0) TerminateOwnedProcess();
            ReleaseOwnedProcess();

            var retryMark = CaptureLogMark();
            var retry = StartSunshineProcess(sessionId, argQuoted);
            if (retry.Status == SunshineRunStatus.Started && retry.Pid > 0)
            {
                var v2 = WaitForEncoderVerdict(retryMark, timeoutMs: EncoderVerdictTimeoutMs);
                if (v2 == EncoderVerdict.Hardware)
                    Logger.Log("[Sunshine] Tras relanzar: encoder hardware confirmado.");
                else
                    Logger.Warning($"[Sunshine] Tras relanzar el encoder sigue sin confirmarse como hardware (verdict={v2}).");
            }
            return retry;
        }

        /// <summary>
        /// Lee las líneas nuevas del sunshine.log (desde <paramref name="from"/>)
        /// hasta detectar si el sondeo eligió hardware (Creating encoder [*_amf]) o
        /// software (libx264 / "Couldn't find any working encoder"), o agotar el timeout.
        /// </summary>
        private EncoderVerdict WaitForEncoderVerdict(LogMark from, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                string chunk;
                try { chunk = ReadAsBoundUser(() => ReadLogFrom(SunshineLogPath, from)); }
                catch { return EncoderVerdict.Unknown; }
                if (chunk.Length > 0)
                {
                    if (chunk.Contains("Creating encoder [h264_amf]") ||
                        chunk.Contains("Creating encoder [hevc_amf]") ||
                        chunk.Contains("Creating encoder [av1_amf]"))
                        return EncoderVerdict.Hardware;

                    if (chunk.Contains("Couldn't find any working encoder") ||
                        chunk.Contains("[libx264 @"))
                        return EncoderVerdict.Software;
                }
                Thread.Sleep(500);
            }
            return EncoderVerdict.Unknown;
        }

        private static string ReadLogFrom(string path, LogMark from)
        {
            try
            {
                if (!File.Exists(path)) return "";
                using var fs = OpenEncoderLog(path);
                long offset = from.Offset;
                if (offset > fs.Length ||
                    (offset > 0 && !ReadHead(fs, from.Head.Length).AsSpan().SequenceEqual(from.Head)))
                    offset = 0;   // log truncado/rotado: fichero nuevo
                fs.Seek(offset, SeekOrigin.Begin);
                return ReadEncoderLogChunk(fs);
            }
            catch { return ""; }
        }

        private static FileStream OpenEncoderLog(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Encoder log must not be a reparse point.");
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        // A session user controls this log. Never scan an unbounded or growing file
        // as SYSTEM, and do not interpret an oversized chunk as an encoder verdict.
        internal static string ReadEncoderLogChunk(Stream stream)
        {
            long remaining = stream.Length - stream.Position;
            if (remaining < 0 || remaining > MaximumEncoderLogBytes) return "";
            var bytes = new byte[(int)remaining];
            int read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return Encoding.UTF8.GetString(bytes, 0, read);
        }

        public void Stop()
        {
            lock (_processLock)
            {
                // Fence queued watcher, timer and pairing callbacks before the
                // instance can be replaced or its files reused by another manager.
                // Lock order is process -> mirror; callbacks never take processLock.
                lock (_mirrorLock)
                {
                    if (!_retired)
                    {
                        MirrorStateToBackup(force: true);
                        _retired = true;
                    }
                }

                StopStateMirror();

                if (_sunshinePid > 0)
                {
                    TerminateOwnedProcess();
                    Logger.Log($"[Sunshine] Proceso {_sunshinePid} detenido");
                }
                ReleaseOwnedProcess();
                _lastStartLocal = DateTime.MinValue;
            }
        }

        /// <summary>
        /// Fuerza un mirror del <c>sunshine_state.json</c> activo al backup persistente
        /// sin tocar el proceso.
        /// </summary>
        public void FlushStateMirror()
        {
            MirrorStateToBackup(force: true);
        }

        /// <summary>
        /// Si otra sesión ya usa el <c>uniqueid</c> de esta (heredado de la plantilla o del
        /// backup de otra sesión en versiones anteriores), le pone uno nuevo antes de arrancar
        /// Sunshine y lo copia a los backups. Los pareos se conservan, pero Moonlight verá un
        /// equipo nuevo para esta sesión.
        /// </summary>
        private void EnsureOwnUniqueId()
        {
            if (_uniqueIdTaken is null) return;
            try
            {
                var path = ActiveStatePath;
                var state = ReadAsBoundUser(() => File.Exists(path) ? JsonNode.Parse(ReadBoundedText(path)) as JsonObject : null);
                if (state?["root"] is not JsonObject root ||
                    root["uniqueid"]?.GetValue<string>() is not { Length: > 0 } current ||
                    !_uniqueIdTaken(current))
                    return;

                var fresh = Guid.NewGuid().ToString().ToUpperInvariant();
                root["uniqueid"] = fresh;
                var text = state!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                WriteAsBoundUser(() => SecureFile.WriteAllText(path, text));
                Logger.Warning($"[Sunshine] Another session was using the same uniqueid ({current}); this one changes to {fresh}. " +
                               "In Moonlight it will appear as a new host.");
                MirrorStateToBackup(force: true);
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Sunshine] No se pudo comprobar el uniqueid: {ex.Message}");
            }
        }

        /// <summary>
        /// Lee el <c>uniqueid</c> del <c>sunshine_state.json</c> indicado. Null si no lo tiene.
        /// </summary>
        public static string? ReadUniqueId(string stateFile)
        {
            try
            {
                if (!File.Exists(stateFile)) return null;
                return (JsonNode.Parse(File.ReadAllText(stateFile)) as JsonObject)?["root"]?["uniqueid"]?.GetValue<string>();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Si existe un <c>sunshine_state.json</c> en la ubicación persistente fuera del
        /// instance dir, lo copia a la carpeta config de Sunshine antes de arrancar. Así
        /// los pareos Moonlight (<c>named_devices</c>) y demás estado sobreviven a:
        /// reinicios del servicio, recreación de la sesión RDP y borrados accidentales del
        /// instance dir.
        /// </summary>
        private void RestoreStateBackup()
        {
            try
            {
                var backup = GetBestRestoreCandidate();
                if (backup is null)
                {
                    Logger.Log("[Sunshine] No hay backup util de sunshine_state.json para restaurar.");
                    return;
                }

                var activePath = ActiveStatePath;
                var active = ReadAsBoundUser(() => ReadStateSnapshot(activePath));

                // Compare useful state instead of file size: credentials and paired
                // devices are what must survive restarts and accidental recreation.
                if (!ShouldRestoreState(active, backup))
                {
                    Logger.Log($"[Sunshine] sunshine_state.json activo conserva estado suficiente (devices={active.NamedDeviceCount}, creds={active.HasCredentials}); no se restaura.");
                    return;
                }

                // Read the already validated backup under the service identity, but never open
                // a session-controlled destination for writing as SYSTEM.
                WriteAsBoundUser(() => SecureFile.WriteAllText(activePath, backup.Text!));
                Logger.Log($"[Sunshine] sunshine_state.json restaurado desde backup (devices={backup.NamedDeviceCount}, creds={backup.HasCredentials}): {backup.Path} -> {activePath}");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Sunshine] No se pudo restaurar sunshine_state.json: {ex.Message}");
            }
        }

        private StateSnapshot? GetBestRestoreCandidate()
        {
            // Solo los backups de esta sesión (por Guid y por identidad). Antes, sin ninguno, se
            // tomaba el único que hubiera en %ProgramData%\OpenStreamMS\state aunque fuera de
            // otra sesión: la nueva heredaba su uniqueid y sus pareos, y Moonlight veía las dos
            // como el mismo equipo.
            var candidates = GetStatePathCandidates()
                .Select(ReadStateSnapshot)
                .Where(IsUsableStateBackup)
                .ToList();

            return candidates
                .OrderByDescending(c => c.HasNamedDevicesKey)
                .ThenByDescending(c => c.LastWriteUtc)
                .ThenByDescending(c => IsPrimaryStatePath(c.Path))
                .ThenByDescending(c => c.NamedDeviceCount)
                .ThenByDescending(c => c.HasCredentials)
                .FirstOrDefault();
        }

        private IEnumerable<string> GetStatePathCandidates()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var path in new[] { _statePersistPath, _stateAliasPath })
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (seen.Add(path))
                    yield return path;
            }
        }

        private bool IsPrimaryStatePath(string path) =>
            !string.IsNullOrWhiteSpace(_statePersistPath) &&
            string.Equals(path, _statePersistPath, StringComparison.OrdinalIgnoreCase);

        private static bool ShouldRestoreState(StateSnapshot active, StateSnapshot backup)
        {
            if (!active.Exists || !active.ValidJson) return true;
            // named_devices presente (aunque sea "" o []) es estado deliberado de
            // Sunshine. Lo respetamos salvo que el backup sea más reciente: eso indica
            // que el activo es una copia vieja/vacía del instance dir.
            if (backup.HasNamedDevicesKey)
            {
                if (!active.HasNamedDevicesKey) return true;
                if (backup.LastWriteUtc > active.LastWriteUtc.AddMilliseconds(100) &&
                    !SameNamedDeviceState(active, backup))
                    return true;
            }

            if (backup.HasCredentials && !active.HasCredentials && !active.HasNamedDevicesKey)
                return true;

            return false;
        }

        private static bool SameNamedDeviceState(StateSnapshot a, StateSnapshot b) =>
            a.HasNamedDevicesKey == b.HasNamedDevicesKey &&
            a.HasNamedDevicesArray == b.HasNamedDevicesArray &&
            a.NamedDeviceCount == b.NamedDeviceCount;

        private static bool IsUsableStateBackup(StateSnapshot state) =>
            state.Exists && state.ValidJson && (state.HasCredentials || state.HasNamedDevicesKey);

        private static StateSnapshot ReadStateSnapshot(string path)
        {
            if (!File.Exists(path))
                return new StateSnapshot(path, false, false, false, false, false, 0, 0, DateTime.MinValue, null);

            var info = new FileInfo(path);
            var validJson = false;
            var hasCredentials = false;
            var hasNamedDevicesKey = false;
            var hasNamedDevicesArray = false;
            var namedDeviceCount = 0;
            string? text = null;

            try
            {
                text = ReadBoundedText(path);
                if (JsonNode.Parse(text) is JsonObject root)
                {
                    validJson = true;
                    hasCredentials =
                        HasJsonString(root, "username") &&
                        HasJsonString(root, "salt") &&
                        HasJsonString(root, "password");

                    if (root["root"] is JsonObject rootObj && rootObj.ContainsKey("named_devices"))
                    {
                        // Sunshine usa Boost.PropertyTree: cuando se borra el último device,
                        // named_devices se serializa como "" (string vacío), no como []. Hay
                        // que distinguir "key ausente" (estado corrupto/inicial) de "key presente
                        // con 0 devices" (intención del usuario tras borrar todos los pareos).
                        hasNamedDevicesKey = true;
                        if (rootObj["named_devices"] is JsonArray devices)
                        {
                            hasNamedDevicesArray = true;
                            namedDeviceCount = devices.Count;
                        }
                    }
                }
            }
            catch
            {
                validJson = false;
            }

            return new StateSnapshot(
                path,
                true,
                validJson,
                hasCredentials,
                hasNamedDevicesKey,
                hasNamedDevicesArray,
                namedDeviceCount,
                info.Length,
                info.LastWriteTimeUtc,
                text);
        }

        internal const int MaximumStateBytes = 8 * 1024 * 1024;

        internal static string ReadBoundedText(string path)
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Refusing to read a reparse point as Sunshine state.");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaximumStateBytes) throw new IOException("Sunshine state exceeds the size limit.");
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            int count;
            while ((count = stream.Read(chunk, 0, chunk.Length)) != 0)
            {
                if (buffer.Length + count > MaximumStateBytes) throw new IOException("Sunshine state exceeds the size limit.");
                buffer.Write(chunk, 0, count);
            }
            buffer.Position = 0;
            using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        private static bool HasJsonString(JsonObject obj, string key) =>
            obj[key] is JsonValue value &&
            value.TryGetValue<string>(out var text) &&
            !string.IsNullOrWhiteSpace(text);

        private sealed record StateSnapshot(
            string Path,
            bool Exists,
            bool ValidJson,
            bool HasCredentials,
            bool HasNamedDevicesKey,
            bool HasNamedDevicesArray,
            int NamedDeviceCount,
            long Length,
            DateTime LastWriteUtc,
            string? Text);

        /// <summary>
        /// Arranca un FileSystemWatcher sobre el <c>sunshine_state.json</c> activo: cada vez
        /// que Sunshine lo reescribe (p.ej. un pareo nuevo desde Moonlight) lo replicamos a
        /// la ubicación persistente. Hace un mirror inicial inmediato por si Sunshine ya
        /// había escrito antes de armar el watcher.
        /// </summary>
        private void StartStateMirror()
        {
            var targets = GetStatePathCandidates().ToList();
            if (targets.Count == 0) return;

            try
            {
                var activePath = ActiveStatePath;
                var dir = Path.GetDirectoryName(activePath)!;
                StopStateMirror();

                WriteAsBoundUser(() =>
                {
                    // The watcher handle is opened as the user; do not flow the
                    // impersonated execution context into asynchronous service callbacks.
                    using var flow = System.Threading.ExecutionContext.SuppressFlow();
                    _stateWatcher = new FileSystemWatcher(dir, "sunshine_state.json")
                    {
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.FileName,
                    };
                    _stateWatcher.Changed += OnStateChanged;
                    _stateWatcher.Created += OnStateChanged;
                    _stateWatcher.Renamed += OnStateChanged;
                    _stateWatcher.EnableRaisingEvents = true;
                });

                MirrorStateToBackup(force: true);

                // Safety net: polling cada 5 s. FileSystemWatcher en Windows
                // puede perder eventos si el buffer se desborda durante un burst
                // (p.ej. múltiples escrituras de Sunshine al emparejar). El poll
                // detecta cambios por mtime y compensa.
                _statePollTimer = new System.Threading.Timer(
                    _ => MirrorStateToBackupIfStale(),
                    null,
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(5));

                Logger.Log($"[Sunshine] Mirror de sunshine_state.json activo: {string.Join(", ", targets)}");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Sunshine] No se pudo iniciar mirror de sunshine_state.json: {ex.Message}");
            }
        }

        private void OnStateChanged(object sender, FileSystemEventArgs e) =>
            MirrorStateToBackup();

        private void StopStateMirror()
        {
            if (_statePollTimer is not null)
            {
                try { _statePollTimer.Dispose(); } catch { }
                _statePollTimer = null;
            }
            if (_stateWatcher is null) return;
            try
            {
                _stateWatcher.EnableRaisingEvents = false;
                _stateWatcher.Changed -= OnStateChanged;
                _stateWatcher.Created -= OnStateChanged;
                _stateWatcher.Renamed -= OnStateChanged;
                _stateWatcher.Dispose();
            }
            catch { }
            _stateWatcher = null;
        }

        /// <summary>
        /// Mirror sólo si el archivo activo es más reciente que el backup.
        /// Llamado por el timer de polling como safety net contra eventos
        /// perdidos del FileSystemWatcher.
        /// </summary>
        private void MirrorStateToBackupIfStale()
        {
            lock (_mirrorLock)
            {
                if (_retired) return;
                var targets = GetStatePathCandidates().ToList();
                if (targets.Count == 0) return;
                try
                {
                    var activePath = ActiveStatePath;
                    var activeUtc = ReadAsBoundUser(() => File.Exists(activePath) ? File.GetLastWriteTimeUtc(activePath) : DateTime.MinValue);
                    if (activeUtc == DateTime.MinValue) return;
                    if (targets.Any(target =>
                        !File.Exists(target) ||
                        activeUtc > File.GetLastWriteTimeUtc(target)))
                    {
                        MirrorStateToBackup(force: true);
                    }
                }
                catch { /* poll silencioso */ }
            }
        }

        private void MirrorStateToBackup(bool force = false)
        {
            var targets = GetStatePathCandidates().ToList();
            if (targets.Count == 0) return;

            lock (_mirrorLock)
            {
                if (_retired) return;
                try
                {
                    var activePath = ActiveStatePath;
                    var activeState = ReadAsBoundUser(() => ReadStateSnapshot(activePath));
                    if (!activeState.Exists) return;

                    if (!activeState.ValidJson)
                    {
                        Logger.Warning("[Sunshine] Mirror omitido: sunshine_state.json activo no es JSON valido.");
                        return;
                    }

                    var targetStates = targets.Select(ReadStateSnapshot).ToList();
                    // Sólo preservamos el backup cuando el activo NO tiene la clave
                    // named_devices (corrupto/sin inicializar). Si el activo trae la clave
                    // — aunque venga vacía como "" (Sunshine serializa así un array sin
                    // elementos vía Boost.PropertyTree) o como [] — refleja la voluntad
                    // del usuario y debe sobrescribir el backup.
                    if (!activeState.HasNamedDevicesKey && targetStates.Any(t => t.HasNamedDevicesKey))
                    {
                        Logger.Warning("[Sunshine] Mirror omitido: activo sin named_devices y backup con named_devices; backup preservado.");
                        return;
                    }

                    var now = DateTime.UtcNow;
                    if (!force && (now - _lastMirrorUtc).TotalMilliseconds < 250) return;

                    System.Threading.Thread.Sleep(50);

                    foreach (var target in targets)
                    {
                        Exception? lastErr = null;
                        for (int attempt = 0; attempt < 3; attempt++)
                        {
                            try
                            {
                                SecureFile.WriteAllText(target, activeState.Text!);
                                lastErr = null;
                                break;
                            }
                            catch (IOException ex)
                            {
                                lastErr = ex;
                                System.Threading.Thread.Sleep(100);
                            }
                        }

                        if (lastErr is not null)
                            Logger.Warning($"[Sunshine] Mirror de state.json bloqueado tras 3 intentos ({target}): {lastErr.Message}");
                    }

                    _lastMirrorUtc = now;
                }
                catch (IOException) { /* archivo en uso, proximo evento lo cogera */ }
                catch (Exception ex)
                {
                    Logger.Warning($"[Sunshine] Error copiando sunshine_state.json a backup: {ex.Message}");
                }
            }
        }
    }
}
