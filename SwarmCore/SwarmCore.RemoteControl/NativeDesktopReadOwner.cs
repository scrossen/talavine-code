using System.Diagnostics;

namespace SwarmCore.RemoteControl;

/// <summary>Sanitized lifetime evidence. It never contains control values, native errors, or read results.</summary>
public sealed record NativeDesktopReadStatus(long Generation, string State, long? OperationId, bool Pending,
    bool NeedsFreshObservation, string? TerminalKind);

internal sealed record NativeDesktopReadResult<T>(T Value, string InstancePrefix, long Generation, long OperationId);

/// <summary>A caller-side read budget. Expiry cancels consumption, not a native COM/AX call.</summary>
public interface INativeDesktopReadScope
{
    IDisposable BeginReadScope(TimeSpan timeout, CancellationToken cancellationToken = default, bool observation = false);
    void CompleteObservation();
    NativeDesktopReadStatus NativeReadStatus { get; }
}

/// <summary>
/// An outer-host desktop resource owner. One native adapter and one background read worker survive provider reloads.
/// A timed-out read and its cleanup retain the only slot until they actually finish. No caller/session callback runs
/// on this worker. This bounds caller waits; it cannot terminate a hung native call or guarantee resource reclamation.
/// </summary>
public sealed class NativeDesktopReadOwner : IDisposable
{
    private readonly object gate = new();
    private readonly AutoResetEvent wake = new(false);
    private readonly Func<IDesktopAutomation> create;
    private readonly string identity = Guid.NewGuid().ToString("N");
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IDesktopAutomation? inner;
    private Thread? worker;
    private ReadWork? pending;
    private bool mutation;
    private bool closing;
    private bool retiring;
    private bool workerStopped;
    private bool needsObservation;
    private long generation = 1;
    private long serial;
    private string? terminal;
    internal Action? BeforeReadStart { get; set; } // Deterministic scheduler barrier; never supplied by hosts.

    public NativeDesktopReadOwner(Func<IDesktopAutomation> create, TimeSpan? readTimeout = null)
    {
        this.create = create ?? throw new ArgumentNullException(nameof(create));
        ReadTimeout = readTimeout ?? TimeSpan.FromSeconds(5);
        if (ReadTimeout <= TimeSpan.Zero || ReadTimeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(readTimeout));
    }

    public TimeSpan ReadTimeout { get; }
    /// <summary>Completes only after the original work and same-worker retirement finish; disposal never waits on it.</summary>
    public Task Completion => closed.Task;
    public NativeDesktopReadStatus Status
    {
        get
        {
            lock (gate) return new(generation, closing && closed.Task.IsCompleted ? "closed" : retiring ? "retiring"
                : pending is { Expired: true } ? "quarantined" : pending is not null ? "reading"
                : mutation ? "mutating" : closing ? "closing" : needsObservation ? "observation-required" : "ready",
                pending?.Id, pending is not null || retiring || mutation, needsObservation, terminal);
        }
    }

    public IDesktopAutomation CreateLease(Func<string?>? unavailableReason = null)
    {
        lock (gate) ObjectDisposedException.ThrowIf(closing, this);
        return new OwnedDesktopAutomation(this, unavailableReason);
    }

    private static DesktopAutomationException Unavailable() => new(
        "A native desktop read or its retirement is still owned. No further input was sent; observe again after it finishes.", FailureCategories.AppBusy);

    private void StartWorker()
    {
        if (worker is not null) return;
        worker = new Thread(Run) { IsBackground = true, Name = "SwarmCore owned native desktop reads" };
        if (ExecutionContext.IsFlowSuppressed()) worker.Start();
        else { using var flow = ExecutionContext.SuppressFlow(); worker.Start(); }
    }

