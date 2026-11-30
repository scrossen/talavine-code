namespace SwarmCore.Coding;

/// <summary>
/// Coordinates work admission with an idle runtime replacement. Reservations cover asynchronous
/// starts before their ordinary busy state is published. A replacement never holds this lock
/// while inspecting host state, awaiting I/O, notifying listeners or disposing processes.
/// </summary>
public sealed class RuntimeWorkAdmission
{
    private readonly object _gate = new();
    private int _reservations, _waiting;
    private bool _changing, _committed;
    private TaskCompletionSource _changeEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _revision, _generation;
    public event Action? ActivityChanged;
    public bool HasReservations { get { lock (_gate) return _reservations != 0 || _waiting != 0; } }
    public long Revision { get { lock (_gate) return _revision; } }

    public IDisposable? TryEnter()
    {
        lock (_gate)
        {
            if (!_changing) return EnterUnlocked();
            _revision++; // A start arriving before retirement wins, even if its caller must queue.
        }
        NotifyActivity();
        return null;
    }

    /// <summary>Async starts wait through commit/rollback; a pre-commit start vetoes retirement.</summary>
    public async ValueTask<IDisposable> EnterAsync(CancellationToken ct = default)
    {
        Task changed;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!_changing) return EnterUnlocked();
            _waiting++;
            _revision++;
            changed = _changeEnded.Task;
        }
        NotifyActivity();
        try { await changed.WaitAsync(ct).ConfigureAwait(false); }
        catch
        {
            lock (_gate) _waiting--;
            NotifyActivity();
            throw;
        }
        lock (_gate)
        {
            // Waiters prevent another replacement between release and admission.
            _waiting--;
            return EnterUnlocked();
        }
    }

    private IDisposable EnterUnlocked()
    {
        _reservations++;
        _revision++;
        return new Lease(() =>
        {
            lock (_gate) _reservations--;
            NotifyActivity();
        });
    }

    /// <summary>After preparation, new or still-admitting work wins over this replacement.</summary>
    public ChangeLease? TryBeginChange(long expectedRevision)
    {
        long generation;
        lock (_gate)
        {
            if (_changing || _reservations != 0 || _waiting != 0 || _revision != expectedRevision) return null;
            _changing = true;
            _committed = false;
            generation = ++_generation;
            _changeEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        return new ChangeLease(this, expectedRevision, generation);
    }

    public sealed class ChangeLease : IDisposable
    {
        private RuntimeWorkAdmission? _owner;
        private readonly long _revision, _generation;
        internal ChangeLease(RuntimeWorkAdmission owner, long revision, long generation) { _owner = owner; _revision = revision; _generation = generation; }
        public bool IsCommittedFor(RuntimeWorkAdmission owner)
        {
            lock (owner._gate) return ReferenceEquals(Volatile.Read(ref _owner), owner) && owner._changing
                && owner._committed && owner._generation == _generation;
        }
        /// <summary>The linearization point immediately before the first destructive operation.</summary>
        public bool TryCommit()
        {
            if (_owner is not { } owner) return false;
            lock (owner._gate)
            {
                if (!ReferenceEquals(Volatile.Read(ref _owner), owner) || !owner._changing || owner._committed
                    || owner._generation != _generation || owner._revision != _revision) return false;
                owner._committed = true;
                return true;
            }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is not { } owner) return;
            TaskCompletionSource ended;
            lock (owner._gate) { owner._changing = false; ended = owner._changeEnded; }
            // Releasing the change itself is not a retry trigger.
            ended.TrySetResult();
        }
    }

    /// <summary>Lifecycle only; output/progress notifications must not call this.</summary>
    public void NotifyActivity()
    {
        // Retiring a runtime can remove its finished shell records. That is part of
        // this apply, not a fresh reason to spin if retirement itself reports failure.
        // Incoming async work remains counted as waiting and notifies on admission/end.
        lock (_gate) if (_changing && _committed) return;
        foreach (var listener in ActivityChanged?.GetInvocationList() ?? [])
            try { ((Action)listener)(); } catch { /* A view cannot strand another activity owner. */ }
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
