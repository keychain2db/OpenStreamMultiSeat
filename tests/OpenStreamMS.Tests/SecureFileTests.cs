using System.Security.AccessControl;
using System.Security.Principal;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class SecureFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public void AtomicReplacementAndBackupHaveProtectedDacls()
    {
        var path = Path.Combine(_dir, "sessions.json");
        SecureFile.WriteAllText(path, "first");
        SecureFile.WriteAllText(path, "second");
        var backup = Path.Combine(_dir, "backup.json");
        SecureFile.Copy(path, backup);
        foreach (var file in new[] { path, backup })
        {
            Assert.Equal("second", File.ReadAllText(file));
            var acl = new FileInfo(file).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            using var identity = WindowsIdentity.GetCurrent();
            var allowed = new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), identity.User };
            Assert.All(acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
                rule => Assert.Contains((SecurityIdentifier)rule.IdentityReference, allowed));
        }
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public void FailedBackupDoesNotReplaceDestinationOrLeaveTemporaryFile()
    {
        var path = Path.Combine(_dir, "backup.json");
        SecureFile.WriteAllText(path, "old");
        Assert.ThrowsAny<IOException>(() => SecureFile.Copy(Path.Combine(_dir, "missing.json"), path));
        Assert.Equal("old", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_dir));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
