using OpenStreamMS.Core.Api;
using Xunit;

namespace OpenStreamMS.Tests;

public sealed class ApolloPortAllocationTests
{
    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(1028)]
    [InlineData(65515)]
    [InlineData(int.MaxValue)]
    public void RejectsInvalidBaseBeforeDerivingPorts(int port)
    {
        var session = new StreamSession { SunshineStreamPort = port };
        Assert.NotNull(SunshinePorts.Validate(session));
        Assert.Empty(SunshinePorts.Claims(session));
    }

    [Theory]
    [InlineData(1029)]
    [InlineData(65514)]
    public void BoundaryClaimsRemainValid(int port)
    {
        var session = new StreamSession { SunshineStreamPort = port };
        Assert.Null(SunshinePorts.Validate(session));
        Assert.All(SunshinePorts.Claims(session), claim =>
        {
            Assert.InRange(claim.Range.From, 1024, 65535);
            Assert.InRange(claim.Range.To, 1024, 65535);
        });
    }

    [Theory]
    [InlineData(StreamProtocol.WebRtc)]
    [InlineData(StreamProtocol.Both)]
    [InlineData((StreamProtocol)99)]
    public void UnsupportedSessionsCannotAuthorizeStreaming(StreamProtocol protocol) =>
        Assert.NotNull(SunshinePorts.Validate(new StreamSession { StreamProtocol = protocol }));

    [Theory]
    [InlineData(StreamProtocol.WebRtc)]
    [InlineData(StreamProtocol.Both)]
    public void PendingWebRtcReservationsProtectExistingAllocationsWithoutAuthorizingStart(StreamProtocol protocol)
    {
        var pending = new StreamSession
        {
            StreamProtocol = protocol, SunshineStreamPort = 47000,
            WebRtcPort = 47989, WebRtcMediaPortMin = 48100, WebRtcMediaPortMax = 48120
        };
        Assert.NotNull(SunshinePorts.Validate(pending));
        Assert.NotNull(SunshinePorts.FindConflict(new StreamSession { SunshineStreamPort = 47989 }, [pending]));
        Assert.NotNull(SunshinePorts.FindConflict(new StreamSession { SunshineStreamPort = 48099 }, [pending]));
        Assert.NotNull(SunshinePorts.FindConflict(new StreamSession { SunshineStreamPort = 7991 }, [pending]));
        Assert.Equal(48189, SunshinePorts.Suggest([pending]).SunshineStreamPort);
        pending.StreamProtocol = StreamProtocol.Moonlight;
        Assert.Null(SunshinePorts.FindConflict(new StreamSession { SunshineStreamPort = 47989 }, [pending]));
        Assert.Equal(47989, pending.WebRtcPort); // Explicit conversion retains original settings.
    }

    [Fact]
    public void MalformedPendingRangesAreNeverAdvertisedAsValidClaims()
    {
        var pending = new StreamSession
        {
            StreamProtocol = StreamProtocol.WebRtc, SunshineStreamPort = int.MaxValue,
            WebRtcPort = int.MinValue, WebRtcMediaPortMin = 50000, WebRtcMediaPortMax = 49999
        };
        var claim = Assert.Single(SunshinePorts.Claims(pending));
        Assert.Equal(new PortRange(8000, 8000), claim.Range);
        Assert.NotNull(SunshinePorts.Validate(pending));
    }

    [Fact]
    public void PendingDiscoveryIsSharedButMediaAndNativePortsAreExclusive()
    {
        var first = new StreamSession
        {
            StreamProtocol = StreamProtocol.Both, SunshineStreamPort = 47989,
            WebRtcPort = 8000, WebRtcMediaPortMin = 40000, WebRtcMediaPortMax = 40019
        };
        var second = new StreamSession
        {
            StreamProtocol = StreamProtocol.WebRtc, SunshineStreamPort = 48089,
            WebRtcPort = 8001, WebRtcMediaPortMin = 40020, WebRtcMediaPortMax = 40039
        };
        Assert.Null(SunshinePorts.ValidateConfiguration(first));
        Assert.Null(SunshinePorts.ValidateConfiguration(second));
        Assert.Null(SunshinePorts.FindConflict(second, [first]));
        Assert.NotNull(SunshinePorts.Validate(second)); // never authorizes a listener
        second.WebRtcMediaPortMin = 40019;
        Assert.NotNull(SunshinePorts.FindConflict(second, [first]));
        second.WebRtcMediaPortMin = 8000;
        second.WebRtcMediaPortMax = 8010;
        Assert.NotNull(SunshinePorts.ValidateConfiguration(second));
        second.WebRtcMediaPortMin = 48098;
        second.WebRtcMediaPortMax = 48102;
        Assert.NotNull(SunshinePorts.ValidateConfiguration(second));
        second.WebRtcMediaPortMin = 40020;
        second.WebRtcMediaPortMax = 40039;
        second.WebRtcPort = 48090; // management port
        Assert.NotNull(SunshinePorts.ValidateConfiguration(second));
    }

    [Fact]
    public void AutomaticAllocationNeverReturnsAnOccupiedBase()
    {
        var sessions = new List<StreamSession>();
        for (int port = SunshinePorts.DefaultMoonlightPort; port <= SunshinePorts.MaxBasePort;
             port += SunshinePorts.MoonlightPortStep)
        {
            Assert.Equal(port, SunshinePorts.Suggest(sessions).SunshineStreamPort);
            sessions.Add(new StreamSession { SunshineStreamPort = port });
        }
        Assert.Throws<InvalidOperationException>(() => SunshinePorts.Suggest(sessions));
    }
}
