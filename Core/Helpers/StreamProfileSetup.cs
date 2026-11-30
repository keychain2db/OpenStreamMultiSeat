using OpenStreamMS.Services;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.Text;

namespace OpenStreamMS.Core.Helpers;

/// <summary>
/// Configura un perfil de AppData independiente para la sesión de stream,
/// permitiendo que las mismas apps (Steam, Chrome, etc.) corran en paralelo
/// en la sesión local y en la sesión de stream sin conflictos de lock files.
/// </summary>
internal static class StreamProfileSetup
{
    internal static readonly string[] ManagedEnvironmentKeys =
    {
        "USERPROFILE",
        "HOME",
        "HOMEDRIVE",
        "HOMEPATH",
        "LOCALAPPDATA",
        "APPDATA",
        "LOCALAPPDATALOW",
        "TEMP",
        "TMP",
        "XDG_DATA_HOME",
        "XDG_CONFIG_HOME",
        "XDG_CACHE_HOME",
        "XDG_STATE_HOME",
        "OPENSTREAMMS_STREAM_PROFILE",
        "OPENSTREAMMS_STREAM_PROFILE_ROOT",
    };

    // Unicode a la fuerza: sin CharSet, .NET enlaza WTSEnumerateProcessesA y pProcessName llega
    // en ANSI; leído con PtrToStringUni no coincide con ningún nombre (Explorer nunca se cerraba).
    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool WTSEnumerateProcesses(
        IntPtr hServer, int Reserved, int Version,
        out IntPtr ppProcessInfo, out int pCount);

    [DllImport("wtsapi32.dll")]
    static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateProcess(SafeProcessHandle hProcess, uint uExitCode);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WTS_PROCESS_INFO
    {
        public int    SessionId;
        public int    ProcessId;
        public IntPtr pProcessName;
        public IntPtr pUserSid;
    }

    const uint PROCESS_TERMINATE = 0x0001, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, SYNCHRONIZE = 0x00100000;

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Lee el entorno base de la sesión, crea un perfil aislado para stream
    /// y devuelve el diccionario de overrides listo para pasarlo a LaunchInSession.
    /// </summary>
    internal static Dictionary<string, string> BuildOverrides(RdpSessionCreator.RdpLogonBinding binding) =>
        ProcessInSession.RunAsBoundSessionUser(binding, BuildOverridesForUser);

    private static Dictionary<string, string> BuildOverridesForUser(Dictionary<string, string> sessionVars)
    {

        var localAppData = sessionVars.GetValueOrDefault("LOCALAPPDATA", "");
        var appData      = sessionVars.GetValueOrDefault("APPDATA",      "");

        if (string.IsNullOrEmpty(localAppData) || string.IsNullOrEmpty(appData))
            throw new InvalidOperationException(
                "[StreamProfile] No se pudieron leer las rutas de perfil de la sesión.");

        var userProfile    = ResolveUserProfile(sessionVars, localAppData);
        if (!Path.IsPathFullyQualified(userProfile))
            throw new InvalidOperationException("The bound user profile path must be absolute.");
        var streamProfile  = Path.Combine(userProfile, "_OpenStreamMS_Stream");
        var streamLocal    = Path.Combine(streamProfile, "AppData", "Local");
        var streamRoaming  = Path.Combine(streamProfile, "AppData", "Roaming");
        var streamLocalLow = Path.Combine(streamProfile, "AppData", "LocalLow");
        var streamTemp     = Path.Combine(streamLocal, "Temp");
        var xdgRoot        = Path.Combine(streamLocal, "Xdg");

        Directory.CreateDirectory(streamProfile);
        Directory.CreateDirectory(streamLocal);
        Directory.CreateDirectory(streamRoaming);
        Directory.CreateDirectory(streamLocalLow);
        Directory.CreateDirectory(streamTemp);
        Directory.CreateDirectory(Path.Combine(xdgRoot, "data"));
        Directory.CreateDirectory(Path.Combine(xdgRoot, "config"));
        Directory.CreateDirectory(Path.Combine(xdgRoot, "cache"));
        Directory.CreateDirectory(Path.Combine(xdgRoot, "state"));

        foreach (var knownFolder in new[]
        {
            "Desktop",
            "Documents",
            "Downloads",
            "Music",
            "Pictures",
            "Saved Games",
            "Videos",
        })
        {
            Directory.CreateDirectory(Path.Combine(streamProfile, knownFolder));
        }

        var (homeDrive, homePath) = SplitHomePath(streamProfile);

        Logger.Log($"[StreamProfile] Sandbox de perfil independiente: {streamProfile}");
        Logger.Log($"[StreamProfile] AppData aislado: local={streamLocal}; roaming={streamRoaming}");

        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["USERPROFILE"] = streamProfile,
            ["HOME"] = streamProfile,
            ["LOCALAPPDATA"] = streamLocal,
            ["APPDATA"] = streamRoaming,
            ["LOCALAPPDATALOW"] = streamLocalLow,
            ["TEMP"] = streamTemp,
            ["TMP"] = streamTemp,
            ["XDG_DATA_HOME"] = Path.Combine(xdgRoot, "data"),
            ["XDG_CONFIG_HOME"] = Path.Combine(xdgRoot, "config"),
            ["XDG_CACHE_HOME"] = Path.Combine(xdgRoot, "cache"),
            ["XDG_STATE_HOME"] = Path.Combine(xdgRoot, "state"),
            ["OPENSTREAMMS_STREAM_PROFILE"] = "1",
            ["OPENSTREAMMS_STREAM_PROFILE_ROOT"] = streamProfile,
        };

