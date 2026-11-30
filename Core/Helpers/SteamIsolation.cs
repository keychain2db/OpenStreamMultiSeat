using Microsoft.Win32;
using OpenStreamMS.Services;
using System.Security.Principal;

namespace OpenStreamMS.Core.Helpers;

/// <summary>
/// Steam solo se aísla si pasa por <c>steam\osms-steam.exe</c>, que le inyecta
/// osms-steamhook.dll (sin el gancho, el steam.exe de una sesión aislada encuentra el Steam de
/// la consola, le pasa la orden y se cierra). Al arrancar una sesión aislada se dejan en su
/// perfil las dos entradas que la llevan por ahí desde el primer momento:
///   - el protocolo steam:// en el HKCU del usuario aislado, y
///   - "Steam (aislado)" en su escritorio y su menú Inicio.
/// El acceso directo común de Steam (menú Inicio de todos los usuarios) no se toca: abierto
/// desde ahí en una sesión aislada sigue sin gancho.
/// </summary>
internal static class SteamIsolation
{
    private const string ShortcutName = "Steam (aislado).lnk";

    private static string Launcher => Path.Combine(AppContext.BaseDirectory, "steam", "osms-steam.exe");

    /// <summary>
    /// Abre (o cierra) Steam Big Picture en una sesión de Windows, como su usuario y por
    /// <c>osms-steam.exe</c> si está instalado. Cerrar solo hace algo si ya hay un steam.exe en esa
    /// sesión: <c>steam://close/bigpicture</c> arrancaría Steam si no lo está.
    /// </summary>
    /// <returns>false si no se lanzó nada (cerrar sin Steam abierto).</returns>
    public static bool OpenOrCloseBigPicture(uint rdpSessionId, bool open)
    {
        if (!open && !System.Diagnostics.Process.GetProcessesByName("steam").Any(p => p.SessionId == rdpSessionId))
            return false;
        string url = open ? "steam://open/bigpicture" : "steam://close/bigpicture";
        var launcher = new ProcessInSession();
        if (File.Exists(Launcher))
            launcher.LaunchInSession(rdpSessionId, Launcher, url, visible: true);
        else
            launcher.LaunchInSession(rdpSessionId, Path.Combine(Environment.SystemDirectory, "rundll32.exe"),
                                     $"url.dll,FileProtocolHandler {url}", visible: true);
        return true;
    }

    public static void PrepareSession(RdpSessionCreator.RdpLogonBinding binding, string username, Guid sessionId)
    {
        if (!File.Exists(Launcher)) return;
        try
        {
            var ownedSid = IsolatedUserManager.RequireOwnedAccount(username);
            if (!ownedSid.Equals(binding.AccountSid))
                throw new InvalidOperationException("The Steam profile belongs to another logon.");
            // COM and user-controlled shortcut paths must never execute in the service.
            // Launch the same installed executable with the actual verified user token.
            var exe = Path.Combine(AppContext.BaseDirectory, "OpenStreamMS.exe");
            var process = new ProcessInSession();
            process.LaunchInSession(binding.SessionId, exe, "--prepare-steam-profile", waitForExit: true,
                waitTimeoutMs: 15000, expectedAccountSid: binding.AccountSid, expectedLogonId: binding.LogonId);
            if (process.ExitCode != 0)
                Logger.Warning("[SteamIsolation] User-profile helper failed or did not complete.", sessionId);
        }
        catch (Exception ex) { Logger.Warning($"[SteamIsolation] User-profile helper failed: {ex.Message}", sessionId); }
    }

    // Invoked only in the user process. No privileged service API is used here.
    internal static int PrepareCurrentUserProfile()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        if (identity.IsSystem || process.SessionId == 0 || identity.User is not { } sid) return 1;
        if (!File.Exists(Launcher) || SteamExe() is not { } steamExe) return 0;
        try
        {
            RegisterProtocol(sid.Value);
            var places = new List<string>();
            if (Environment.GetEnvironmentVariable("USERPROFILE") is { } profile && Path.IsPathFullyQualified(profile))
                places.Add(Path.Combine(profile, "Desktop"));
            if (Environment.GetEnvironmentVariable("APPDATA") is { } appData && Path.IsPathFullyQualified(appData))
                places.Add(Path.Combine(appData, @"Microsoft\Windows\Start Menu\Programs"));
            foreach (var dir in places)
            {
                Directory.CreateDirectory(dir);
                CreateShortcut(Path.Combine(dir, ShortcutName), steamExe);
            }
            return 0;
        }
        catch { return 1; }
    }

    /// <summary>steam:// del usuario (HKU\&lt;SID&gt;; su hive está cargado mientras tiene sesión).</summary>
    private static void RegisterProtocol(string sid)
    {
        using var hive = Registry.Users.OpenSubKey(sid, writable: true)
            ?? throw new InvalidOperationException("el registro del usuario no está cargado");
        using (var k = hive.CreateSubKey(@"Software\Classes\steam"))
        {
            k.SetValue("", "URL:steam protocol");
            k.SetValue("URL Protocol", "");
        }
        using (var k = hive.CreateSubKey(@"Software\Classes\steam\Shell\Open\Command"))
            k.SetValue("", $"\"{Launcher}\" -- \"%1\"");   // mismo formato que RegisterSteamProtocol del lanzador
    }

    private static void CreateShortcut(string path, string steamExe)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("WScript.Shell no disponible");
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic link = shell.CreateShortcut(path);
            link.TargetPath = Launcher;
            link.WorkingDirectory = Path.GetDirectoryName(Launcher);
            link.IconLocation = $"{steamExe},0";
            link.Description = "Steam aislado de las demás sesiones (OpenStreamMS)";
            link.Save();
        }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }

    private static string? SteamExe()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam")
                     ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam");
        var exe = key?.GetValue("InstallPath") is string dir ? Path.Combine(dir, "steam.exe") : null;
        return exe is not null && File.Exists(exe) ? exe : null;
    }
}
