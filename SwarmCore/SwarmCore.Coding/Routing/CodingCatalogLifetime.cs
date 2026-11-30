namespace SwarmCore.Coding.Routing;

/// <summary>Owns catalog reads that borrow providers from one service root.</summary>
public sealed class CodingCatalogLifetime
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _active;
    private Task? _closing;

    public Read Enter(CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing is not null, this);
            var read = new Read(this, CancellationTokenSource.CreateLinkedTokenSource(caller, _stop.Token));
            ++_active;
            return read;
        }
    }

    public Task StopAndDrainAsync()
    {
        lock (_gate)
        {
            if (_active == 0) _drained.TrySetResult();
            return _closing ??= StopAsync();
        }
    }

    private async Task StopAsync()
    {
        try { await _stop.CancelAsync().ConfigureAwait(false); }
        finally
        {
            await _drained.Task.ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    public sealed class Read : IDisposable
    {
        private CodingCatalogLifetime? _owner;
        private readonly CancellationTokenSource _linked;
        internal Read(CodingCatalogLifetime owner, CancellationTokenSource linked) => (_owner, _linked) = (owner, linked);
        public CancellationToken Token => _linked.Token;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            _linked.Dispose();
            lock (owner._gate)
            {
                if (--owner._active == 0 && owner._closing is not null) owner._drained.TrySetResult();
            }
        }
    }
}
