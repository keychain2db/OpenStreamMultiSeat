using System.Net;
using System.Net.Sockets;
using OpenStreamMS.Core.Api;

namespace OpenStreamMS.Core.Helpers;

/// <summary>Product-owned inbound rules; never changes firewall profiles or unrelated rules.</summary>
internal static class StreamingFirewall
{
    private const string Prefix = "OpenStreamMS - Apollo ";
    private const string LegacyPrefix = "OpenStreamMS - Sunshine ";
    private static readonly string[] Suffixes = ["", " (TCP)", " (UDP)", " WebRTC (TCP)", " WebRTC (UDP)"];
    private static readonly object Gate = new();

    internal static bool IsOwnedName(string name)
    {
        var prefix = name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ? Prefix : LegacyPrefix;
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var rest = name[prefix.Length..];
        return rest.Length >= 36 && Guid.TryParseExact(rest[..36], "D", out _) &&
            Suffixes.Contains(rest[36..], StringComparer.OrdinalIgnoreCase);
    }

    // Accept only individual canonical unicast addresses, not firewall keywords, CIDRs,
    // ranges, hostnames, wildcards, mapped IPv6 or scoped IPv6 addresses.
    internal static string[] NormalizeAddresses(string[]? addresses)
    {
        if (addresses is null) throw new InvalidOperationException("Streaming firewall addresses must be arrays.");
        return addresses.Select(value =>
        {
            if (value is null || !IPAddress.TryParse(value, out var ip) || ip.ToString() != value ||
                IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
                ip.Equals(IPAddress.Broadcast) || ip.IsIPv6Multicast || ip.IsIPv4MappedToIPv6 ||
                (ip.AddressFamily == AddressFamily.InterNetworkV6 && (ip.ScopeId != 0 || ip.IsIPv6LinkLocal)) ||
                (ip.AddressFamily == AddressFamily.InterNetwork && (ip.GetAddressBytes()[0] == 0 || ip.GetAddressBytes()[0] >= 224)))
                throw new InvalidOperationException("Streaming firewall addresses must be canonical individual unicast IP addresses.");
            return ip.ToString();
        }).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal static (string Tcp, string Udp) MoonlightPorts(int basePort) =>
        ($"{basePort - 5},{basePort},{basePort + 21}", $"{basePort + 9}-{basePort + 13},{basePort + 21}");

    private static dynamic Policy() => Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true)!)!;

    private static void RemoveMatching(dynamic policy, Func<string, bool> matches)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in policy.Rules)
        {
            string name = rule.Name;
            if (matches(name)) names.Add(name);
        }
        foreach (var name in names) policy.Rules.Remove(name);
        // A policy-controlled or duplicate rule must not silently survive cleanup.
        foreach (var rule in policy.Rules)
            if (matches((string)rule.Name)) throw new InvalidOperationException("An owned streaming firewall rule could not be removed.");
    }

    internal static void RemoveAll()
    {
        lock (Gate) RemoveMatching((object)Policy(), IsOwnedName);
    }

    internal static void Remove(Guid sessionId)
    {
        lock (Gate) RemoveSession((object)Policy(), sessionId);
    }

    private static void RemoveSession(dynamic policy, Guid sessionId)
    {
        string name = Prefix + sessionId;
        RemoveMatching((object)policy, (Func<string, bool>)(candidate =>
            Suffixes.Any(suffix => string.Equals(candidate, name + suffix, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate, LegacyPrefix + sessionId + suffix, StringComparison.OrdinalIgnoreCase))));
    }

    internal static void Apply(StreamSession session, ServiceConfig config, string executable)
    {
        lock (Gate)
        {
            dynamic policy = Policy();
            RemoveSession((object)policy, session.Id);
            try
            {
                var local = NormalizeAddresses(config.StreamingLocalAddresses);
                var remote = NormalizeAddresses(config.StreamingRemoteAddresses);
                if ((local.Length == 0) != (remote.Length == 0))
                    throw new InvalidOperationException("Configure both local and remote streaming addresses, or leave both empty.");
                if (SunshinePorts.Validate(session) is { } error) throw new InvalidOperationException(error);
                // An allow list cannot protect a machine with a disabled or default-allow firewall.
                // Do not alter the administrator's policy to make streaming work.
                foreach (int profile in new[] { 1, 2, 4 })
                    if (!(bool)policy.FirewallEnabled[profile] || (int)policy.DefaultInboundAction[profile] != 0)
                        throw new InvalidOperationException("Streaming requires enabled Windows Firewall profiles with default inbound block.");
                if (local.Length == 0) return; // no product-owned remote allow rules
                if ((int)policy.LocalPolicyModifyState != 0)
                    throw new InvalidOperationException("Windows Firewall policy does not permit effective local rules.");

                string name = Prefix + session.Id;
                void Add(string suffix, int protocol, string ports)
                {
                    dynamic rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", throwOnError: true)!)!;
                    rule.Name = name + suffix;
                    rule.ApplicationName = Path.GetFullPath(executable);
                    rule.Protocol = protocol;
                    rule.LocalPorts = ports;
                    rule.LocalAddresses = string.Join(",", local);
                    rule.RemoteAddresses = string.Join(",", remote);
                    rule.Direction = 1; // inbound
                    rule.Action = 1; // allow
                    rule.Profiles = 7; // domain/private/public, always with address restrictions
                    rule.EdgeTraversal = false;
                    rule.Enabled = true;
                    policy.Rules.Add(rule);
                }

                var ports = MoonlightPorts(session.SunshineStreamPort);
                Add(" (TCP)", 6, ports.Tcp);
                Add(" (UDP)", 17, ports.Udp);

            }
            catch
            {
                RemoveSession((object)policy, session.Id);
                throw;
            }
        }
    }
}
