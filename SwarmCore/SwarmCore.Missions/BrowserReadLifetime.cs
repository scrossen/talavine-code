using System.Diagnostics;

namespace SwarmCore.Missions;

public enum BrowserReadPhase { Attachment, Layout, Scale, Screenshot, Text, Validation, CredentialFocus, DocumentReady, Cleanup }

[Flags]
public enum BrowserLayoutChangeKind
{
    None = 0, Document = 1, Viewport = 2, VisibleNodes = 4, Geometry = 8,
    Interaction = 16, Labels = 32, Unknown = 64
}

/// <summary>Contains no page content, URL, endpoint or exception message.</summary>
public sealed record BrowserReadDiagnostic(BrowserReadPhase Phase, string ExceptionType, TimeSpan Elapsed)
{
    public BrowserLayoutChangeKind LayoutChanges { get; init; }
}

/// <summary>
/// Owns reads for one automation generation. Abandonment disconnects only resources supplied by
/// the owner, never a borrowed page. The original failure wins over cleanup failures. A generation
/// remains quarantined until its exact operations and cleanup settle, and is never reused.
/// The abort callback must synchronously invalidate evidence and stop accepting automation work,
/// then return its asynchronous cleanup task. Blocking disposal belongs on that task's worker.
/// </summary>
public sealed class BrowserReadLifetime(Func<Task> abort, TimeSpan cleanupTimeout,
    Action<BrowserReadDiagnostic>? diagnostic = null)
{
    private readonly object gate = new();
    private readonly HashSet<Task> pending = [];
    private Task? cleanup;
    private bool abandoned, cleanupFailed;
    public bool IsAbandoned { get { lock (gate) return abandoned; } }
    public bool IsQuiescent { get { lock (gate) return cleanup?.IsCompleted == true && !cleanupFailed; } }
    public Task CleanupCompletion { get { lock (gate) return cleanup ?? Task.CompletedTask; } }
    internal void RecordFailure(BrowserReadPhase phase, Exception exception, TimeSpan elapsed,
        BrowserLayoutChangeKind layoutChanges = BrowserLayoutChangeKind.None)
        => Report(phase, exception, elapsed, layoutChanges);

    public async Task<T> RunAsync<T>(BrowserReadPhase phase, Func<Task<T>> start,
        TimeSpan timeout, CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        Task<T>? operation = null;
        try
        {
            lock (gate)
            {
                if (abandoned) throw new IOException("This browser automation generation was abandoned; obtain a fresh observation.");
                ct.ThrowIfCancellationRequested();
                operation = start();
                pending.Add(operation);
            }
            return await operation.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            Report(phase, ex, elapsed.Elapsed);
            var completion = Abandon();
            try { await completion.WaitAsync(cleanupTimeout).ConfigureAwait(false); }
            catch (TimeoutException cleanupError) { Report(BrowserReadPhase.Cleanup, cleanupError, elapsed.Elapsed); }
            // Abandon observes every cleanup/read exception and never replaces this exception.
            throw;
        }
        catch (Exception ex)
        {
            Report(phase, ex, elapsed.Elapsed);
            throw;
        }
        finally
        {
            if (operation?.IsCompleted == true)
                lock (gate) pending.Remove(operation);
        }
    }

    public async Task WaitForCleanupAsync(TimeSpan timeout, CancellationToken ct)
    {
        Task completion;
        lock (gate) completion = cleanup ?? Task.CompletedTask;
        try { await completion.WaitAsync(timeout, ct).ConfigureAwait(false); }
        catch (TimeoutException)
        { throw new IOException("Previous browser automation is still disconnecting; no replacement was started."); }
        lock (gate)
            if (cleanupFailed) throw new IOException("Previous browser automation could not disconnect safely; no replacement was started.");
    }

    private Task Abandon()
    {
        TaskCompletionSource completion;
        Task[] operations;
        lock (gate)
        {
            if (cleanup is not null) return cleanup;
            abandoned = true;
            operations = pending.ToArray();
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            cleanup = completion.Task;
        }
        // The owner invalidates evidence before this method returns its first incomplete task.
        _ = FinishAsync(operations, completion);
        return completion.Task;
    }

    private async Task FinishAsync(Task[] operations, TaskCompletionSource completion)
    {
        var elapsed = Stopwatch.StartNew();
        try
        {
            try { await abort().ConfigureAwait(false); }
            catch (Exception ex)
            {
                lock (gate) cleanupFailed = true;
                Report(BrowserReadPhase.Cleanup, ex, elapsed.Elapsed);
            }
            foreach (var operation in operations)
            {
                try { await operation.ConfigureAwait(false); }
                catch { /* Observe the exact original operation; its caller retains the failure. */ }
                lock (gate) pending.Remove(operation);
            }
        }
        finally { completion.TrySetResult(); }
    }

    private void Report(BrowserReadPhase phase, Exception ex, TimeSpan elapsed,
        BrowserLayoutChangeKind layoutChanges = BrowserLayoutChangeKind.None)
    {
        try { diagnostic?.Invoke(new(phase, ex.GetType().Name, elapsed) { LayoutChanges = layoutChanges }); }
        catch { /* Diagnostics cannot replace an original failure or action envelope. */ }
    }
}
