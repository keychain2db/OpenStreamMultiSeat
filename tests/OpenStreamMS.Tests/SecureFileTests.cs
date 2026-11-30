using System.Security.AccessControl;
using System.Security.Principal;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class SecureFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public void AtomicReplacementHasProtectedDacl()
    {
        var path = Path.Combine(_dir, "sessions.json");
        SecureFile.WriteAllText(path, "first");
        SecureFile.WriteAllText(path, "second");
        foreach (var file in new[] { path })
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
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void FailedReplacementDoesNotLeaveTemporaryFile()
    {
        var path = Path.Combine(_dir, "sessions.json");
        SecureFile.WriteAllText(path, "old");
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => SecureFile.WriteAllText(path, "new"));
            Assert.True(error is IOException or UnauthorizedAccessException, $"Expected the locked file to reject replacement, got: {error}");
        }
        Assert.Equal("old", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void InspectableDaclAcceptsOrdinaryAllowAndDenyEntries()
    {
        var security = new FileSecurity();
        security.SetSecurityDescriptorSddlForm("O:SYD:(D;;FW;;;WD)(A;;FA;;;SY)");
        SecureFile.RequireInspectableDacl(security);
    }

    [Fact]
    public void InspectableDaclRejectsCallbackEntries()
    {
        var sid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var rawAcl = new RawAcl(GenericAcl.AclRevision, 1);
        rawAcl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed,
            (int)FileSystemRights.FullControl, sid, true, null));
        var raw = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent | ControlFlags.SelfRelative,
            sid, sid, null, rawAcl);
        var buffer = new byte[raw.BinaryLength];
        raw.GetBinaryForm(buffer, 0);
        var security = new FileSecurity();
        security.SetSecurityDescriptorBinaryForm(buffer);
        Assert.Throws<IOException>(() => SecureFile.RequireInspectableDacl(security));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
