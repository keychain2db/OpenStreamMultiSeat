using System.Text;
using Microsoft.AspNetCore.Http;
using OpenStreamMS.Core.Api;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class BasicAuthenticationTests
{
    [Fact]
    public void CachedBasicCredentialDoesNotSurviveAdministratorRename()
    {
        var config = new ServiceConfig { AdminUsername = "admin", AdminPasswordHash = AuthService.HashPassword("test-password"), AuthSecret = Guid.NewGuid().ToString() };
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:test-password"));
        Assert.True(AuthService.IsAuthenticated(ctx, config));
        Assert.True(AuthService.IsAuthenticated(ctx, config));
        config.AdminUsername = "other";
        Assert.False(AuthService.IsAuthenticated(ctx, config));
        config.AdminUsername = "";
        Assert.False(AuthService.IsAuthenticated(ctx, config));
    }

    [Theory]
    [InlineData("pbkdf2$210000$$")]
    [InlineData("pbkdf2$210000$AAAAAAAAAAAAAAAAAAAAAA==$AA==")]
    [InlineData("pbkdf2$2147483647$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData("pbkdf2$0$bad$bad")]
    public void MalformedOrUnboundedPasswordHashesAreRejected(string hash)
    {
        var config = new ServiceConfig { AdminUsername = "admin", AdminPasswordHash = hash };
        Assert.False(AuthService.VerifyPassword(config, "admin", "anything"));
    }
}
