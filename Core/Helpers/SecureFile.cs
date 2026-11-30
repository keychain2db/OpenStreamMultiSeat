using System.Security.AccessControl;
using System.Security.Principal;
using OpenStreamMS.Services;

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
            if (!WindowsIdentity.GetCurrent().IsSystem) return;
            try
            {
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

                if (File.Exists(path))
                {
                    var fs = new FileSecurity();
                    fs.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    fs.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
                    fs.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
                    new FileInfo(path).SetAccessControl(fs);
                }
                else if (Directory.Exists(path))
                {
                    const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                    var ds = new DirectorySecurity();
                    ds.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    ds.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
                    ds.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
                    new DirectoryInfo(path).SetAccessControl(ds);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Security] No se pudieron restringir los permisos de '{path}': {ex.Message}");
            }
        }
        // Upgrade snapshots contain executable bytes used by a privileged rollback path.
        // Keep their directory inaccessible to ordinary users and refuse unsafe ancestors.
        internal static string EnsureInstallerRecoveryDirectory()
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!identity.IsSystem && !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("Upgrade recovery requires an elevated administrator.");
            var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!Path.IsPathFullyQualified(common))
                throw new IOException("Windows ProgramData is unavailable.");
            var root = new DirectoryInfo(Path.Combine(common, "OpenStreamMS"));
            var owner = identity.IsSystem ? WellKnownSidType.LocalSystemSid : WellKnownSidType.BuiltinAdministratorsSid;
            EnsureProtectedProgramData(root, owner);

            var recovery = new DirectoryInfo(Path.Combine(root.FullName, "UpgradeRecovery"));
            if (!recovery.Exists)
                recovery.Create(CreateAdminDirectorySecurity(owner));
            RejectReparsePoint(recovery.FullName);
            RequireAdminControlledParent(recovery, DirectoryContentModificationRights, includeInheritedGrantsToChildren: true);
            return recovery.FullName;
        }

        private static string EnsureProtectedProgramData(DirectoryInfo root, WellKnownSidType owner)
        {
            if (!Path.IsPathFullyQualified(root.FullName) || root.Parent is not { Parent: not null } common)
                throw new IOException("Windows ProgramData is unavailable.");
            for (var parent = root.Parent; parent is not null; parent = parent.Parent)
            {
                RejectReparsePoint(parent.FullName);
                if (parent.FullName.Equals(common.FullName, StringComparison.OrdinalIgnoreCase))
                    RequireAdminControlledParent(parent, DirectoryReplacementRights);
                else if (parent.Parent is null)
                    RequireAdminControlledParent(parent, DirectoryReplacementRights & ~FileSystemRights.Delete,
                        allowWindowsServicingOwner: true);
                else
                    RequireAdminControlledParent(parent);
            }
            if (!root.Exists)
                root.Create(CreateAdminDirectorySecurity(owner));
            RejectReparsePoint(root.FullName);
            // A name race must not let the installer adopt a directory writable by another user.
            RequireAdminControlledParent(root, DirectoryContentModificationRights);
            return root.FullName;
        }

        private static DirectorySecurity CreateAdminDirectorySecurity(WellKnownSidType owner)
        {
            const InheritanceFlags all = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var security = new DirectorySecurity();
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            security.SetOwner(new SecurityIdentifier(owner, null));
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, all, PropagationFlags.None, AccessControlType.Allow));
            return security;
        }

        private const FileSystemRights DirectoryReplacementRights = FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        private const FileSystemRights DirectoryModificationRights = DirectoryReplacementRights |
            FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes;
        private const FileSystemRights DirectoryContentModificationRights = DirectoryModificationRights |
            FileSystemRights.WriteData | FileSystemRights.AppendData;

        private static void RequireAdminControlledParent(DirectoryInfo parent,
            FileSystemRights unsafeRights = DirectoryModificationRights, bool allowWindowsServicingOwner = false,
            bool includeInheritedGrantsToChildren = false)
        {
            var security = parent.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            RequireInspectableDacl(security);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            bool Trusted(IdentityReference? sid) => sid is not null && (sid.Equals(system) || sid.Equals(admins));
            var owner = security.GetOwner(typeof(SecurityIdentifier));
            var servicingOwner = allowWindowsServicingOwner
                ? new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464")
                : null;
            if (!Trusted(owner) && (servicingOwner is null || !servicingOwner.Equals(owner)))
                throw new IOException("The protected directory is not owned by SYSTEM or Administrators: " + parent.FullName);

            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow || Trusted(rule.IdentityReference) ||
                    (!includeInheritedGrantsToChildren && rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly))) continue;
                if ((rule.FileSystemRights & unsafeRights) != 0)
                    throw new IOException("The protected directory grants unsafe rights to an untrusted principal: " + parent.FullName);
            }
        }

        private static void RequireInspectableDacl(FileSystemSecurity security)
        {
            var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
            if (!descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) || descriptor.DiscretionaryAcl is not { } dacl)
                throw new IOException("Refusing an absent or null discretionary ACL.");
            foreach (GenericAce ace in dacl)
                if (ace is not CommonAce common || common.IsCallback ||
                    common.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                    throw new IOException("Refusing an ACL containing an unsupported access-control entry.");
        }

        private static void RejectReparsePoint(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Refusing to access a reparse point: {path}");
        }
    }
}
