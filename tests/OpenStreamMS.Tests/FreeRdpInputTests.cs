using OpenStreamMS.Core.Helpers;

namespace OpenStreamMS.Tests;

public sealed class FreeRdpInputTests
{
    [Fact]
    public void PreservesSpacesQuotesAndUnicodeWithoutShellEscaping()
    {
        Assert.Equal("/u:User Name\n/p:a b\\\"é\n", RdpSessionCreator.BuildFreeRdpInput(["/u:User Name", "/p:a b\\\"é"]));
    }

    [Theory]
    [InlineData("/p:x\n/cert:ignore")]
    [InlineData("/p:x\rtest")]
    [InlineData("/p:x\0test")]
    public void RejectsArgumentInjection(string argument)
    {
        Assert.Throws<ArgumentException>(() => RdpSessionCreator.BuildFreeRdpInput([argument]));
    }
}
