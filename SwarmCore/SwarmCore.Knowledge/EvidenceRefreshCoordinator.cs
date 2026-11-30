namespace SwarmCore.Knowledge;

/// <summary>
/// Coalesces concurrent refreshes within a host-owned profile. A wider refresh
/// satisfies narrower callers; a wider caller waits for a running narrow pass
/// before starting its own. Only active work is retained. Hosts own scopes,
/// authorization, persistence and the meaning of the requested breadth.
/// </summary>
public sealed class EvidenceRefreshCoordinator<TKey, TResult> where TKey : notnull
{
    private sealed record Flight(int Breadth, TaskCompletionSource<TResult> Completion);
    private sealed class Entry
    {
        public int Callers;
        public Flight? Current;
    }
    private readonly Dictionary<TKey, Entry> entries = new();
    private readonly object gate = new();

    public async Task<TResult> RunAsync(TKey key, int breadth,
        Func<CancellationToken, Task<TResult>> refresh, CancellationToken ct = default)
    {
        Entry entry;
        lock (gate)
        {
            if (!entries.TryGetValue(key, out entry!)) entries.Add(key, entry = new());
            entry.Callers++;
        }
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                Flight flight;
                bool owner;
                lock (gate)
                {
                    owner = entry.Current is null || entry.Current.Completion.Task.IsCanceled
                        || (entry.Current.Completion.Task.IsCompletedSuccessfully && entry.Current.Breadth < breadth);
                    if (owner) entry.Current = new(breadth, new(TaskCreationOptions.RunContinuationsAsynchronously));
                    flight = entry.Current!;
                }
                if (owner)
                {
                    // The owner stays awaited until its callback exits, keeping
                    // scoped repositories alive through cancellation and cleanup.
                    try { flight.Completion.TrySetResult(await refresh(ct).ConfigureAwait(false)); }
                    catch (OperationCanceledException ex) { flight.Completion.TrySetCanceled(ex.CancellationToken); }
                    catch (Exception ex) { flight.Completion.TrySetException(ex); }
                    return await flight.Completion.Task.ConfigureAwait(false);
                }
                try
                {
                    var result = await flight.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
                    if (flight.Breadth >= breadth) return result;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Another caller's cancellation does not cancel this intent.
                }
            }
        }
        finally
        {
            // Retain the completed pass until all concurrent callers consume it,
            // including callers waiting for a wider pass. No persistent cache.
            lock (gate)
                if (--entry.Callers == 0) entries.Remove(key);
        }
    }
}
