using OpenStreamMS.Core.Helpers;
using System.Security.Principal;
using static OpenStreamMS.Core.Helpers.RdpSessionCreator;

namespace OpenStreamMS.Tests;

public sealed class RdpSessionIdentityTests
{
    private static readonly StreamUserConfig User = new() { Username = "alice", Domain = "DOMAIN" };

    [Fact]
    public void SelectsOnlyTheRequestedDomainAndNeverTheConsole()
    {
        RdpSessionInfo[] sessions = [
            new(1, "RDP-Tcp#1", 0, "alice", "OTHER", 2),
            new(2, "Console", 0, "alice", "DOMAIN", 2),
            new(3, "RDP-Tcp#2", 0, "alice", "", 2),
            new(4, "RDP-Tcp#3", 0, "ALICE", "domain", 2),
        ];
        Assert.Equal(4, SelectSession(sessions, User, _ => true));
        Assert.Equal(-1, SelectSession(sessions.Take(3), User, _ => true, rdpOnly: false));
    }

    [Fact]
    public void RelaxedProtocolDetectionStillRequiresActiveNonConsolePrincipal()
    {
        RdpSessionInfo[] sessions = [
            new(0, "Services", 0, "alice", "DOMAIN", 0),
            new(5, "", 4, "alice", "DOMAIN", 0),
            new(6, "", 0, "alice", "DOMAIN", 0),
        ];
        Assert.Equal(-1, SelectSession(sessions, User, _ => true, activeOnly: true));
        Assert.Equal(6, SelectSession(sessions, User, _ => true, rdpOnly: false, activeOnly: true));
    }

    [Fact]
    public void ReconnectRequiresOriginalSessionAndRejectsActiveConsoleId()
    {
        RdpSessionInfo[] sessions = [
            new(2, "RDP-Tcp#1", 0, "alice", "DOMAIN", 2),
            new(3, "RDP-Tcp#2", 0, "alice", "DOMAIN", 2),
        ];
        Assert.Equal(3, SelectSession(sessions, User, _ => true, expectedSessionId: 3));
        Assert.Equal(-1, SelectSession(sessions, User, _ => true, expectedSessionId: 3, consoleSessionId: 3));
        Assert.Equal(-1, SelectSession(sessions, User, _ => true, expectedSessionId: 4, rdpOnly: false));
        Assert.Equal(3, SelectSession(sessions, User, _ => true, consoleSessionId: 2));
    }

    [Fact]
    public void MatchingNamesDoNotSubstituteForVerifiedTokenSid()
    {
        RdpSessionInfo[] sessions = [
            new(1, "RDP-Tcp#1", 0, "alice", "DOMAIN", 2),
            new(2, "RDP-Tcp#2", 0, "alice", "DOMAIN", 2),
        ];
        Assert.Equal(2, SelectSession(sessions, User, id => id == 2));
        Assert.Equal(-1, SelectSession(sessions, User, _ => false));
        Assert.Equal(-1, SelectSession(sessions, User, id => id == 2, expectedSessionId: 1));
    }

    [Fact]
    public void ReconnectRequiresTheSameLogonLuid()
    {
        Assert.True(ProcessInSession.MatchesLogonId(42, 42));
        Assert.False(ProcessInSession.MatchesLogonId(43, 42));
        Assert.False(ProcessInSession.MatchesLogonId(null, 42));
        Assert.False(ProcessInSession.MatchesLogonId(null, null));
        Assert.True(ProcessInSession.MatchesLogonId(42, null));
    }

    [Fact]
    public void BoundLogonCannotBeReplacedByAnotherLogonOfTheSameAccount()
    {
        var sid = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var binding = new RdpLogonBinding(42, sid, 123);
        Assert.True(MatchesBoundLogon(binding, 42, 1, (id, expected) =>
            id == 42 && expected.Equals(sid) ? 123UL : null));
        Assert.False(MatchesBoundLogon(binding, 42, 1, (_, _) => 124));
        Assert.False(MatchesBoundLogon(binding, 42, 1, (_, _) => null));
        Assert.False(MatchesBoundLogon(binding, 42, 42, (_, _) => 123));
        Assert.False(MatchesBoundLogon(binding, 43, 1, (_, _) => 123));
        Assert.False(MatchesBoundLogon(null, 42, 1, (_, _) => 123));
    }

    [Fact]
    public void ActualTokenLogonIdRequiresItsOwnAccountSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var actualSid = identity.User!;
        Assert.NotNull(ProcessInSession.GetTokenLogonId(identity.AccessToken, actualSid));
        var wrongSid = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        Assert.Null(ProcessInSession.GetTokenLogonId(identity.AccessToken, wrongSid));
    }

    [Fact]
    public void BoundLaunchRejectsIncompleteOrSystemIdentityBeforeObtainingToken()
    {
        var sid = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        var launcher = new ProcessInSession();
        Assert.Throws<ArgumentException>(() => launcher.LaunchInSession(42, "unused.exe", expectedAccountSid: sid));
        Assert.Throws<ArgumentException>(() => launcher.LaunchInSession(42, "unused.exe", expectedLogonId: 42));
        Assert.Throws<ArgumentException>(() => launcher.LaunchInSession(42, "unused.exe", asSystem: true,
            expectedAccountSid: sid, expectedLogonId: 42));
    }

    [Fact]
    public void DedicatedAccountCleanupBindsOnlyVerifiedLocalLogons()
    {
        var local = new StreamUserConfig { Username = "osms-example", Domain = "." };
        var sid = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
        RdpSessionInfo[] sessions = [
            new(2, "RDP-Tcp#2", 4, local.Username, Environment.MachineName, 2),
            new(3, "RDP-Tcp#3", 0, local.Username, "OTHER", 2),
        ];
        var binding = Assert.Single(BindLocalAccountLogons(sessions, local, sid, 1,
            (id, expected) => id == 2 && expected.Equals(sid) ? 123UL : null));
        Assert.Equal(123UL, binding.LogonId);
        Assert.Throws<InvalidOperationException>(() => BindLocalAccountLogons(sessions, local, sid, 2, (_, _) => 123));
        Assert.Throws<InvalidOperationException>(() => BindLocalAccountLogons(sessions, local, sid, 1, (_, _) => null));
        Assert.Throws<InvalidOperationException>(() => BindLocalAccountLogons([sessions[0] with { Domain = "" }], local, sid, 1, (_, _) => 123));
    }

    [Fact]
    public void LocalAliasMatchesMachineButNotMissingDomain()
    {
        var local = new StreamUserConfig { Username = "alice", Domain = "." };
        Assert.True(SamePrincipal(new(1, "RDP", 0, "alice", Environment.MachineName, 2), local));
        Assert.False(SamePrincipal(new(1, "RDP", 0, "alice", "", 2), local));
    }
}
