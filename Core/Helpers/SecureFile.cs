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

        // For service-owned backup directories, create with the final DACL instead of
        // inheriting ProgramData permissions until the next service restart.
        internal static void EnsureAdminDirectory(string path)
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!identity.IsSystem)
            {
                Directory.CreateDirectory(path);
                return;
            }
            var directory = new DirectoryInfo(path);
            for (var parent = directory.Parent; parent is not null; parent = parent.Parent)
                RejectReparsePoint(parent.FullName);
            // A private child DACL alone is insufficient if an untrusted owner or a
            // DELETE_CHILD grant on its parent can replace the entire directory.
            RequireAdminControlledParent(directory.Parent!);
            if (directory.Exists)
            {
                RestrictToAdmins(path);
                return;
            }
            const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var security = new DirectorySecurity();
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            security.SetOwner(system);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            directory.Create(security);
            // If the name appeared during creation, do not assume the supplied DACL won.
            RestrictToAdmins(path);
        }

        private static void RequireAdminControlledParent(DirectoryInfo parent)
        {
            var security = parent.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            RequireInspectableDacl(security);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            bool Trusted(IdentityReference? sid) => sid is not null && (sid.Equals(system) || sid.Equals(admins));
            if (!Trusted(security.GetOwner(typeof(SecurityIdentifier))))
                throw new IOException("The pairing backup parent is not owned by SYSTEM or Administrators.");

            const FileSystemRights unsafeRights = FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership |
                FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow ||
                    rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) || Trusted(rule.IdentityReference)) continue;
                if ((rule.FileSystemRights & unsafeRights) != 0)
                    throw new IOException("The pairing backup parent grants unsafe directory rights to an untrusted principal.");
            }
        }

        // GetAccessRules only exposes conventional access rules. A null DACL
        // grants full access and a conditional/unknown ACE cannot be proven safe
        // by inspecting that projection. Reject both before evaluating rights.
        internal static void RequireInspectableDacl(FileSystemSecurity security)
        {
            var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
            if (!descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) || descriptor.DiscretionaryAcl is not { } dacl)
                throw new IOException("Refusing an absent or null discretionary ACL.");
            foreach (GenericAce ace in dacl)
                if (ace is not CommonAce common || common.IsCallback ||
                    common.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                    throw new IOException("Refusing an ACL containing an unsupported access-control entry.");
        }

        // A privileged purge may only traverse a tree whose names and ACLs are
        // controlled by trusted administrators. Do not "repair" an untrusted
        // existing tree, follow reparse points or change file attributes.
        internal static void RequireAdminControlledPurgeTree(string path)
        {
            var root = new DirectoryInfo(Path.GetFullPath(path));
            for (var parent = root.Parent; parent is not null; parent = parent.Parent)
            {
                RejectReparsePoint(parent.FullName);
                RequireAdminControlledParent(parent);
            }
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            bool Trusted(IdentityReference? sid) => sid is not null && (sid.Equals(system) || sid.Equals(admins));
            const FileSystemRights allowed = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;
            var pending = new Stack<FileSystemInfo>();
            pending.Push(root);
            while (pending.TryPop(out var item))
            {
                RejectReparsePoint(item.FullName);
                var security = item is DirectoryInfo directory
                    ? (FileSystemSecurity)directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
                    : ((FileInfo)item).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                RequireInspectableDacl(security);
                if (!Trusted(security.GetOwner(typeof(SecurityIdentifier))) ||
                    security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(rule =>
                        rule.AccessControlType == AccessControlType.Allow && !Trusted(rule.IdentityReference) &&
                        !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) &&
                        (rule.FileSystemRights & ~allowed) != 0))
                    throw new IOException($"Refusing to purge a tree with untrusted ownership or write access: {item.FullName}");
                if (item is DirectoryInfo children)
                    foreach (var child in children.EnumerateFileSystemInfos()) pending.Push(child);
            }
        }

        // El fichero nace con su DACL definitiva; nunca escribir secretos y protegerlos después.
        // El temporal es único, de creación exclusiva y vive en el mismo directorio del destino.
        public static void WriteAllText(string path, string text) => WriteAtomic(path, stream =>
        {
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
            writer.Write(text);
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
