namespace SwarmCore.Mcp.OAuth;

/// <summary>Keep polling while independent reads from earlier batches execute.
/// Writes remain ordered barriers across batches. The host owns authority checks,
/// per-request failure reporting, cancellation and draining at shutdown.</summary>
public sealed class RemoteReadDispatcher(int concurrency) : IAsyncDisposable
{
    private readonly SemaphoreSlim slots = new(concurrency > 0 ? concurrency : throw new ArgumentOutOfRangeException(nameof(concurrency)));
    private readonly List<Task> reads = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> active = new(StringComparer.Ordinal);
    private Task barrier = Task.CompletedTask;

    // Called by one polling loop. Work itself runs away from that loop/dispatcher.
    public void Enqueue<T>(IEnumerable<T> requests, Func<T, bool> isReadOnly,
        Func<T, CancellationToken, Task> execute, CancellationToken ct, Func<T, string>? requestIdentity = null)
    {
        reads.RemoveAll(t => t.IsCompletedSuccessfully);
        foreach (var request in requests)
        {
            ct.ThrowIfCancellationRequested();
            var independent = isReadOnly(request);
            var identity = requestIdentity?.Invoke(request);
            if (identity is not null && !active.TryAdd(identity, 0)) continue;
            var preceding = independent ? barrier : Task.WhenAll(reads.Append(barrier));
            var task = Task.Run(async () =>
            {
                try
                {
                    await preceding.WaitAsync(ct);
                    await slots.WaitAsync(ct);
                    try { await execute(request, ct); }
                    finally { slots.Release(); }
                }
                finally { if (identity is not null) active.TryRemove(identity, out _); }
            });
            if (independent) reads.Add(task);
            else { barrier = task; reads.Clear(); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await Task.WhenAll(reads.Append(barrier)); }
        finally { slots.Dispose(); }
    }
}
