using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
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
            string uninstallRegistration = ReadUninstallRegistration();
            if (File.Exists(Path.Combine(root, "installer-files.json")))
                InstalledPayload.Snapshot(root, pendingSnapshot, inventory, uninstallRegistration);
            else
                InstalledPayload.SnapshotLegacy(root, pendingSnapshot, inventory, uninstallRegistration);
            break;
        case ["recover-installer-upgrade", var target]:
            string source = GetInstallerSnapshotPath();
            if (!HasPendingSnapshot(source))
                break;
            RecoverySecurity.RequireAdminControlledTree(new DirectoryInfo(source));
            RecoverySecurity.RequireInstallerApplicationTree(target);
            try
            {
                InstalledPayload.VerifyUpgradePayload(source, target);
            }
            catch (IOException)
            {
                InstalledPayload.RequireUnchangedUninstallerFiles(source, target, ReadUninstallRegistration());
                InstalledPayload.Restore(source, target, reconcileUpgrade: true);
            }
            InstalledPayload.RetireUpgradeSnapshot(source, target);
            break;
        case ["discard-installer-upgrade", var target]:
            string pending = GetInstallerSnapshotPath();
            if (!HasPendingSnapshot(pending))
                break;
            RecoverySecurity.RequireAdminControlledTree(new DirectoryInfo(pending));
            RecoverySecurity.RequireInstallerApplicationTree(target);
            InstalledPayload.RetireUpgradeSnapshot(pending, target);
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

static string ReadUninstallRegistration()
{
    const string path = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{F2A1B3C4-D5E6-7890-ABCD-EF1234567891}_is1";
    using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
    using var key = machine.OpenSubKey(path);
    if (key is null || key.SubKeyCount != 0)
        throw new IOException("Could not read the original OpenStreamMS uninstall registration.");

    using var hasher = SHA256.Create();
    using var stream = new CryptoStream(Stream.Null, hasher, CryptoStreamMode.Write);
    using var writer = new BinaryWriter(stream);
    foreach (string name in key.GetValueNames().Order(StringComparer.OrdinalIgnoreCase))
    {
        writer.Write(name);
        writer.Write((int)key.GetValueKind(name));
        switch (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames))
        {
            case string text:
                writer.Write(text);
                break;
            case string[] texts:
                writer.Write(texts.Length);
                foreach (string item in texts) writer.Write(item);
                break;
            case int number:
                writer.Write(number);
                break;
            case long number:
                writer.Write(number);
                break;
            case byte[] data:
                writer.Write(data.Length);
                writer.Write(data);
                break;
            default:
                throw new IOException("Unsupported OpenStreamMS uninstall registry value.");
        }
    }
    writer.Flush();
    stream.FlushFinalBlock();
    return Convert.ToHexString(hasher.Hash!);
}
