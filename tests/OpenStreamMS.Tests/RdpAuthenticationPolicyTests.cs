using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class RdpAuthenticationPolicyTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData("1", false)]
    public void RejectsWeakOrMalformedOverrides(object? value, bool expected) =>
        Assert.Equal(expected, RdpSessionCreator.RequiresServerAuthentication(value));
}
