using Microsoft.Win32;
using OpenStreamMS.Services;

namespace OpenStreamMS.Core.Helpers;

/// <summary>
/// Directivas del usuario aislado (osms-*) de una sesión. Si la usa un puesto exclusivo, no
/// puede apagar ni reiniciar el equipo: NoClose quita Apagar, Reiniciar, Suspender e Hibernar
/// del menú Inicio, de Ctrl+Alt+Supr y del diálogo de Alt+F4 (el derecho de apagar lo quita
/// <see cref="ShutdownRight"/>). Una sesión remota o un puesto no exclusivo los conserva. Es una
/// directiva de usuario, así que no afecta a la consola ni a otros usuarios. Se escribe en cada
/// arranque (el hive del usuario solo está cargado mientras tiene sesión).
/// </summary>
internal static class IsolatedSessionPolicy
{
    private const string ExplorerPolicies = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    public static void Apply(string username, RdpSessionCreator.RdpLogonBinding binding, Guid sessionId, bool canShutdown)
    {
        try
        {
            var sid = IsolatedUserManager.RequireOwnedAccount(username);
            if (!sid.Equals(binding.AccountSid))
                throw new InvalidOperationException("The owned account does not match the retained logon.");
            ProcessInSession.RunAsBoundSessionUser(binding, _ =>
            {
                using var hive = Registry.Users.OpenSubKey(sid.Value, writable: true)
                    ?? throw new InvalidOperationException("The owned user hive is not loaded.");
                using var key = hive.CreateSubKey(ExplorerPolicies, writable: true)
                    ?? throw new InvalidOperationException("Cannot open the user policy key.");
                if (canShutdown) key.DeleteValue("NoClose", throwOnMissingValue: false);
                else key.SetValue("NoClose", 1, RegistryValueKind.DWord);
                return true;
            });
            Logger.Log($"[IsolatedUser] '{username}': apagar y reiniciar {(canShutdown ? "disponibles" : "quitados del menú (puesto exclusivo)")}.", sessionId);
        }
        catch (Exception ex)
        {
            Logger.Warning($"[IsolatedUser] No se pudo quitar apagar/reiniciar a '{username}': {ex.Message}", sessionId);
        }
    }
}
