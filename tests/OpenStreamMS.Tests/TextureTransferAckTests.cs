using OpenStreamMS.Services.Seats;

namespace OpenStreamMS.Tests;

public sealed class TextureTransferAckTests
{
    [Fact]
    public void WrongAndRepeatedAcknowledgementsAreRejected()
    {
        var transfer = new TextureTransferAck();
        Assert.Throws<InvalidDataException>(() => transfer.Acknowledge(TextureTransferAck.Opened(Guid.NewGuid())));
        transfer.Acknowledge(TextureTransferAck.Opened(transfer.Id));
        transfer.Wait(CancellationToken.None);
        Assert.Throws<InvalidDataException>(() => transfer.Acknowledge(TextureTransferAck.Opened(transfer.Id)));
    }

    [Fact]
    public void CancellationDoesNotAuthorizeTheTransfer()
    {
        var transfer = new TextureTransferAck();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => transfer.Wait(cancellation.Token));
    }
}