    internal NativeDesktopReadResult<T> Read<T>(Func<IDesktopAutomation, T> read, long deadline, CancellationToken cancellationToken, bool observation)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ReadWork<T> work;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            if (pending is not null || retiring || mutation) throw Unavailable();
            if (Stopwatch.GetTimestamp() >= deadline) throw ReadExpired();
            work = new(++serial, generation, deadline, cancellationToken, read);
            pending = work;
            StartWorker();
            wake.Set();
        }
        using var cancelled = cancellationToken.Register(() => Expire(work, "cancelled"));
        var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline);
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        if (!work.Completion.Task.Wait(remaining)) Expire(work, "timeout");
        // Consume under the same small state lock as timeout/retirement. A late completion can never win this race.
        lock (gate)
        {
            if (cancellationToken.IsCancellationRequested || closing || work.Expired
                || Stopwatch.GetTimestamp() >= deadline || work.FinishedAt >= deadline)
            {
                ExpireLocked(work, cancellationToken.IsCancellationRequested ? "cancelled" : "timeout");
                if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                throw ReadExpired();
            }
            if (!work.NativeCompleted) { ExpireLocked(work, "timeout"); throw ReadExpired(); }
            pending = null;
            terminal = work.Failure is null ? "completed" : "failed";
            wake.Set();
            // The native exception stays on this original call, never in lifetime diagnostics.
            work.Failure?.Throw();
            return new(work.Result!, identity + ":" + work.Generation + ":", work.Generation, work.Id);
        }
    }

    private static DesktopAutomationException ReadExpired() => new(
        "The native desktop read exceeded its consumption deadline. Its original work remains owned; no remaining input was sent.", FailureCategories.Timeout);

    private void Expire(ReadWork work, string kind) { lock (gate) ExpireLocked(work, kind); }
    private void ExpireLocked(ReadWork work, string kind)
    {
        if (!ReferenceEquals(pending, work)) return;
        work.Expired = true;
        work.ExpiryKind = kind;
        needsObservation = true;
        work.Completion.TrySetResult(); // Wake the caller without disposing anything used by the native worker.
        if (!workerStopped) wake.Set();
    }

    internal T Mutate<T>(Func<IDesktopAutomation, T> action, long deadline, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Creation also belongs to the read worker, even when a caller's first request is a mutation.
        if (Volatile.Read(ref inner) is null)
            Read(static _ => true, Math.Min(deadline, Deadline(ReadTimeout)), cancellationToken, observation: false);
        IDesktopAutomation target;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (Stopwatch.GetTimestamp() >= deadline) throw ReadExpired();
            if (pending is not null || retiring || mutation) throw Unavailable();
            if (needsObservation) throw new DesktopAutomationException(
                "The previous native read was retired. Make a fresh explicit control observation before sending new input.", FailureCategories.OsRefused);
            mutation = true;
            target = inner!;
        }
        try { return action(target); }
        finally { lock (gate) { mutation = false; wake.Set(); } }
    }

    internal string Decode(string instance)
    {
        lock (gate)
        {
            var prefix = identity + ":" + generation + ":";
            if (!instance.StartsWith(prefix, StringComparison.Ordinal))
                throw new DesktopAutomationException("The observed native instance belongs to a retired desktop generation.", FailureCategories.ControlGone);
            return instance[prefix.Length..];
        }
    }

    internal void CompleteObservation(long epoch, long deadline, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!closing && !retiring && pending is null && !mutation && generation == epoch
                && !cancellationToken.IsCancellationRequested && Stopwatch.GetTimestamp() < deadline)
                needsObservation = false;
        }
    }

    internal static long Deadline(TimeSpan timeout) => Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);

    private void Run()
    {
        try
        {
            while (true)
            {
                wake.WaitOne();
                ReadWork? work;
                lock (gate)
                {
                    work = pending;
                    if (mutation) continue;
                    if (work is null && !closing) continue;
                }
                if (work is { NativeCompleted: false })
                {
                    BeforeReadStart?.Invoke();
                    bool admitted;
                    lock (gate)
                    {
                        admitted = !closing && !work.Expired && !work.Cancellation.IsCancellationRequested
                            && Stopwatch.GetTimestamp() < work.Deadline;
                        if (admitted) work.Started = true;
                        else ExpireLocked(work, "timeout");
                    }
                    if (admitted)
                    {
                        try { inner ??= create(); work.Execute(inner); }
                        catch (Exception ex) { work.Failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
                    }
                    lock (gate)
                    {
                        work.FinishedAt = Stopwatch.GetTimestamp();
                        work.NativeCompleted = true;
                        if (work.FinishedAt >= work.Deadline) ExpireLocked(work, "timeout");
                        work.Completion.TrySetResult();
                    }
                }
                lock (gate)
                {
                    if (mutation) continue;
                    if (!closing && (pending is null || !pending.Expired)) continue;
                    // The caller can consume one read and enqueue/expire another before this lock.
                    // Retirement and diagnostics belong to the currently reserved operation.
                    work = pending;
                    retiring = true;
                }
                // Same owned worker retires the exact inner only after the original native call returned.
                // A blocked native Dispose remains owned here; no replacement worker/inner can be admitted.
                try { (inner as IDisposable)?.Dispose(); }
                catch
                {
                    // Retain the exact failed resource owner. Never recreate against unresolved native cleanup.
                    lock (gate) terminal = "retirement-failed";
                    return;
                }
                inner = null;
                lock (gate)
                {
                    terminal = work is null ? "disposed" : !work.Started ? "expired-before-start"
                        : work.Failure is not null ? "late-failure" : "late-completion";
                    pending = null;
                    retiring = false;
                    needsObservation = true;
                    generation++;
                    if (closing) return;
                }
            }
        }
        finally
        {
            lock (gate)
            {
                workerStopped = true;
                if (!retiring) closed.TrySetResult(); // Failed cleanup remains explicitly unresolved and retained.
                wake.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (closing) return;
            closing = true;
            if (pending is { } work) ExpireLocked(work, "disposed");
            if (worker is null) { closed.TrySetResult(); workerStopped = true; wake.Dispose(); return; }
            if (workerStopped) return;
            wake.Set();
        }
    }

    private abstract class ReadWork(long id, long generation, long deadline, CancellationToken cancellation)
    {
        public long Id { get; } = id;
        public long Generation { get; } = generation;
        public long Deadline { get; } = deadline;
        public CancellationToken Cancellation { get; } = cancellation;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Expired;
        public string? ExpiryKind;
        public bool NativeCompleted;
        public bool Started;
        public long FinishedAt;
        public System.Runtime.ExceptionServices.ExceptionDispatchInfo? Failure;
        public abstract void Execute(IDesktopAutomation target);
    }

    private sealed class ReadWork<T>(long id, long generation, long deadline, CancellationToken cancellation, Func<IDesktopAutomation, T> read)
        : ReadWork(id, generation, deadline, cancellation)
    {
        public T? Result;
        public override void Execute(IDesktopAutomation target) => Result = read(target);
    }
}
