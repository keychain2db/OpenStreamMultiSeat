using System.Text.Json;
using OpenStreamMS.Core.Helpers;

try
{
    switch (args)
    {
        case ["verify", var root]:
            InstalledPayload.Verify(root);
            break;
        case ["snapshot", var root, var destination]:
            InstalledPayload.Snapshot(root, destination);
            break;
        case ["check-upgrade", var root, var inventory]:
            InstalledPayload.CheckUpgrade(root, inventory);
            break;
        case ["prepare-upgrade-root"]:
            Console.WriteLine(RecoverySecurity.EnsureInstallerRecoveryDirectory());
            break;
        case ["snapshot-upgrade", var root, var destination, var inventory]:
            InstalledPayload.Snapshot(root, destination, inventory);
            break;
        case ["restore-upgrade", var snapshot, var target]:
            InstalledPayload.Restore(snapshot, target, reconcileUpgrade: true);
            break;
        case ["save-installer-upgrade", var root, var inventory]:
            string pendingSnapshot = GetInstallerSnapshotPath();
            RecoverySecurity.RequireInstallerApplicationTree(root);
            InstalledPayload.Snapshot(root, pendingSnapshot, inventory);
            break;
        case ["recover-installer-upgrade", var target]:
            string source = GetInstallerSnapshotPath();
            if (!HasPendingSnapshot(source))
                break;
            RecoverySecurity.RequireAdminControlledTree(new DirectoryInfo(source));
            RecoverySecurity.RequireInstallerApplicationTree(target);
            InstalledPayload.Restore(source, target, reconcileUpgrade: true);
            break;
        case ["discard-installer-upgrade", var target]:
            string pending = GetInstallerSnapshotPath();
            if (!HasPendingSnapshot(pending))
                break;
            RecoverySecurity.RequireAdminControlledTree(new DirectoryInfo(pending));
            RecoverySecurity.RequireInstallerApplicationTree(target);
            InstalledPayload.RequireUpgradeTarget(pending, target);
            Directory.Delete(pending, recursive: true);
            break;
        case ["restore", var snapshot, var target]:
            InstalledPayload.Restore(snapshot, target);
            break;
        default:
            Console.Error.WriteLine("Expected a recovery command with its required arguments.");
            return 2;
    }
    return 0;
}

catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
    InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static string GetInstallerSnapshotPath() =>
    Path.Combine(RecoverySecurity.EnsureInstallerRecoveryDirectory(), "Pending");

static bool HasPendingSnapshot(string path)
{
    try
    {
        File.GetAttributes(path);
        return true;
    }
    catch (FileNotFoundException)
    {
        return false;
    }
    catch (DirectoryNotFoundException)
    {
        return false;
    }
}
