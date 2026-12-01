namespace OpenStreamMS.Services.Seats;

/// <summary>Exclusive management intent per seat, including asynchronously queued work.
/// No monitor is held during Windows operations or callbacks.</summary>
internal sealed class SeatOperationGate
{
    private readonly object _sync = new();
    private readonly Dictionary<Guid, Lease> _operations = [];
    private bool _closed;

    internal Lease Enter(Guid id)
    {
        lock (_sync)
        {
            if (_closed || _operations.ContainsKey(id))
                throw new InvalidOperationException("The seat has an operation in progress or the service is stopping.");
            var lease = new Lease(this, id);
            _operations.Add(id, lease);
            return lease;
        }
    }

    internal Task WhenIdle(Guid id)
    {
        lock (_sync) return _operations.TryGetValue(id, out var lease) ? lease.Completion : Task.CompletedTask;
    }

    internal Task Close()
    {
        lock (_sync)
        {
            _closed = true;
            return Task.WhenAll(_operations.Values.Select(lease => lease.Completion));
        }
    }

    internal sealed class Lease(SeatOperationGate gate, Guid id) : IDisposable
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Completion => _completion.Task;

        public void Dispose()
        {
            lock (gate._sync)
            {
                if (gate._operations.TryGetValue(id, out var current) && ReferenceEquals(current, this))
                    gate._operations.Remove(id);
                _completion.TrySetResult();
            }
        }
    }
}
