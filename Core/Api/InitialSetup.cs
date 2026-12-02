using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using OpenStreamMS.Core.Helpers;

namespace OpenStreamMS.Core.Api;

internal static class InitialSetup
{
    internal static bool IsLoopbackRequest(HttpContext context)
    {
        var peer = context.Connection.RemoteIpAddress;
        if (peer?.IsIPv4MappedToIPv6 == true)
            peer = peer.MapToIPv4();
        return peer is not null && IPAddress.IsLoopback(peer) &&
            context.Request.Host.Host.ToLowerInvariant() is "localhost" or "127.0.0.1" or "[::1]" or "::1";
    }

    internal static bool TryComplete(ServiceConfig config, string username, string password, string? configPath = null)
    {
        if (!string.IsNullOrEmpty(config.AdminUsername) ||
            string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password) || password.Length < 8)
            return false;

        return config.TryInitializeAdmin(username, AuthService.HashPassword(password),
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), configPath);
    }
}
