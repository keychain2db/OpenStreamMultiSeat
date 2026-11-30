using OpenStreamMS.Services.Seats;

namespace OpenStreamMS.Tests;

public sealed class SeatTextureAdapterTests
{
    [Theory]
    [InlineData(0u, 0, 0u, 0, false)]
    [InlineData(1u, 0, 1u, 0, true)]
    [InlineData(0u, -1, 0u, -1, true)]
    [InlineData(1u, 0, 2u, 0, false)]
    [InlineData(1u, 1, 1u, -1, false)]
    public void RequiresExactNonzeroAdapter(uint low, int high, uint actualLow, int actualHigh, bool expected) =>
        Assert.Equal(expected, HandleBroker.MatchesAdapter(low, high, actualLow, actualHigh));
    [Fact]
    public void PresenterTransferPermitIsExclusiveAndReleasedAfterCancellation()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        using (var first = HandleBroker.BeginTextureDelivery(process.SafeHandle, CancellationToken.None))
        {
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() =>
                HandleBroker.BeginTextureDelivery(process.SafeHandle, canceled.Token));
            Assert.Throws<InvalidOperationException>(() => first.MarkPublished());
            Assert.Throws<InvalidOperationException>(() => first.MarkAcknowledged());
        }
        using var next = HandleBroker.BeginTextureDelivery(process.SafeHandle, CancellationToken.None);
    }
}
