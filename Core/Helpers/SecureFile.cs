using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace OpenStreamMS.Core.Helpers
{
    /// <summary>
    /// Deja un fichero o carpeta legible solo por SYSTEM y Administradores. Por defecto, lo que
    /// el servicio escribe junto al exe (Program Files) o en ProgramData lo puede leer cualquier
    /// usuario, y ahí van contraseñas de usuarios de Windows, la clave que firma las cookies del
    /// panel y las credenciales de Sunshine. En este equipo hay otros usuarios: los de los puestos
    /// y las sesiones de streaming.
    /// </summary>
    public static class SecureFile
    {
        public static void RestrictToAdmins(string path)
        {
            // Solo el servicio: ejecutado a mano por un usuario normal, se quedaría sin acceso a
            // sus propios ficheros.
            using var identity = WindowsIdentity.GetCurrent();
            if (!identity.IsSystem) return;
            if (!File.Exists(path) && !Directory.Exists(path)) return;
            RejectReparsePoint(path);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

            if (File.Exists(path))
            {
                var fs = new FileSecurity();
                fs.SetOwner(system);
                fs.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                fs.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
                fs.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
                new FileInfo(path).SetAccessControl(fs);
            }
            else if (Directory.Exists(path))
            {
                const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                var ds = new DirectorySecurity();
                ds.SetOwner(system);
                ds.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                ds.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
                ds.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(path).SetAccessControl(ds);
            }
        }

        // El fichero nace con su DACL definitiva; nunca escribir secretos y protegerlos después.
        // El temporal es único, de creación exclusiva y vive en el mismo directorio del destino.
        public static void WriteAllText(string path, string text) => WriteAtomic(path, stream =>
        {
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
            writer.Write(text);
        });

        public static void Copy(string source, string destination) => WriteAtomic(destination, stream =>
        {
            RejectReparsePoint(source);
            using var input = File.OpenRead(source);
            input.CopyTo(stream);
        });

        private static void WriteAtomic(string path, Action<FileStream> write)
        {
            path = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(path)!;
            RejectReparsePoint(directory);
            if (File.Exists(path) || Directory.Exists(path)) RejectReparsePoint(path);
            var temp = Path.Combine(directory, $".osms-{Guid.NewGuid():N}.tmp");
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, AccessControlType.Allow));
            using var identity = WindowsIdentity.GetCurrent();
            if (!identity.IsSystem && identity.User is { } user)
                security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));

            bool created = false;
            try
            {
                using (var stream = new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.Write,
                           FileShare.None, 4096, FileOptions.None, security))
                {
                    created = true;
                    write(stream);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
                created = false;
            }
            finally
            {
                if (created) File.Delete(temp);
            }
        }

        private static void RejectReparsePoint(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Refusing to access a reparse point: {path}");
        }
    }
}
