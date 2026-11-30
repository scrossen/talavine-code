namespace SwarmCore.Knowledge;

/// <summary>A host detected changed original inputs during a review.</summary>
public sealed class EvidenceChangedException(string message) : InvalidOperationException(message) { }

/// <summary>Bound model requests and resident work, never the number of sources or passes.
/// Hosts supply current authority, source loading, cache, model calls and verified persistence.</summary>
public static class EvidenceReviewPipeline
{
    /// <summary>Recheck a host-owned version key after each pass. Changed inputs
    /// start a new verified pass; a stable incomplete result remains explicit.</summary>
    public static async Task<TResult> RefreshUntilStableAsync<TState, TResult>(
        Func<CancellationToken, Task<TState>> readState,
        Func<CancellationToken, Task<TResult>> review,
        Action? onChanged = null, CancellationToken ct = default,
        Func<TResult, bool>? requiresRefresh = null)
    {
        ArgumentNullException.ThrowIfNull(readState);
        ArgumentNullException.ThrowIfNull(review);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var before = await readState(ct);
            var result = await review(ct);
            var after = await readState(ct);
            ct.ThrowIfCancellationRequested();
            if (EqualityComparer<TState>.Default.Equals(before, after)
                && requiresRefresh?.Invoke(result) != true) return result;
            onChanged?.Invoke();
        }
    }

    /// <summary>Resource deferral is not an evidence gap. The host identifies
    /// retryable admission/preemption failures; source/model validation failures
    /// still propagate. There is no attempt quota, and cancellation stops waiting.</summary>
    public static async Task<T> AwaitCapacityAsync<T>(Func<Task<T>> operation,
        Func<Exception, bool> deferred, Action<Exception>? onDeferred = null,
        TimeSpan? retryDelay = null, CancellationToken ct = default)
    {
        var delay = retryDelay ?? TimeSpan.FromSeconds(1);
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retryDelay));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return await operation(); }
            catch (Exception ex) when (deferred(ex))
            {
                ct.ThrowIfCancellationRequested();
                onDeferred?.Invoke(ex);
                await Task.Delay(delay, ct);
            }
        }
    }

    public static Task RunAsync<T>(IAsyncEnumerable<T> source, Func<T, int> weight,
        int requestCapacity, int concurrency, Func<IReadOnlyList<T>, CancellationToken, Task> review,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(concurrency);
        return Parallel.ForEachAsync(Batches(source, weight, requestCapacity, ct),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct },
            async (batch, token) => await review(batch, token));
    }

    private static async IAsyncEnumerable<IReadOnlyList<T>> Batches<T>(IAsyncEnumerable<T> source,
        Func<T, int> weight, int capacity,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var batch = new List<T>();
        long size = 0;
        await foreach (var item in source.WithCancellation(ct))
        {
            var next = Math.Max(1, weight(item));
            if (batch.Count > 0 && size + next > capacity)
            {
                yield return batch.ToArray();
                batch.Clear(); size = 0;
            }
            batch.Add(item); size += next;
        }
        if (batch.Count > 0) yield return batch.ToArray();
    }
}
