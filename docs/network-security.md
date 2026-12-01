# Streaming and management network security

The service creates only application-scoped inbound streaming rules for explicitly configured local and remote IP addresses. The defaults are empty, so OpenStreamMS does not open remote streaming ports. Edit the protected `service.config.json` as an administrator, then restart the service. Existing sessions may be interrupted by a service restart.

```json
{
  "StreamingLocalAddresses": ["100.64.0.1"],
  "StreamingRemoteAddresses": ["100.64.0.2"],
  "ManagementHttpsAuthority": "host.example.ts.net"
}
```

These values are illustrative, not a machine configuration. Use the actual host and individually authorized client addresses. Canonical IPv4 and IPv6 addresses are accepted; do not use ranges, subnet prefixes, DNS names, wildcard keywords or loopback addresses. Empty arrays must be paired. No product rule opens the Sunshine web management port. Moonlight receives TCP base-5/base/base+21 and UDP base+9 through base+13 plus base+21. No alternate backend signaling or media rules are created. Manually add the host in the client. Firewall profiles must be enabled and default inbound block must be configured; the service does not change profile policy. Product-owned rules are identified by the exact session GUID naming convention, and older unrestricted rules are removed before configuration loading. Failed rule creation prevents startup rather than silently continuing.

These rules are not a replacement for tailnet access control or an audit of the effective Windows firewall. Existing unrelated allow rules, Group Policy, other services, port forwarding and a disabled or reconfigured firewall can defeat the intended restriction. Do not install while such conflicts exist. Do not use a whole-tailnet or whole-LAN source as a substitute for individually authorized devices. Use Tailscale grants limited to the actual source devices and host, with the relevant ports only. The RDP listener has its own Windows policy and must be reviewed separately.

## HTTPS management through a local reverse proxy

The API remains loopback-only. The optional `ManagementHttpsAuthority` is the exact external DNS authority (without scheme, path or trailing slash; omit the default HTTPS port). The backend accepts local requests or one configured HTTPS proxy authority. Forwarded host and protocol affect only URL/cookie handling. Forwarded IP and identity headers do not grant access or alter the real TCP peer. Administrator login remains mandatory. Complete first-time setup locally before enabling the proxy. Rate limiting still groups requests from the proxy by its loopback address.

For Tailscale Serve, inspect existing mappings with `tailscale serve status` before adding anything. If the HTTPS port is free, use the configured API port, for example:

```powershell
tailscale serve --bg --https=443 http://127.0.0.1:5000
```

Use the returned HTTPS DNS name as `ManagementHttpsAuthority`. Do not use Funnel, public router forwarding, or a public reverse proxy. Do not overwrite existing Serve mappings or reset other services. The application does not configure Tailscale on your behalf. Verify that the expected client gets HTTPS, that the `osm_auth` cookie has Secure and HttpOnly, and that POSTs from another origin are rejected. Local HTTP should still work with its own cookie. Confirm that a request with an unexpected forwarded host, HTTP scheme, or non-loopback TCP peer is rejected. Local processes can forge forwarded headers, so they never grant authentication or local-session privileges.

## Pairing state backups

The service creates the state and state-index directories with restricted permissions, checks the immediate parent owner and unsafe ACL grants, and rejects ancestor reparse points. Older writable or non-administrator-owned parents may require explicit administrative review and repair; do not broadly reset unrelated ProgramData permissions. Active state reads and restores are under the original session user's identity, checked against the initially bound WTS session ID and SID. Backups use bounded, validated snapshots (maximum 8 MiB) and atomic protected replacement. This is not a complete hard-link, ancestor ACL, pre-existing backup, session token or race-condition defense. Retain secure backups and test preservation of Moonlight and TV pairing, including explicit unpairing and corrupted/missing state. Never run the streaming process as SYSTEM to fix permissions.

## Validation required on Windows

- Compare effective firewall rules before and after launch, invalid address configuration, partial creation failure, service restart and uninstall. Verify that unrelated rules survive and old GUID-named rules disappear. Test direct Moonlight connections from allowed and denied Tailscale nodes, LAN, IPv4 and IPv6; verify management ports are not reachable outside the intended proxy. Confirm real Windows COM policy behavior and all protocol offsets against the exact binary.
- Verify Tailscale HTTPS header behavior with the actual installed client. Confirm proxy authentication, cookie flags, local setup restriction, Host/Origin filtering, login rate limiting and ordinary local HUD endpoints. Do not weaken authentication to accommodate a proxy.
- Exercise pairing backup/restore under the real SYSTEM service identity and WTS user. Test oversized and invalid JSON, user-created junctions, reused session IDs, inaccessible directories, file locks, stale watcher callbacks, and preservation of the last valid backup. Inspect effective ACLs and monitor CPU/IO overhead during recording.
- No changes here provide a supported RemoteIdd provider, least-privilege capture broker, dual-monitor topology or native display-capture qualification. Keep all Windows signing and isolation protections enabled.

References: [Windows Firewall COM API](https://learn.microsoft.com/en-us/windows/win32/api/netfw/nn-netfw-inetfwrule), [Moonlight setup guide](https://github.com/moonlight-stream/moonlight-docs/wiki/Setup-Guide), [Tailscale Serve](https://tailscale.com/docs/reference/tailscale-cli/serve), [Tailscale grants](https://tailscale.com/docs/reference/syntax/grants).
