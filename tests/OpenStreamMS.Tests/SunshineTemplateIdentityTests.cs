using OpenStreamMS.Core.Api;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class SunshineTemplateIdentityTests
{
    [Theory]
    [InlineData("config/credentials/cakey.pem", true)]
    [InlineData("CONFIG/CREDENTIALS", true)]
    [InlineData("config/sunshine_state.json", true)]
    [InlineData("config/webrtc_tv_clients.json", true)]
    [InlineData("config/sunshine.log.1", true)]
    [InlineData("config/apps.json", false)]
    [InlineData("config/sunshine.conf", false)]
    [InlineData("assets/credentials", false)]
    [InlineData("sunshine.exe", false)]
    public void CopiesConfigurationButNeverTemplateIdentity(string relative, bool excluded) =>
        Assert.Equal(excluded, StreamSessionService.SkipSunshineTemplatePath(relative));

    [Fact]
    public void RefreshExcludesWholeConfigTree()
    {
        Assert.True(StreamSessionService.SkipSunshineTemplatePath("config", "config"));
        Assert.True(StreamSessionService.SkipSunshineTemplatePath("config/apps.json", "config"));
        Assert.False(StreamSessionService.SkipSunshineTemplatePath("assets/config", "config"));
    }
}
