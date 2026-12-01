using Microsoft.Win32;
using System.ComponentModel;
using System.ServiceProcess;

namespace OpenStreamMS.Core.Helpers
{
    /// <summary>
    /// Removes verified dedicated accounts and administratively controlled product data.
    /// Unbound paths and shared temporary files are never recursively purged.
    /// </summary>
    public static class DataPurge
    {
        public static int Run()
        {
            Console.WriteLine("[Purge] Borrando los datos de OpenStreamMS fuera de la carpeta de instalación...");

            // Preserve legacy rollback evidence and provider files until an administrator
            // has completed independent removal. The journal contents are never trusted.
            var programData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenStreamMS");
            try
            {
                if (HasRemoteIddRemovalEvidence())
                {
                    Console.WriteLine("[Purge] Experimental RemoteIdd removal must be reviewed before purging data.");
                    return 1;
                }
                ConfirmServiceStopped(requestStop: true);
                if (IsolatedUserManager.ListUnverifiedManagedAccounts().Count != 0)
                    throw new InvalidOperationException("Unverified osms- accounts exist; review them manually before purging data.");
                if (PathPresent(programData)) SecureFile.RequireAdminControlledPurgeTree(programData);
                ConfirmServiceStopped(requestStop: false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Purge] Preflight failed: {ex.Message}");
                return 1;
            }

            // Lo que los puestos cambian en el sistema se restaura antes de borrar los ficheros
            // de ProgramData donde se apunta (lo mismo hace --uninstall; repetirlo no hace nada).
            if (!Step("Restaurar ratones/teclados, bloqueo de consola y derecho de apagar", () =>
            {
                OpenStreamMS.Services.Seats.UsbCapture.RestoreAll();
                OpenStreamMS.Services.Seats.SeatDeviceAccess.RestoreAll();
                OpenStreamMS.Services.Seats.ConsoleLockGuard.Release();
                ShutdownRight.Restore();
                SingleSessionPerUser.RestoreSaved();
                OpenStreamMS.Services.Gamepad.SteamXboxFilter.RestoreSaved();
                RequireNoPendingPolicyRollback(programData);
            })) return 1;

            // Do not bypass the dedicated-account logon binding on uninstall. If
            // running outside LocalSystem, live sessions may require manual logoff.
            if (!Step("Eliminar usuarios osms- y sus perfiles", RemoveIsolatedUsers))
                return 1; // retain remaining data for manual recovery
            if (!Step($"Eliminar {programData}", () =>
                {
                    ConfirmServiceStopped(requestStop: false);
                    if (!PathPresent(programData)) return;
                    SecureFile.RequireAdminControlledPurgeTree(programData);
                    Directory.Delete(programData, recursive: true);
                })) return 1;
            if (!Step(@"Eliminar HKLM\SOFTWARE\OpenStreamMS", () =>
                Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\OpenStreamMS", throwOnMissingSubKey: false))) return 1;

            // Other users' profile trees and shared temporary directories are not
            // ownership boundaries. Leave them for explicit, user-scoped cleanup.
            Console.WriteLine("[Purge] Managed cleanup complete. Unbound profiles and shared temporary files were retained.");
            return 0;
        }

        internal static void ConfirmServiceStopped(bool requestStop)
        {
            using var service = new ServiceController("OpenStreamMS");
            try
            {
                if (requestStop && service.Status != ServiceControllerStatus.Stopped)
                {
                    if (service.Status != ServiceControllerStatus.StopPending)
                        service.Stop(stopDependentServices: false);
                    service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                }
                service.Refresh();
                if (service.Status != ServiceControllerStatus.Stopped)
                    throw new InvalidOperationException("OpenStreamMS service is not stopped; refusing data purge.");
            }
            catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1060 })
            {
                // ERROR_SERVICE_DOES_NOT_EXIST is the only accepted absent-service result.
            }
        }

        internal static void RequireNoPendingPolicyRollback(string programData)
        {
            // Never delete unreviewed legacy evidence, even an empty-looking file.
            foreach (var name in new[] { "shutdown-right-removed", "console-lock.json", "usb-capture.json", "device-access.json" })
                if (PathPresent(Path.Combine(programData, name)))
                    throw new InvalidOperationException("Legacy policy rollback evidence requires manual review before purge.");
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var single = machine.OpenSubKey(@"SOFTWARE\OpenStreamMS\SingleSessionPerUser");
            using var steam = machine.OpenSubKey(@"SOFTWARE\OpenStreamMS\SteamXboxFilter");
            if (single?.GetValue("Original") is not null || steam is { ValueCount: > 0 })
                throw new InvalidOperationException("Legacy registry rollback evidence requires manual review before purge.");
            foreach (var key in new[] { ShutdownRight.Journal, SingleSessionPerUser.Journal, DeviceRollbackJournal.UsbKey, DeviceRollbackJournal.AccessKey })
                if (LsaPrivateData.Read(key) is not null)
                    throw new InvalidOperationException("Protected policy rollback remains pending; retain all recovery evidence.");
            if (OpenStreamMS.Services.Gamepad.SteamXboxFilter.HasPendingRollback())
                throw new InvalidOperationException("Controller filter rollback remains pending.");
        }

        private static bool HasRemoteIddRemovalEvidence()
        {
            const string provider = OpenStreamMS.Services.Session.RdpWrapperManager.RemoteIddProviderClsid;
            var commonData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenStreamMS");
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (PathPresent(Path.Combine(commonData, "remoteidd-install.json")) ||
                PathPresent(Path.Combine(programFiles, "OpenStreamMS", "RemoteIdd"))) return true;
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var registration = machine.OpenSubKey(@"SOFTWARE\Classes\CLSID\" + provider);
            if (registration is not null) return true;
            using var stations = machine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations")
                ?? throw new InvalidOperationException("Cannot enumerate Windows listeners.");
            foreach (string name in stations.GetSubKeyNames())
            {
                using var station = stations.OpenSubKey(name)
                    ?? throw new InvalidOperationException("Cannot verify Windows listener.");
                if (Guid.TryParse(station.GetValue("LoadableProtocol_Object") as string, out var selected) && selected == Guid.Parse(provider))
                    return true;
            }
            return false;
        }

        private static bool PathPresent(string path)
        {
            // File.Exists silently treats inaccessible paths as absent. Only a
            // confirmed not-found result is sufficient for this destructive operation.
            try { _ = File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        static bool Step(string what, Action action)
        {
            try { action(); Console.WriteLine($"[Purge] {what}: OK"); return true; }
            catch (Exception ex) { Console.WriteLine($"[Purge] {what}: {ex.Message}"); return false; }
        }

        /// <summary>
        /// Only dedicated local accounts with a durable, matching ownership SID.
        /// </summary>
        static void RemoveIsolatedUsers()
        {
            if (IsolatedUserManager.ListUnverifiedManagedAccounts().Count != 0)
                throw new InvalidOperationException("Unverified osms- accounts exist; review them manually before purging data.");
            var usernames = IsolatedUserManager.ListManagedAccounts();

            bool cleanupFailed = false;
            foreach (var username in usernames)
            {
                try
                {
                    if (IsolatedUserManager.ResolveLocalAccountSid(username) is null) continue;
                    IsolatedUserManager.RemoveUser(username);
                    Console.WriteLine($"[Purge]   {username} eliminado");
                }
                catch (Exception ex)
                {
                    cleanupFailed = true;
                    Console.WriteLine($"[Purge]   {username}: {ex.Message}");
                }
            }
            if (cleanupFailed)
                throw new InvalidOperationException("Dedicated account cleanup incomplete; log off the affected accounts manually before retrying.");
        }

    }
}
