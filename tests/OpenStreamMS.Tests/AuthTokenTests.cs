using OpenStreamMS.Core.Api;
using OpenStreamMS.Core.Helpers;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class AuthTokenTests
{
    private static ServiceConfig Config() => new()
    {
        AdminUsername = "admin", AdminPasswordHash = "test-hash", AuthSecret = "test-secret"
    };

    [Fact]
    public void LoginTokensAreUniqueAndIndividuallyRevocable()
    {
        var config = Config();
        var first = AuthService.CreateToken(config, "admin");
        var second = AuthService.CreateToken(config, "admin");
        Assert.NotEqual(first, second);
        Assert.True(AuthService.ValidateToken(config, first));
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Cookie = $"osm_auth={first}";
        AuthService.ClearAuthCookie(ctx.Response);
        Assert.False(AuthService.ValidateToken(config, first));
        Assert.True(AuthService.ValidateToken(config, second));
        AuthService.RevokeToken(second);
    }

    [Fact]
    public void ChangedCredentialsAndUnknownTokensAreRejected()
    {
        var config = Config();
        var token = AuthService.CreateToken(config, "admin");
        Assert.False(AuthService.ValidateToken(config, new string('A', 44)));
        config.AuthSecret = "rotated";
        Assert.False(AuthService.ValidateToken(config, token));
        AuthService.RevokeToken(token);
    }
}
