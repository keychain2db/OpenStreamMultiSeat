using System.Security.Principal;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class IsolatedAccountOwnershipTests
{
    private const string Sid = "S-1-5-21-1-2-3-1001";

    [Fact]
    public void OwnershipRecordRequiresSameAccountSid()
    {
        var owned = IsolatedUserSecret.Parse($"1\n{Sid}\nexample-password")!;
        Assert.True(owned.Matches(new SecurityIdentifier(Sid)));
        Assert.False(owned.Matches(new SecurityIdentifier("S-1-5-21-1-2-3-1002")));
        Assert.False(owned.Matches(null));
        Assert.Equal("example-password", owned.Password);
        Assert.DoesNotContain(owned.Password, owned.ToString());
        Assert.Null(IsolatedUserSecret.Parse(null));
    }

    [Theory]
    [InlineData("legacy-password")]
    [InlineData("2\nS-1-5-21-1-2-3-1001\npassword")]
    [InlineData("1\nS-1-5-18\npassword")]
    [InlineData("1\nS-1-5-21-1-2-3-1001\n")]
    [InlineData("1\nS-1-5-21-1-2-3-1001\npass\nword")]
    public void RejectsUnboundOrMalformedRecord(string value) =>
        Assert.Throws<InvalidOperationException>(() => IsolatedUserSecret.Parse(value));

    [Fact]
    public void OwnershipKeyDoesNotReadLegacyNameOnlySecret()
    {
        Assert.Equal("L$OpenStreamMS_OwnedAccount_osms-123456789abc", IsolatedUserSecret.KeyName("OSMS-123456789ABC"));
    }
}
