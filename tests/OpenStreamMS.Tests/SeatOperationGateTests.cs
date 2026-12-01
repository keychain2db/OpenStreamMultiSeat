using OpenStreamMS.Services.Seats;

namespace OpenStreamMS.Tests;

public sealed class SeatOperationGateTests
{
    [Fact]
    public async Task QueuedWorkExcludesSameSeatButNotOtherSeats()
    {
        var gate = new SeatOperationGate();
        var id = Guid.NewGuid();
        using var first = gate.Enter(id);
        using var other = gate.Enter(Guid.NewGuid());
        Assert.Throws<InvalidOperationException>(() => gate.Enter(id));
        var idle = gate.WhenIdle(id);
        Assert.False(idle.IsCompleted);
        first.Dispose();
        await idle;
        using var next = gate.Enter(id);
        first.Dispose();
        Assert.Throws<InvalidOperationException>(() => gate.Enter(id));
    }

    [Fact]
    public async Task ClosingRejectsNewWorkAndWaitsForRetirement()
    {
        var gate = new SeatOperationGate();
        using var active = gate.Enter(Guid.NewGuid());
        var closed = gate.Close();
        Assert.False(closed.IsCompleted);
        Assert.Throws<InvalidOperationException>(() => gate.Enter(Guid.NewGuid()));
        active.Dispose();
        await closed;
        Assert.Throws<InvalidOperationException>(() => gate.Enter(Guid.NewGuid()));
    }
}
