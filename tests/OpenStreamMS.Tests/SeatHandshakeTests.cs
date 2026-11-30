using System.Buffers.Binary;
using System.Text;
using OpenStreamMS.Services.Seats;

namespace OpenStreamMS.Tests;

public sealed class SeatHandshakeTests
{
    [Fact]
    public async Task ReadsSmallJsonHandshake()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"op\":\"ready\"}");
        var packet = new byte[5 + bytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(packet, bytes.Length);
        packet[4] = (byte)SeatMsg.Json;
        bytes.CopyTo(packet, 5);
        using var channel = new SeatChannel(new MemoryStream(packet));
        var json = await channel.ReceiveHandshakeAsync(CancellationToken.None);
        Assert.Equal("ready", json["op"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(SeatChannel.MaxHandshake + 1, (byte)SeatMsg.Json)]
    [InlineData(0, (byte)SeatMsg.Json)]
    [InlineData(4, (byte)SeatMsg.Frame)]
    public async Task RejectsInvalidHeaderBeforePayloadAllocation(int length, byte type)
    {
        var packet = new byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(packet, length);
        packet[4] = type;
        using var channel = new SeatChannel(new MemoryStream(packet));
        await Assert.ThrowsAsync<InvalidDataException>(() => channel.ReceiveHandshakeAsync(CancellationToken.None));
    }
}