        if (!string.IsNullOrWhiteSpace(homeDrive))
            overrides["HOMEDRIVE"] = homeDrive;
        if (!string.IsNullOrWhiteSpace(homePath))
            overrides["HOMEPATH"] = homePath;

        return overrides;
    }

    /// <summary>
    /// Mata Explorer en la sesión y lo relanza con el entorno redirigido,
    /// para que todas las apps que el usuario abra desde la sesión hereden el perfil de stream.
    /// </summary>
    internal static void RestartExplorer(RdpSessionCreator.RdpLogonBinding binding, Dictionary<string, string> overrides)
    {
        RdpSessionCreator.RequireBoundLogon(binding, binding.SessionId);
        var explorerPath = Path.Combine(Path.GetDirectoryName(Environment.SystemDirectory)!, "explorer.exe");
        if (!WTSEnumerateProcesses(IntPtr.Zero, 0, 1, out IntPtr pProcs, out int count))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            int size = Marshal.SizeOf<WTS_PROCESS_INFO>();
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WTS_PROCESS_INFO>(pProcs + i * size);
                if (info.SessionId != (int)binding.SessionId || info.ProcessId <= 0 || info.pUserSid == IntPtr.Zero ||
                    !binding.AccountSid.Equals(new SecurityIdentifier(info.pUserSid)) ||
                    !string.Equals(Marshal.PtrToStringUni(info.pProcessName), "explorer.exe", StringComparison.OrdinalIgnoreCase))
                    continue;
                // WTS enumeration is only discovery. Verify the actual retained process
                // handle before termination and wait on that handle, never on a recycled PID.
                var raw = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, false, info.ProcessId);
                if (raw == IntPtr.Zero)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 87) continue; // the process has exited
                    throw new System.ComponentModel.Win32Exception(error);
                }
                using var process = new SafeProcessHandle(raw, ownsHandle: true);
                if (!OpenProcessToken(process, 0x0008 /* TOKEN_QUERY */, out var token))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (WaitForSingleObject(process, 0) == 0) continue;
                    throw new System.ComponentModel.Win32Exception(error);
                }
                using (token)
                    if (!ProcessInSession.MatchesBoundToken(token, binding)) continue;
                var image = new StringBuilder(32768);
                uint length = (uint)image.Capacity;
                if (!QueryFullProcessImageNameW(process, 0, image, ref length))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (WaitForSingleObject(process, 0) == 0) continue;
                    throw new System.ComponentModel.Win32Exception(error);
                }
                if (!string.Equals(image.ToString(), explorerPath, StringComparison.OrdinalIgnoreCase)) continue;
                RdpSessionCreator.RequireBoundLogon(binding, binding.SessionId);
                if (!TerminateProcess(process, 1) && WaitForSingleObject(process, 0) != 0)
                    throw new InvalidOperationException("Could not stop the bound Explorer process.");
                if (WaitForSingleObject(process, 3000) != 0)
                    throw new InvalidOperationException("The bound Explorer process did not exit; refusing a second shell launch.");
            }
        }
        finally { WTSFreeMemory(pProcs); }

        RdpSessionCreator.RequireBoundLogon(binding, binding.SessionId);
        new ProcessInSession().LaunchInSession(binding.SessionId, explorerPath, arguments: null, envOverrides: overrides,
            expectedAccountSid: binding.AccountSid, expectedLogonId: binding.LogonId);
        Logger.Log($"[StreamProfile] Explorer restarted in the retained Windows logon {binding.SessionId}.");
    }

    static string ResolveUserProfile(Dictionary<string, string> sessionVars, string localAppData)
    {
        if (sessionVars.TryGetValue("USERPROFILE", out var userProfile) &&
            !string.IsNullOrWhiteSpace(userProfile))
            return userProfile;

        var appDataDir = Directory.GetParent(localAppData);
        var profileDir = appDataDir?.Parent;
        return profileDir?.FullName ?? localAppData;
    }

    static (string Drive, string PathPart) SplitHomePath(string profilePath)
    {
        var root = Path.GetPathRoot(profilePath);
        if (string.IsNullOrWhiteSpace(root))
            return ("", profilePath);

        var drive = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var relative = Path.GetRelativePath(root, profilePath);
        var homePath = relative == "."
            ? Path.DirectorySeparatorChar.ToString()
            : Path.DirectorySeparatorChar + relative;

        return (drive, homePath);
    }
}
