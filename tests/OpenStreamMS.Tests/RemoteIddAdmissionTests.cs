using System.Buffers.Binary;
using System.Text;
using OpenStreamMS.Core.Helpers;

namespace OpenStreamMS.Tests;

public sealed class RemoteIddAdmissionTests
{
    private const string Id = "0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData(-1, 0, false)]
    [InlineData(100, 99, false)]
    [InlineData(100, 100, true)]
    [InlineData(100, 5099, true)]
    [InlineData(100, 5100, false)]
    [InlineData(100, 5101, false)]
    public void LocalLeaseDeadlineIsExclusive(long renewedAt, long now, bool current) =>
        Assert.Equal(current, RemoteIddAdmission.LeaseIsCurrent(renewedAt, now));

    [Theory]
    [InlineData(100, 100, true, true)]
    [InlineData(100, 10099, true, true)]
    [InlineData(100, 10100, true, false)]
    [InlineData(100, 99, true, false)]
    [InlineData(100, 100, false, false)]
    public void DiscoveryDeadlineAndCancellationAreChecked(long started, long now, bool wanted, bool valid)
    {
        if (valid) RemoteIddAdmission.RequireDiscoveryCurrent(started, now, wanted);
        else Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.RequireDiscoveryCurrent(started, now, wanted));
    }

    [Fact]
    public void EncodesNativeAdmissionLayoutWithoutPaddingOrStringTerminators()
    {
        byte[] record = RemoteIddAdmission.Encode(42, 0x100000002UL, 1, 2, 2, Id);
        Assert.Equal(64, record.Length);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(record));
        Assert.Equal(42u, BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(8)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(12)));
        Assert.Equal(0x100000002UL, BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(16)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(24)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(28)));
        Assert.Equal(Id, Encoding.ASCII.GetString(record, 32, 32));
    }

    [Fact]
    public void DecodesOsTargetWithoutAssumingConnectorOrNonzeroTargetId()
    {
        byte[] response = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(response, 3);
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(response.AsSpan(8), 0x89abcdef01234567UL);
        BinaryPrimitives.WriteUInt64LittleEndian(response.AsSpan(24), 0xfedcba9876543210UL);
        Guid container = new("12345678-1234-4567-89ab-cdef01234567");
        container.ToByteArray().CopyTo(response, 32);
        Assert.Equal(new RemoteIddAdmission.MonitorTarget(0x89abcdef01234567UL, 0, 0xfedcba9876543210UL, container),
            RemoteIddAdmission.DecodeMonitorTarget(response));
        response[4] = 1;
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeMonitorTarget(response));
        response[4] = 0;
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeMonitorTarget(response[..47]));
        response[20] = 1;
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeMonitorTarget(response));
        response[20] = 0;
        Array.Clear(response, 24, 8);
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeMonitorTarget(response));
        BinaryPrimitives.WriteUInt64LittleEndian(response.AsSpan(24), 0xfedcba9876543210UL);
        response[0] = 2;
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeMonitorTarget(response));
        response[0] = 3;
        Array.Clear(response, 32, 16);
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeMonitorTarget(response));
        container.ToByteArray().CopyTo(response, 32);
        Array.Clear(response, 8, 8);
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeMonitorTarget(response));
    }

    [Fact]
    public void DecodesDisjointReadyAndRetiredMonitorMasks()
    {
        byte[] status = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(status, 5);
        BinaryPrimitives.WriteUInt32LittleEndian(status.AsSpan(4), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(status.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(status.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(status.AsSpan(16), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(status.AsSpan(20), 2);
        Assert.Equal(new RemoteIddAdmission.CaptureStatus(42, 2, 1, 2, RemoteIddAdmission.AdmissionPhase.Live), RemoteIddAdmission.DecodeCaptureStatus(status));
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeCaptureStatus(status[..16]));
        status[12] = 2; // a second exported channel is invalid
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeCaptureStatus(status));
        status[12] = 1;
        status[16] = 1;
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeCaptureStatus(status));
        status[16] = 4;
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeCaptureStatus(status));
    }

    [Fact]
    public void FreshSelectionDistinguishesLiveIdleAndTerminalDevices()
    {
        var unused = new RemoteIddAdmission.CaptureStatus(42, 2, 0, 0, RemoteIddAdmission.AdmissionPhase.Unused);
        var idle = unused with { Phase = RemoteIddAdmission.AdmissionPhase.Live };
        var terminal = unused with { Phase = RemoteIddAdmission.AdmissionPhase.Terminal, RetiredMask = 3 };
        Assert.True(RemoteIddAdmission.IsFreshCandidate(unused, 42, 2, false));
        Assert.False(RemoteIddAdmission.IsFreshCandidate(terminal, 42, 2, true));
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.IsFreshCandidate(terminal, 42, 2, false));
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.IsFreshCandidate(idle, 42, 2, true));
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.IsFreshCandidate(idle with { RetiredMask = 3 }, 42, 2, true));
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.IsFreshCandidate(unused with { RetiredMask = 1 }, 42, 2, true));
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.IsFreshCandidate(unused, 42, 1, true));
        Assert.False(RemoteIddAdmission.IsFreshCandidate(idle, 43, 2, true));
    }

    [Fact]
    public void StatusRejectsUnknownOrInconsistentPhasesAndOldVersion()
    {
        byte[] status = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(status, 5);
        BinaryPrimitives.WriteUInt32LittleEndian(status.AsSpan(4), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(status.AsSpan(8), 2);
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeCaptureStatus(status));
        status[20] = 3;
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeCaptureStatus(status));
        status[16] = 3;
        Assert.Equal(RemoteIddAdmission.AdmissionPhase.Terminal, RemoteIddAdmission.DecodeCaptureStatus(status).Phase);
        status[0] = 4;
        Assert.Throws<InvalidOperationException>(() => RemoteIddAdmission.DecodeCaptureStatus(status));
    }

    [Fact]
    public void EncodesReplacementAsCompareAndSwapAgainstEntireGrant()
    {
        const string replacement = "2123456789abcdef0123456789abcdef";
        byte[] grant = RemoteIddAdmission.Encode(42, 1, 1, 2, 2, Id);
        byte[] request = RemoteIddAdmission.EncodeReplacement(grant, replacement);
        Assert.Equal(104, request.Length);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(request));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(4)));
        Assert.Equal(grant, request[8..72]);
        Assert.Equal(replacement, Encoding.ASCII.GetString(request, 72, 32));
        Assert.Throws<ArgumentException>(() => RemoteIddAdmission.EncodeReplacement(grant, Id));
        Assert.Throws<ArgumentException>(() => RemoteIddAdmission.EncodeReplacement(grant, new string('0', 32)));
        Assert.Throws<ArgumentException>(() => RemoteIddAdmission.EncodeReplacement(grant[..63], replacement));
    }

    [Fact]
    public void RejectsIncompleteIdentityAndMalformedOrReusedChannels()
    {
        Assert.Throws<ArgumentException>(() => RemoteIddAdmission.Encode(0, 1, 1, 1, 1, Id));
        Assert.Throws<ArgumentException>(() => RemoteIddAdmission.Encode(42, 0, 1, 1, 1, Id));
        Assert.Throws<ArgumentException>(() => RemoteIddAdmission.Encode(42, 1, 0, 0, 1, Id));
        Assert.Throws<ArgumentException>(() => RemoteIddAdmission.Encode(42, 1, 1, 1, 3, Id));
        Assert.Throws<ArgumentException>(() => RemoteIddAdmission.Encode(42, 1, 1, 1, 1, Id.ToUpperInvariant()));
        Assert.Throws<ArgumentException>(() => RemoteIddAdmission.Encode(42, 1, 1, 1, 1, new string('0', 32)));
    }
}
