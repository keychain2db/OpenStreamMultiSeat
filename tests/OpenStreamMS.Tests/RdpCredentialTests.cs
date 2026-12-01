using OpenStreamMS.Core.Helpers;

namespace OpenStreamMS.Tests;

public sealed class RdpCredentialTests
{
    [Fact]
    public void TemporaryCredentialDoesNotOverwriteExistingAndIsRemovedOnDispose()
    {
        string target = "OpenStreamMS-Test/" + Guid.NewGuid().ToString("N");
        using (RdpCredential.Create(target, "test-user", "test-password"))
            Assert.Throws<InvalidOperationException>(() => RdpCredential.Create(target, "other-user", "other-password"));
        using var next = RdpCredential.Create(target, "test-user", "new-password");
    }

    [Fact]
    public void RejectsEmbeddedNullBeforeCallingWindows()
    {
        Assert.Throws<ArgumentException>(() => RdpCredential.Create("unused", "user", "p\0w"));
    }
}
