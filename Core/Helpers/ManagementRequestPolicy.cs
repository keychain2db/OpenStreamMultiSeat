using System.Net;
using Microsoft.AspNetCore.Http;

namespace OpenStreamMS.Core.Helpers;

/// <summary>
/// Explicit HTTPS authority for a local reverse proxy (such as Tailscale Serve).
/// Forwarded headers affect URL and cookie handling only, never authentication,
/// rate-limit identity, or the TCP peer identity used for local-session endpoints.
/// </summary>
internal sealed class ManagementRequestPolicy
{
    private readonly string? _httpsAuthority;

    internal ManagementRequestPolicy(string? authority)
    {
        if (authority == "") return;
        if (authority is null || !Uri.TryCreate("https://" + authority, UriKind.Absolute, out var uri) ||
            uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.') || uri.IsLoopback ||
            uri.UserInfo.Length != 0 || !string.Equals(uri.Authority, authority, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("ManagementHttpsAuthority must be an exact DNS hostname (optionally with a non-default port), or empty.");
        _httpsAuthority = uri.Authority;
    }

    private static bool LocalHost(HostString host) =>
        host.Host.ToLowerInvariant() is "localhost" or "127.0.0.1" or "[::1]" or "::1";

    internal bool TryApply(HttpContext context)
    {
        var peer = context.Connection.RemoteIpAddress;
        if (peer is null || !IPAddress.IsLoopback(peer)) return false;
        var request = context.Request;
        var forwardedHost = request.Headers["X-Forwarded-Host"].ToString();
        var forwardedProto = request.Headers["X-Forwarded-Proto"].ToString();
        if (forwardedHost.Length == 0 && forwardedProto.Length == 0)
            return LocalHost(request.Host);

        // The TCP connection is local, not necessarily from a trusted process. Do not
        // accept any arbitrary forwarded host, client IP or user identity as authorization.
        if (_httpsAuthority is null || !string.Equals(forwardedHost, _httpsAuthority, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(forwardedProto, "https", StringComparison.Ordinal) ||
            (!LocalHost(request.Host) && !string.Equals(request.Host.Value, _httpsAuthority, StringComparison.OrdinalIgnoreCase)))
            return false;

        request.Host = new HostString(_httpsAuthority);
        request.Scheme = "https";
        return true;
    }

    internal static bool IsSameOrigin(HttpRequest request, string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var source) ||
            !Uri.TryCreate($"{request.Scheme}://{request.Host.Value}", UriKind.Absolute, out var target)) return false;
        return source.UserInfo.Length == 0 && source.AbsolutePath == "/" && source.Query.Length == 0 && source.Fragment.Length == 0 &&
            string.Equals(source.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(source.IdnHost, target.IdnHost, StringComparison.OrdinalIgnoreCase) && source.Port == target.Port;
    }
}
