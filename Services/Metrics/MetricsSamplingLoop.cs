namespace OpenStreamMS.Services.Metrics;

/// <summary>Owns a single demand-driven sampling timer and drains collection before disposal.</summary>
internal sealed class MetricsSamplingLoop(Action sample, Action idle, TimeProvider? timeProvider = null) : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan IdleStop = TimeSpan.FromSeconds(20);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _state = new();
    private readonly object _collection = new();
    private ITimer? _timer;
    private object? _run;
    private long _lastRequest;
    private bool _disposed;

    /// <returns>True if a new sampling run was started.</returns>
    public bool Request()
    {
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _lastRequest = _clock.GetTimestamp();
            if (_timer is not null) return false;
            var run = new object();
            // Publish ownership before arming the first callback.
            _timer = _clock.CreateTimer(Collect, run, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _run = run;
            _timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            return true;
        }
    }

    private void Collect(object? run)
    {
        lock (_collection)
        {
            bool stopped;
            lock (_state)
            {
                if (_disposed || !ReferenceEquals(run, _run)) return;
                stopped = _clock.GetElapsedTime(_lastRequest) > IdleStop;
                if (stopped) StopTimer();
            }
            if (stopped)
            {
                // Reset baselines before another run can begin collecting.
                idle();
                return;
            }
            try { sample(); }
            finally
            {
                lock (_state)
                {
                    // One-shot: no backlog of periodic callbacks during slow collection.
                    if (!_disposed && ReferenceEquals(run, _run))
                        _timer!.Change(Interval, Timeout.InfiniteTimeSpan);
                }
            }
        }
    }

    // Caller holds _state. Retire the identity before disposing the timer.
    private void StopTimer()
    {
        _run = null;
        _timer?.Dispose();
        _timer = null;
    }

    public void Dispose()
    {
        lock (_state)
        {
            _disposed = true;
            StopTimer();
        }
        // Do not hold _state while waiting for the collector's finally block.
        lock (_collection) { }
    }
}
