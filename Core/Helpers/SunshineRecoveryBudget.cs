namespace OpenStreamMS.Core.Helpers;

// Bound automatic relaunches without closing the Windows desktop. The caller
// serializes access using the session lifecycle lock and supplies monotonic time.
internal sealed class SunshineRecoveryBudget
{
    internal const int MaxRetries = 3;
    internal const long WindowMilliseconds = 5 * 60 * 1000;
    private readonly Queue<long> _attempts = new();

    internal bool TryRetry(long nowMilliseconds)
    {
        while (_attempts.TryPeek(out var oldest) && nowMilliseconds - oldest >= WindowMilliseconds)
            _attempts.Dequeue();
        if (_attempts.Count >= MaxRetries) return false;
        _attempts.Enqueue(nowMilliseconds);
        return true;
    }

    internal void Reset() => _attempts.Clear();
}
