using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class StreamingFirewallTests
{
    [Fact]
    public void DefaultDoesNotAuthorizeRemotePeers()
    {
        var config = new ServiceConfig();
        Assert.Empty(config.StreamingLocalAddresses);
        Assert.Empty(config.StreamingRemoteAddresses);
    }

    [Fact]
    public void ExactAddressesAreDeduplicated()
    {
        Assert.Equal(new[] { "100.64.0.2", "fd7a:115c:a1e0::2" },
            StreamingFirewall.NormalizeAddresses(["100.64.0.2", "fd7a:115c:a1e0::2", "100.64.0.2"]));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("Any")]
    [InlineData("LocalSubnet")]
    [InlineData("100.64.0.0/10")]
    [InlineData("100.64.0.1,100.64.0.2")]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("::ffff:100.64.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("fe80::1%2")]
    [InlineData("100.64.1")]
    public void RejectsNonIndividualAddresses(string value) =>
        Assert.Throws<InvalidOperationException>(() => StreamingFirewall.NormalizeAddresses([value]));

    [Fact]
    public void RulesExcludeManagementPort()
    {
        Assert.Equal(("47984,47989,48010", "47998-48002,48010"), StreamingFirewall.MoonlightPorts(47989));
    }

    [Theory]
    [InlineData("OpenStreamMS - Sunshine 00000000-0000-0000-0000-000000000001 (TCP)", true)]
    [InlineData("OpenStreamMS - Sunshine 00000000-0000-0000-0000-000000000001 WebRTC (UDP)", true)]
    [InlineData("OpenStreamMS - Sunshine 00000000-0000-0000-0000-000000000001 custom", false)]
    [InlineData("OpenStreamMS - Sunshine other", false)]
    [InlineData("Other application", false)]
    public void OnlyRemovesProductRuleNames(string name, bool owned) =>
        Assert.Equal(owned, StreamingFirewall.IsOwnedName(name));
}
