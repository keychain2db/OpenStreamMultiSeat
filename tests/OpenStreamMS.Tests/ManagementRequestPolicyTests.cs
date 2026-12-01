using System.Net;
using Microsoft.AspNetCore.Http;
using OpenStreamMS.Core.Helpers;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class ManagementRequestPolicyTests
{
    private const string Authority = "host.example.ts.net";

    private static DefaultHttpContext LocalRequest()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Host = new HostString("127.0.0.1:5000");
        context.Request.Scheme = "http";
        return context;
    }

    [Fact]
    public void LocalRequestsWorkAndUnknownHostsAreRejected()
    {
        var context = LocalRequest();
        var policy = new ManagementRequestPolicy("");
        Assert.True(policy.TryApply(context));
        context.Request.Host = new HostString("other.example");
        Assert.False(policy.TryApply(context));
    }

    [Fact]
    public void ExplicitHttpsProxyNormalizesUrlButNotPeerIdentity()
    {
        var context = LocalRequest();
        context.Request.Headers["X-Forwarded-Host"] = Authority;
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Headers["X-Forwarded-For"] = "100.64.0.2";
        Assert.False(new ManagementRequestPolicy("").TryApply(context));
        Assert.True(new ManagementRequestPolicy(Authority).TryApply(context));
        Assert.Equal(Authority, context.Request.Host.Value);
        Assert.True(context.Request.IsHttps);
        Assert.Equal(IPAddress.Loopback, context.Connection.RemoteIpAddress);
        Assert.True(ManagementRequestPolicy.IsSameOrigin(context.Request, "https://" + Authority));
        Assert.False(ManagementRequestPolicy.IsSameOrigin(context.Request, "http://" + Authority));
        Assert.False(ManagementRequestPolicy.IsSameOrigin(context.Request, "https://" + Authority + ":444"));
    }

    [Fact]
    public void UnexpectedHostSchemeAndNonLoopbackAreRejected()
    {
        var context = LocalRequest();
        var policy = new ManagementRequestPolicy(Authority);
        context.Request.Headers["X-Forwarded-Host"] = "other.example";
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        Assert.False(policy.TryApply(context));
        context.Request.Headers["X-Forwarded-Host"] = Authority;
        context.Request.Headers["X-Forwarded-Proto"] = "http";
        Assert.False(policy.TryApply(context));
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Connection.RemoteIpAddress = IPAddress.Parse("100.64.0.2");
        Assert.False(policy.TryApply(context));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("localhost")]
    [InlineData("https://host.example.ts.net")]
    [InlineData("host.example.ts.net/path")]
    [InlineData("user@host.example.ts.net")]
    public void InvalidAuthorityFailsConfiguration(string value) =>
        Assert.Throws<InvalidOperationException>(() => new ManagementRequestPolicy(value));
}
