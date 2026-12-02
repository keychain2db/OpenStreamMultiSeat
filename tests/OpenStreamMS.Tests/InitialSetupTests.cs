using System.Net;
using Microsoft.AspNetCore.Http;
using OpenStreamMS.Core.Api;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class InitialSetupTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))).FullName;

    [Theory]
    [InlineData("192.0.2.1", "localhost", false)]
    [InlineData("::ffff:192.0.2.1", "127.0.0.1", false)]
    [InlineData("127.0.0.1", "remote.example", false)]
    [InlineData("::1", "remote.example", false)]
    [InlineData("127.0.0.1", "localhost", true)]
    [InlineData("::ffff:127.0.0.1", "localhost", true)]
    [InlineData("::1", "[::1]", true)]
    public void RequiresLoopbackPeerAndLocalHost(string address, string host, bool expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(address);
        ctx.Request.Host = new HostString(host);
        ctx.Request.Headers["X-Forwarded-For"] = "127.0.0.1";

        Assert.Equal(expected, InitialSetup.IsLoopbackRequest(ctx));
    }

    [Fact]
    public void InitializesOnceAndAuthenticatesWithTheWinningCredentials()
    {
        var cfg = new ServiceConfig();
        var path = Path.Combine(_dir, "config.json");
        Assert.False(InitialSetup.TryComplete(cfg, "admin", "short", path));
        Assert.False(File.Exists(path));
        var outcomes = new bool[2];
        Parallel.Invoke(() => outcomes[0] = InitialSetup.TryComplete(cfg, "first", "password1", path),
                        () => outcomes[1] = InitialSetup.TryComplete(cfg, "second", "password2", path));
        Assert.Single(outcomes, result => result);
        Assert.False(InitialSetup.TryComplete(cfg, "other", "password3", path));
        Assert.True(AuthService.VerifyPassword(cfg, cfg.AdminUsername, outcomes[0] ? "password1" : "password2"));
    }

    [Fact]
    public void FailedPersistenceDoesNotPublishCredentials()
    {
        var cfg = new ServiceConfig();
        Assert.ThrowsAny<IOException>(() => InitialSetup.TryComplete(cfg, "admin", "password1", Path.Combine(_dir, "missing", "config.json")));
        Assert.Empty(cfg.AdminUsername);
        Assert.True(InitialSetup.TryComplete(cfg, "admin", "password1", Path.Combine(_dir, "config.json")));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
