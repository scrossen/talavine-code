using System.Diagnostics;

namespace SwarmCore.Missions;

/// <summary>Retains exact cleanup work after its caller's bounded observation ends. A failed
/// cleanup remains quarantined: completion of a throwing wrapper does not prove resource release.</summary>
public static class BrowserCleanupQuarantine
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Dictionary<Task, object?>> Scopes = new(StringComparer.Ordinal);

    public static void Track(string scope, Task work, object? retainedOwner = null)
    {
        lock (Gate)
        {
            if (!Scopes.TryGetValue(scope, out var tasks)) Scopes[scope] = tasks = [];
            if (!tasks.TryGetValue(work, out var owner) || owner is null) tasks[work] = retainedOwner;
        }
        _ = work.ContinueWith(completed =>
        {
            _ = completed.Exception;
            if (!completed.IsCompletedSuccessfully) return;
            lock (Gate)
                if (Scopes.TryGetValue(scope, out var tasks))
                {
                    tasks.Remove(completed);
                    if (tasks.Count == 0) Scopes.Remove(scope);
                }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public static async Task WaitAsync(string scope, TimeSpan timeout, CancellationToken ct = default)
    {
        Task[] pending;
        lock (Gate) pending = Scopes.TryGetValue(scope, out var tasks) ? tasks.Keys.ToArray() : [];
        var elapsed = Stopwatch.StartNew();
        foreach (var task in pending)
        {
            try
            {
                var remaining = timeout - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero) throw new TimeoutException();
                await task.WaitAsync(remaining, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                throw new IOException("Previous browser automation cleanup has not been verified; no replacement was started.");
            }
        }
    }
}
