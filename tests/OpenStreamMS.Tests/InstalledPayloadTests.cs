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
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        File.WriteAllText(Path.Combine(Root, "installer-files.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            files = paths.Select(path => new { path, sha256 = digest }),
        }));
    }

    public void Dispose() => Directory.Delete(_work, recursive: true);
}
