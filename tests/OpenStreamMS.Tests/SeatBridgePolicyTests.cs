using System.Buffers.Binary;
using System.Text;
using OpenStreamMS.Services.Seats;

namespace OpenStreamMS.Tests;

public sealed class SeatBridgePolicyTests
{
    [Theory]
    [InlineData("{\"op\":\"reattach\",\"handles\":[1,2,3]}")]
    [InlineData("{\"op\":\"waiting\",\"path\":\"other\"}")]
    [InlineData("{\"op\":\"stop\"}")]
    [InlineData("{\"op\":\"audio_format\",\"sampleRate\":2147483647,\"channels\":2,\"bits\":32}")]
    public void AgentCannotSendServiceCommands(string json) =>
        Assert.False(SeatBridgePolicy.AgentPayload(SeatMsg.Json, Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void ValidAudioFormatRemainsAllowed() => Assert.True(SeatBridgePolicy.AgentPayload(SeatMsg.Json,
        Encoding.UTF8.GetBytes("{\"op\":\"audio_format\",\"sampleRate\":48000,\"channels\":2,\"bits\":32}")));

    [Fact]
    public void RejectsTruncatedAndOverflowingCursorShapes()
    {
        var data = new byte[24 + 16];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 2);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), 8);
        Assert.True(SeatBridgePolicy.AgentPayload(SeatMsg.CursorShape, data));
        Assert.False(SeatBridgePolicy.AgentPayload(SeatMsg.CursorShape, data[..^1]));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), uint.MaxValue);
        Assert.False(SeatBridgePolicy.AgentPayload(SeatMsg.CursorShape, data));
    }

    [Fact]
    public void RejectsAgentInputAndOversizedHeadersBeforeReadingPayload()
    {
        Assert.False(SeatBridgePolicy.AgentHeader(SeatMsg.Input, SeatInputEvent.Size));
        Assert.False(SeatBridgePolicy.HostHeader(SeatMsg.Audio, 4));
        byte[] packet = new byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(packet, SeatBridgePolicy.MaxAudioMessage + 1);
        packet[4] = (byte)SeatMsg.Audio;
        using var channel = new SeatChannel(new MemoryStream(packet));
        Assert.Throws<InvalidDataException>(() => channel.Receive(SeatBridgePolicy.AgentHeader));
    }
}
