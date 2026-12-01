using OpenStreamMS.Services.Metrics;

namespace OpenStreamMS.Tests;

public class MetricsSamplingLoopTests
{
    private sealed class ManualClock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now;
        public List<ManualTimer> Timers { get; } = [];
        public void Advance(TimeSpan delta) => Now += delta.Ticks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            timer.Change(dueTime, period);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public TimeSpan Due { get; private set; }
        public bool Disposed { get; private set; }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            Assert.False(Disposed);
            Due = dueTime;
            return true;
        }
        public void Fire()
        {
            Assert.False(Disposed);
            Assert.NotEqual(Timeout.InfiniteTimeSpan, Due);
            Due = Timeout.InfiniteTimeSpan;
            callback(state);
        }
        // Simulate a callback that had already been queued when the timer retired.
        public void FireRetired() => callback(state);
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    [Fact]
    public void Slow_collection_has_no_periodic_backlog_and_requests_do_not_create_another_timer()
    {
        var clock = new ManualClock();
        int samples = 0;
        MetricsSamplingLoop loop = null!;
        using (loop = new MetricsSamplingLoop(() =>
        {
            samples++;
            Assert.Equal(Timeout.InfiniteTimeSpan, clock.Timers[0].Due);
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.False(loop.Request());
            Assert.Single(clock.Timers);
        }, () => throw new InvalidOperationException("Unexpected idle"), clock))
        {
            Assert.True(loop.Request());
            Assert.False(loop.Request());
            var timer = Assert.Single(clock.Timers);
            Assert.Equal(TimeSpan.Zero, timer.Due);
            timer.Fire();
            Assert.Equal(1, samples);
            Assert.Equal(TimeSpan.FromSeconds(2), timer.Due);
            timer.Fire();
            Assert.Equal(2, samples);
        }
    }

    [Fact]
    public void Idle_retirement_resets_once_and_old_callbacks_cannot_affect_a_new_run()
    {
        var clock = new ManualClock();
        int samples = 0, resets = 0;
        using var loop = new MetricsSamplingLoop(() => samples++, () => resets++, clock);
        Assert.True(loop.Request());
        var old = Assert.Single(clock.Timers);
        old.Fire();
        clock.Advance(TimeSpan.FromSeconds(20));
        old.Fire();
        Assert.Equal(2, samples); // Preserve the existing strict greater-than idle threshold.
        clock.Advance(TimeSpan.FromSeconds(2));
        old.Fire();
        Assert.True(old.Disposed);
        Assert.Equal(1, resets);
        Assert.True(loop.Request());
        var next = clock.Timers[1];
        old.FireRetired();
        Assert.Equal(2, samples);
        Assert.Equal(1, resets);
        Assert.Equal(TimeSpan.Zero, next.Due);
        next.Fire();
        Assert.Equal(3, samples);
    }

    [Fact]
    public void Disposal_retires_queued_callbacks_and_prevents_restart()
    {
        var clock = new ManualClock();
        int samples = 0;
        using var loop = new MetricsSamplingLoop(() => samples++, () => { }, clock);
        loop.Request();
        var timer = Assert.Single(clock.Timers);
        loop.Dispose();
        Assert.True(timer.Disposed);
        timer.FireRetired();
        Assert.Equal(0, samples);
        Assert.Throws<ObjectDisposedException>(() => { loop.Request(); });
    }
}
