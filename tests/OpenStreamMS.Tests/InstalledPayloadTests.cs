using System.Security.Cryptography;
using System.Text.Json;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class InstalledPayloadTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("osms-payload-").FullName;
    private string Root => Directory.CreateDirectory(Path.Combine(_work, "app")).FullName;
    private const string Executable = "OpenStreamMS.exe";
    private const string Assembly = "OpenStreamMS.dll";

    [Fact]
    public void UpgradeAcceptsNewFilesAndRefusesCollisionsWithUntrackedFiles()
    {
        WriteInventory(Executable, Assembly);
        string incoming = Path.Combine(_work, "incoming.json");
        WriteManifest(incoming, [Executable, Assembly, "assets/new.dll"]);
        InstalledPayload.CheckUpgrade(Root, incoming);

        string assets = Directory.CreateDirectory(Path.Combine(Root, "assets")).FullName;
        string untracked = Path.Combine(assets, "new.dll");
        File.WriteAllText(untracked, "leave intact");
        Assert.Contains("untracked file", Assert.Throws<IOException>(() =>
            InstalledPayload.CheckUpgrade(Root, incoming)).Message);
        string snapshot = Path.Combine(_work, "snapshot");
        Assert.Throws<IOException>(() => InstalledPayload.Snapshot(Root, snapshot, incoming));
        Assert.False(Directory.Exists(snapshot));
        Assert.Equal("leave intact", File.ReadAllText(untracked));
    }

    [Fact]
    public void UpgradeRefusesAFileInPlaceOfAnIncomingDirectory()
    {
        WriteInventory(Executable, Assembly);
        string incoming = Path.Combine(_work, "incoming.json");
        WriteManifest(incoming, [Executable, Assembly, "assets/new.dll"]);
        File.WriteAllText(Path.Combine(Root, "assets"), "leave intact");
        Assert.Throws<IOException>(() => InstalledPayload.CheckUpgrade(Root, incoming));
    }

    [Fact]
    public void UpgradeRejectsTraversalPathsInIncomingInventory()
    {
        WriteInventory(Executable, Assembly);
        string incoming = Path.Combine(_work, "incoming.json");
        WriteManifest(incoming, [Executable, Assembly, "../outside.dll"]);

        Assert.Throws<IOException>(() => InstalledPayload.CheckUpgrade(Root, incoming));
    }

    [Fact]
    public void UpgradeRestoreRemovesOnlyVerifiedNewFilesAndCanBeRetried()
    {
        WriteInventory(Executable, Assembly);
        string manifest = Path.Combine(_work, "incoming.json");
        WriteManifest(manifest, [Executable, Assembly, "assets/new.dll", "assets/never-copied.dll"]);
        string snapshot = Path.Combine(_work, "snapshot");
        InstalledPayload.Snapshot(Root, snapshot, manifest);
        File.Delete(manifest);
        string assets = Directory.CreateDirectory(Path.Combine(Root, "assets")).FullName;
        string added = Path.Combine(assets, "new.dll");
        File.WriteAllBytes(added, [1, 2, 3]);
        string other = Path.Combine(assets, "user.txt");
        File.WriteAllText(other, "retain");
        File.WriteAllText(Path.Combine(Root, Assembly), "replaced");

        InstalledPayload.Restore(snapshot, Root, reconcileUpgrade: true);
        InstalledPayload.Restore(snapshot, Root, reconcileUpgrade: true);
        Assert.False(File.Exists(added));
        Assert.Equal("retain", File.ReadAllText(other));
        InstalledPayload.Verify(Root);
    }

    [Fact]
    public void UpgradeRestoreRefusesUnexpectedNewBytesBeforeModifyingFiles()
    {
        WriteInventory(Executable, Assembly);
        string manifest = Path.Combine(_work, "incoming.json");
        WriteManifest(manifest, [Executable, Assembly, "new.dll"]);
        string snapshot = Path.Combine(_work, "snapshot");
        InstalledPayload.Snapshot(Root, snapshot, manifest);
        string added = Path.Combine(Root, "new.dll");
        string assembly = Path.Combine(Root, Assembly);
        File.WriteAllText(added, "unknown");
        File.WriteAllText(assembly, "replaced");

        Assert.Throws<IOException>(() => InstalledPayload.Restore(snapshot, Root, reconcileUpgrade: true));
        Assert.Equal("unknown", File.ReadAllText(added));
        Assert.Equal("replaced", File.ReadAllText(assembly));
    }

    [Fact]
    public void UpgradeSnapshotCannotBeRestoredToAnotherApplicationDirectory()
    {
        WriteInventory(Executable, Assembly);
        string manifest = Path.Combine(Root, "installer-files.json");
        string snapshot = Path.Combine(_work, "snapshot");
        InstalledPayload.Snapshot(Root, snapshot, manifest);
        string other = Directory.CreateDirectory(Path.Combine(_work, "other")).FullName;
        Assert.Throws<IOException>(() => InstalledPayload.Restore(snapshot, other, reconcileUpgrade: true));
        Assert.Empty(Directory.EnumerateFileSystemEntries(other));
    }

    [Fact]
    public void UpgradeSnapshotCanOnlyBeRetiredForItsRecordedApplicationDirectory()
    {
        WriteInventory(Executable, Assembly);
        string snapshot = Path.Combine(_work, "snapshot");
        InstalledPayload.Snapshot(Root, snapshot, Path.Combine(Root, "installer-files.json"));

        InstalledPayload.RequireUpgradeTarget(snapshot, Root);
        string other = Directory.CreateDirectory(Path.Combine(_work, "other")).FullName;
        Assert.Throws<IOException>(() => InstalledPayload.RequireUpgradeTarget(snapshot, other));
    }

    [Fact]
    public void UpgradeRollbackRequiresUnchangedUninstallerFilesAndRegistration()
    {
        WriteInventory(Executable, Assembly);
        string uninstallLog = Path.Combine(Root, "unins000.dat");
        string uninstaller = Path.Combine(Root, "unins000.exe");
        File.WriteAllText(uninstallLog, "original uninstall log");
        File.WriteAllText(uninstaller, "original uninstaller");
        string snapshot = Path.Combine(_work, "snapshot");
        string registration = "registry-state-before-upgrade";
        InstalledPayload.Snapshot(Root, snapshot, Path.Combine(Root, "installer-files.json"), registration);

        InstalledPayload.RequireUnchangedUninstallerFiles(snapshot, Root, registration);
        Assert.Throws<IOException>(() =>
            InstalledPayload.RequireUnchangedUninstallerFiles(snapshot, Root, "changed-registry-state"));

        File.WriteAllText(uninstallLog, "replaced uninstall log");
        Assert.Throws<IOException>(() => InstalledPayload.RequireUnchangedUninstallerFiles(snapshot, Root, registration));
        File.WriteAllText(uninstallLog, "original uninstall log");
        File.WriteAllText(Path.Combine(Root, "unins001.exe"), "another uninstaller");
        Assert.Throws<IOException>(() => InstalledPayload.RequireUnchangedUninstallerFiles(snapshot, Root, registration));
    }

    [Fact]
    public void UpgradeSnapshotRejectsMissingOriginalUninstallerFiles()
    {
        WriteInventory(Executable, Assembly);
        string snapshot = Path.Combine(_work, "snapshot");
        Assert.Throws<IOException>(() => InstalledPayload.Snapshot(Root, snapshot,
            Path.Combine(Root, "installer-files.json"), "registry-state-before-upgrade"));
        Assert.False(Directory.Exists(snapshot));
    }

    [Fact]
    public void PendingUpgradeIsFinalizedOnlyWhenAllIncomingBytesAreInstalled()
    {
        WriteInventory(Executable, Assembly);
        string manifest = Path.Combine(Root, "installer-files.json");
        string snapshot = Path.Combine(_work, "snapshot");
        InstalledPayload.Snapshot(Root, snapshot, manifest);

        InstalledPayload.VerifyUpgradePayload(snapshot, Root);
        File.AppendAllText(Path.Combine(Root, Assembly), "partial upgrade");
        Assert.Throws<IOException>(() => InstalledPayload.VerifyUpgradePayload(snapshot, Root));
        File.WriteAllBytes(Path.Combine(Root, Assembly), [1, 2, 3]);

        InstalledPayload.RetireUpgradeSnapshot(snapshot, Root);
        Assert.False(Directory.Exists(snapshot));
    }

    [Fact]
    public void LegacyUpgradeSnapshotPreservesTheOldPayloadAndMutableData()
    {
        WriteInventory(Executable, Assembly);
        File.Delete(Path.Combine(Root, "installer-files.json"));
        string legacyAsset = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "assets")).FullName, "legacy.dat");
        File.WriteAllText(legacyAsset, "legacy application bytes");
        string config = Path.Combine(Root, "service.config.json");
        File.WriteAllText(config, "keep user configuration");
        string log = Path.Combine(Root, "openstreamms-install.log");
        File.WriteAllText(log, "keep user log");
        string uninstaller = Path.Combine(Root, "unins000.exe");
        File.WriteAllText(uninstaller, "existing uninstaller");
        File.WriteAllText(Path.Combine(Root, "unins000.dat"), "existing uninstall log");
        string incoming = Path.Combine(_work, "incoming.json");
        WriteManifest(incoming, [Executable, Assembly, "assets/new.dll"]);
        string snapshot = Path.Combine(_work, "snapshot");

        InstalledPayload.SnapshotLegacy(Root, snapshot, incoming);
        InstalledPayload.Verify(snapshot);
        Assert.True(File.Exists(Path.Combine(snapshot, "assets", "legacy.dat")));
        Assert.False(File.Exists(Path.Combine(snapshot, "service.config.json")));
        Assert.False(File.Exists(Path.Combine(snapshot, "openstreamms-install.log")));
        Assert.False(File.Exists(Path.Combine(snapshot, "unins000.exe")));

        File.AppendAllText(Path.Combine(Root, Assembly), "new version");
        string introduced = Path.Combine(Root, "assets", "new.dll");
        File.WriteAllBytes(introduced, [1, 2, 3]);
        InstalledPayload.Restore(snapshot, Root, reconcileUpgrade: true);

        Assert.Equal("legacy application bytes", File.ReadAllText(legacyAsset));
        Assert.False(File.Exists(introduced));
        Assert.Equal("keep user configuration", File.ReadAllText(config));
        Assert.Equal("keep user log", File.ReadAllText(log));
        Assert.True(File.Exists(Path.Combine(Root, "installer-files.json")));
        InstalledPayload.Verify(Root);
    }

    [Fact]
    public void VerifiesExactApplicationBytesWhileIgnoringMutableConfiguration()
    {
        WriteInventory(Executable, Assembly);
        File.WriteAllText(Path.Combine(Root, "service.config.json"), "local setting");
        InstalledPayload.Verify(Root);
        File.AppendAllText(Path.Combine(Root, Assembly), "changed");
        Assert.Throws<IOException>(() => InstalledPayload.Verify(Root));
    }

    [Theory]
    [InlineData("../outside.dll")]
    [InlineData("openstreamms.DLL")]
    [InlineData("service.config.json")]
    [InlineData("assets//missing.dll")]
    public void RejectsUnsafeOrDuplicatePaths(string extra)
    {
        WriteInventory(Executable, Assembly, extra);
        Assert.Throws<IOException>(() => InstalledPayload.Verify(Root));
    }

    [Fact]
    public void SnapshotContainsOnlyVerifiedFilesAndInventory()
    {
        WriteInventory(Executable, Assembly);
        File.WriteAllText(Path.Combine(Root, "service.config.json"), "do not copy");
        string destination = Path.Combine(_work, "snapshot");
        InstalledPayload.Snapshot(Root, destination);
        InstalledPayload.Verify(destination);
        Assert.False(File.Exists(Path.Combine(destination, "service.config.json")));
        Assert.Throws<IOException>(() => InstalledPayload.Snapshot(Root, destination));
        Assert.Throws<IOException>(() => InstalledPayload.Snapshot(Root, Path.Combine(Root, "nested")));
    }

    [Fact]
    public void InvalidSourceDoesNotPublishOrLeaveASnapshot()
    {
        WriteInventory(Executable, Assembly);
        File.AppendAllText(Path.Combine(Root, Assembly), "changed");
        string destination = Path.Combine(_work, "snapshot");
        Assert.Throws<IOException>(() => InstalledPayload.Snapshot(Root, destination));
        Assert.False(Directory.Exists(destination));
        Assert.Single(Directory.EnumerateDirectories(_work));
    }

    [Fact]
    public void RestoreReplacesChangedBytesAndPreservesUntrackedData()
    {
        WriteInventory(Executable, Assembly);
        string destination = Path.Combine(_work, "snapshot");
        InstalledPayload.Snapshot(Root, destination);
        File.AppendAllText(Path.Combine(Root, Assembly), "changed");
        File.Delete(Path.Combine(Root, Executable));
        string config = Path.Combine(Root, "service.config.json");
        File.WriteAllText(config, "retain");
        InstalledPayload.Restore(destination, Root);
        InstalledPayload.Verify(Root);
        Assert.Equal("retain", File.ReadAllText(config));
    }

    [Fact]
    public void InvalidSnapshotDoesNotModifyTheDestination()
    {
        WriteInventory(Executable, Assembly);
        string destination = Path.Combine(_work, "snapshot");
        InstalledPayload.Snapshot(Root, destination);
        File.WriteAllText(Path.Combine(destination, Assembly), "invalid");
        string installed = Path.Combine(Root, Executable);
        File.WriteAllText(installed, "current");
        Assert.Throws<IOException>(() => InstalledPayload.Restore(destination, Root));
        Assert.Equal("current", File.ReadAllText(installed));
    }

    private void WriteInventory(params string[] paths)
    {
        var bytes = new byte[] { 1, 2, 3 };
        foreach (var name in new[] { Executable, Assembly })
            File.WriteAllBytes(Path.Combine(Root, name), bytes);
        WriteManifest(Path.Combine(Root, "installer-files.json"), paths);
    }

    private static void WriteManifest(string path, string[] paths)
    {
        string digest = Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3 }));
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            files = paths.Select(path => new { path, sha256 = digest }),
        }));
    }

    public void Dispose() => Directory.Delete(_work, recursive: true);
}
