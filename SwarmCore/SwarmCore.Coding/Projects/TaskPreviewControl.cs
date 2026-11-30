using SwarmCore.Abstractions.Computer;

namespace SwarmCore.Coding.Projects;

public enum TaskPreviewOwner { Agent, TakingControl, Human, Returning }
public sealed record TaskPreviewActionReceipt(bool Succeeded, int CompletedActions, bool OutcomeUncertain, string? Error);
public sealed record TaskPreviewControlState(TaskPreviewRun Run, long Epoch, TaskPreviewOwner Owner, bool ActionInFlight, TaskPreviewActionReceipt? LastAction);

public interface ITaskPreviewInputBrowser
{
    Task<ComputerObservation> ObserveInputAsync(TaskPreviewRun run, TaskPreviewViewport viewport,
        Func<CancellationToken, Task> authorize, CancellationToken ct);
    Task<ComputerActionResult> ActInputAsync(TaskPreviewRun run, ComputerActionBatch batch,
        Func<CancellationToken, Task> authorize, Action<ComputerAction> beforeInput, CancellationToken ct);
}

/// <summary>One live run's input ownership. Handoff fences new posts immediately and settles the admitted gesture first.</summary>
public sealed class TaskPreviewInputOwnership(TaskPreviewRun run)
{
    private readonly object _gate = new();
    private long _epoch = 1;
    private TaskPreviewOwner _owner = TaskPreviewOwner.Agent;
    private bool _closed;
    private Lease? _active;
    private ComputerObservation? _observation;
    private TaskPreviewActionReceipt? _last;
    private TaskCompletionSource _changed = NewSignal();

    public TaskPreviewControlState State { get { lock (_gate) return Snapshot(); } }
    private TaskPreviewControlState Snapshot() => new(run, _epoch, _owner, _active?.IsAction == true, _last);
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void Wake()
    {
        var previous = _changed; _changed = NewSignal(); previous.TrySetResult();
    }

    public async Task<long> WaitForAgentAsync(CancellationToken ct, TaskPreviewWaitProgress? waitProgress = null)
    {
        while (true)
        {
            Task waiting;
            bool waitingForPerson;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_owner == TaskPreviewOwner.Agent) return _epoch;
                waiting = _changed.Task;
                waitingForPerson = _owner == TaskPreviewOwner.Human;
            }
            if (waitingForPerson && waitProgress is not null)
                await waitProgress.WaitForChangeAsync(waiting, ct).ConfigureAwait(false);
            else
                await waiting.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public Task<TaskPreviewControlState> TransferAsync(TaskPreviewOwner from, long epoch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task wait;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (from is not (TaskPreviewOwner.Agent or TaskPreviewOwner.Human) || _owner != from || _epoch != epoch)
                throw new InvalidOperationException("Preview control changed. Check who has control.");
            _owner = from == TaskPreviewOwner.Agent ? TaskPreviewOwner.TakingControl : TaskPreviewOwner.Returning;
            _epoch++; _observation = null;
            if (_active is null) FinishTransfer();
            wait = _active?.Finished.Task ?? Task.CompletedTask;
            Wake();
        }
        return AfterDrainAsync(wait, ct);
    }

    private async Task<TaskPreviewControlState> AfterDrainAsync(Task wait, CancellationToken ct)
    {
        await wait.WaitAsync(ct).ConfigureAwait(false);
        lock (_gate) { ObjectDisposedException.ThrowIf(_closed, this); return Snapshot(); }
    }

    private void FinishTransfer()
    {
        if (_owner == TaskPreviewOwner.TakingControl) _owner = TaskPreviewOwner.Human;
        else if (_owner == TaskPreviewOwner.Returning) _owner = TaskPreviewOwner.Agent;
    }

    public Lease Begin(TaskPreviewOwner actor, long epoch, string? observationId = null)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_owner != actor || _epoch != epoch || actor is not (TaskPreviewOwner.Agent or TaskPreviewOwner.Human))
                throw new InvalidOperationException("Preview control changed. Observe again when you have control.");
            if (_active is not null) throw new InvalidOperationException("Another preview operation is in progress.");
            if (observationId is not null && (observationId.Length == 0 || _observation?.ObservationId != observationId))
                throw new InvalidOperationException("The preview observation is stale. Observe again before acting.");
            var lease = new Lease(this, epoch, observationId is not null, _observation);
            _observation = null; // Consume the frame before dispatch, including if the response is lost.
            return _active = lease;
        }
    }

    public sealed class Lease : IDisposable
    {
        private readonly TaskPreviewInputOwnership _control;
        internal Lease(TaskPreviewInputOwnership control, long epoch, bool action, ComputerObservation? previous)
            => (_control, Epoch, IsAction, Previous) = (control, epoch, action, previous);
        public long Epoch { get; }
        internal bool IsAction { get; }
        public ComputerObservation? Previous { get; }
        internal TaskCompletionSource Finished { get; } = NewSignal();
        public void Check()
        {
            lock (_control._gate)
                if (_control._closed || _control._active != this || _control._epoch != Epoch)
                    throw new InvalidOperationException("Preview input ownership changed.");
        }
        public void Complete(ComputerObservation? observation, TaskPreviewActionReceipt? receipt = null)
        {
            lock (_control._gate)
            {
                if (_control._active != this) return;
                if (_control._epoch == Epoch && !_control._closed) _control._observation = observation;
                if (receipt is not null) _control._last = receipt;
                _control._active = null;
                _control.FinishTransfer();
                Finished.TrySetResult();
                _control.Wake();
            }
        }
        public void Dispose() => Complete(null);
    }

    public Task Close()
    {
        lock (_gate) { _closed = true; _observation = null; _epoch++; Wake(); return _active?.Finished.Task ?? Task.CompletedTask; }
    }
}
