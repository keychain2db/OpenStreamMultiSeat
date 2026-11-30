using OpenStreamMS.Services;
using System.Security.Principal;

namespace OpenStreamMS.Core.Helpers;

/// <summary>Manage shutdown rights for owned dedicated accounts. A shared Users
/// group change is recorded before mutation; legacy files are not authorization.</summary>
internal static class ShutdownRight
{
    private const string Privilege = "SeShutdownPrivilege";
    internal const string Journal = "L$OpenStreamMS_ShutdownRightRollback";
    private const string RemovedUsers = "1:users-had-shutdown";
    private static readonly object Gate = new();
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly string LegacyPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OpenStreamMS", "shutdown-right-removed");

    public static void SetForUser(string username, bool allow)
    {
        lock (Gate)
        {
            var sid = IsolatedUserManager.RequireOwnedAccount(username);
            using var policy = LsaPolicy.Open();
            if (!allow)
            {
                if (!policy.Has(Admins, Privilege))
                    throw new InvalidOperationException("Administrators lack an explicit shutdown right; review local policy before restricting Users.");
                var record = LsaPrivateData.Read(Journal);
                if (record is not null && record != RemovedUsers)
                    throw new InvalidOperationException("Invalid shutdown-right rollback record.");
                if (policy.Has(Users, Privilege))
                {
                    if (record is null)
                    {
                        RequireNoLegacyJournal();
                        LsaPrivateData.Write(Journal, RemovedUsers);
                    }
                    else
                        throw new InvalidOperationException("The Users shutdown right was restored outside OpenStreamMS; review local policy.");
                    policy.Remove(Users, Privilege);
                }
                if (policy.Has(sid, Privilege)) policy.Remove(sid, Privilege);
                if (policy.Has(Users, Privilege) || policy.Has(sid, Privilege))
                    throw new InvalidOperationException("Could not restrict the owned account shutdown right.");
            }
            else if (!policy.Has(sid, Privilege)) policy.Add(sid, Privilege);
            Logger.Log($"[Security] Dedicated account '{username}' shutdown policy configured.");
        }
    }

    private static void RequireNoLegacyJournal()
    {
        try { _ = File.GetAttributes(LegacyPath); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new InvalidOperationException("Review the legacy shutdown-right marker before changing local policy.");
    }

    public static void Restore()
    {
        lock (Gate)
        {
            try
            {
                var record = LsaPrivateData.Read(Journal);
                if (record is null) return;
                if (record != RemovedUsers)
                    throw new InvalidOperationException("Invalid shutdown-right rollback record.");
                using var policy = LsaPolicy.Open();
                if (!policy.Has(Users, Privilege)) policy.Add(Users, Privilege);
                LsaPrivateData.Delete(Journal);
                Logger.Log("[Security] Restored the recorded Users shutdown right.");
            }
            catch (Exception ex)
            {
                Logger.Warning($"[Security] Shutdown-right rollback requires review: {ex.Message}");
            }
        }
    }
}
