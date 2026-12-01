using OpenStreamMS.Services.Localization;

namespace OpenStreamMS.Core.Api;

/// <summary>Rango de puertos inclusivo.</summary>
public readonly record struct PortRange(int From, int To)
{
    public bool Overlaps(PortRange other) => From <= other.To && other.From <= To;

    public override string ToString() => From == To ? From.ToString() : $"{From}-{To}";
}

/// <summary>Puerto o rango reservado por una sesión, con su transporte y su uso.</summary>
public sealed record PortClaim(string Transport, PortRange Range, string Purpose, bool Shared = false);

/// <summary>Puerto base libre para una sesión nueva.</summary>
public record SuggestedPortsResponse(int SunshineStreamPort);

/// <summary>Puertos de Apollo (Moonlight/Artemis), incluido el panel web local.</summary>
public static class SunshinePorts
{
    public const int DefaultMoonlightPort = 47989;
    public const int MoonlightPortStep = 100;
    public const int MinBasePort = 1024 + 5;
    public const int MaxBasePort = 65535 - 21;
    public const int WebRtcDiscoveryPort = 8000;

    // Reserve the Apollo ports even for a stopped legacy session, so explicitly
    // converting that session cannot silently reuse another session's allocation.
    public static IReadOnlyList<PortClaim> Claims(StreamSession s)
    {
        var b = s.SunshineStreamPort;
        var claims = new List<PortClaim>();
        if (b is >= MinBasePort and <= MaxBasePort)
            claims.AddRange([
                new("TCP", new(b + 1, b + 1), "panel web de Apollo"),
                new("TCP", new(b - 5, b - 5), "Moonlight HTTPS"),
                new("TCP", new(b, b), "Moonlight HTTP"),
                new("TCP", new(b + 21, b + 21), "Moonlight RTSP"),
                new("UDP", new(b + 9, b + 13), "Moonlight vídeo/audio/control"),
                new("UDP", new(b + 21, b + 21), "Moonlight RTSP UDP")
            ]);
        // Pending WebRTC allocations are reservations only, not permission to open
        // a socket. Keep them out of new Apollo allocations while the port is pending.
        if (s.StreamProtocol is StreamProtocol.WebRtc or StreamProtocol.Both)
        {
            // Discovery was shared between the original TV servers. Reserve it
            // against GameStream only; no WebRTC session is currently startable.
            claims.Add(new("UDP", new(WebRtcDiscoveryPort, WebRtcDiscoveryPort), "reserved WebRTC discovery", Shared: true));
            if (s.WebRtcPort is >= 1024 and <= 65535)
                claims.Add(new("TCP", new(s.WebRtcPort, s.WebRtcPort), "reserved WebRTC signaling"));
            if (s.WebRtcMediaPortMin is >= 1024 and <= 65535 &&
                s.WebRtcMediaPortMax >= s.WebRtcMediaPortMin && s.WebRtcMediaPortMax <= 65535)
                claims.Add(new("UDP", new(s.WebRtcMediaPortMin, s.WebRtcMediaPortMax), "reserved WebRTC media"));
        }
        return claims;
    }

    public static string? Validate(StreamSession s)
    {
        if (s.StreamProtocol != StreamProtocol.Moonlight)
            return "The requested transport is not available in the current verified Apollo payload.";
        return ValidateConfiguration(s);
    }

    // Validating saved intent is separate from authorizing a runtime transport.
    public static string? ValidateConfiguration(StreamSession s)
    {
        if (s.StreamProtocol is not (StreamProtocol.Moonlight or StreamProtocol.WebRtc or StreamProtocol.Both))
            return "Unknown streaming protocol.";
        // Check the base before deriving offsets; avoid signed integer wraparound.
        if (s.SunshineStreamPort is < MinBasePort or > MaxBasePort)
            return RequestCulture.T("sunshinePorts.moonlightPortOutOfRange", s.SunshineStreamPort,
                $"{(long)s.SunshineStreamPort - 5}-{(long)s.SunshineStreamPort + 21}");
        if (s.StreamProtocol is StreamProtocol.WebRtc or StreamProtocol.Both)
        {
            if (s.WebRtcPort is < 1024 or > 65535)
                return "WebRTC signaling port must be between 1024 and 65535.";
            if (s.WebRtcMediaPortMin is < 1024 or > 65535 ||
                s.WebRtcMediaPortMax < s.WebRtcMediaPortMin || s.WebRtcMediaPortMax > 65535)
                return "WebRTC media ports must form a valid UDP range between 1024 and 65535.";
        }
        var claims = Claims(s);
        for (int i = 0; i < claims.Count; ++i)
            for (int j = i + 1; j < claims.Count; ++j)
                if (Collide(claims[i], claims[j]))
                    return $"Overlapping streaming reservations: {Describe(claims[i])} and {Describe(claims[j])}.";
        return null;
    }

    /// <summary>
    /// Primer choque de puertos entre <paramref name="session"/> y alguna de <paramref name="others"/>
    /// (se ignora a sí misma por Id). Devuelve el error o null.
    /// </summary>
    public static string? FindConflict(StreamSession session, IEnumerable<StreamSession> others)
    {
        var mine = Claims(session);
        foreach (var other in others)
        {
            if (other.Id == session.Id) continue;
            foreach (var theirs in Claims(other))
                foreach (var claim in mine)
                    if (Collide(claim, theirs))
                        return RequestCulture.T("sunshinePorts.conflictWithSession", Describe(claim), other.Name, Describe(theirs));
        }
        return null;
    }

    public static SuggestedPortsResponse Suggest(IReadOnlyCollection<StreamSession> existing)
    {
        var probe = new StreamSession { Name = "(nueva)" };
        for (int port = DefaultMoonlightPort; port <= MaxBasePort; port += MoonlightPortStep)
        {
            probe.SunshineStreamPort = port;
            if (FindConflict(probe, existing) is null) return new(port);
        }
        throw new InvalidOperationException("No free Apollo base port in the automatic allocation range.");
    }

    private static bool Collide(PortClaim a, PortClaim b) =>
        a.Transport == b.Transport && a.Range.Overlaps(b.Range) &&
        !(a.Shared && b.Shared && a.Range == b.Range);

    private static string Describe(PortClaim c) => $"{c.Transport} {c.Range} ({c.Purpose})";
}
