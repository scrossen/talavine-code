using SwarmCore.Coding.Ide;

namespace SwarmCore.Coding.TaskControl;

public interface ILocalTaskDebugger { TaskDebuggerSession Debugger { get; } }
public sealed record TaskDebugBreakpoint(string Path, int Line, string SourceHash);
public sealed record TaskDebugFrame(string Path, int Line, int Column);
public sealed record TaskDebugDiagnostic(string Path, int Line, string Severity);
public sealed record TaskDebugBegin(int Version, string Operation, TaskControlBinding Binding, long Epoch,
    string ConfigurationName, string ConfigurationHash, TaskDebugBreakpoint Breakpoint);
public sealed record TaskDebugLaunch(long Epoch, Guid LaunchId);
public sealed record TaskDebugEvent(int Version, string Operation, TaskControlBinding Binding, long Epoch, Guid LaunchId,
    string? SessionId, long Sequence, string Kind, string? Reason = null, TaskDebugFrame[]? Frames = null,
    TaskDebugDiagnostic[]? Diagnostics = null, long? PausedSequence = null);
public sealed record TaskDebugStatus(long Epoch, string State, string? ConfigurationName, string? SessionId, long Sequence,
    string? Reason, TaskDebugBreakpoint? Breakpoint, IReadOnlyList<TaskDebugFrame> Frames, IReadOnlyList<TaskDebugDiagnostic> Diagnostics,
    DateTimeOffset? ObservedAt, DateTimeOffset? LastConfirmedAt);
public sealed record TaskDebugObservation(string State, long Epoch, long Sequence, DateTimeOffset ObservedAt,
    DateTimeOffset LastConfirmedAt, IReadOnlyList<TaskDebugFrame> Frames, IReadOnlyList<TaskDebugDiagnostic> Diagnostics);

/// <summary>A single editor observation, scoped to one task owner. No admission or observation is replayed after restart.</summary>
public sealed class TaskDebuggerSession(TaskControlBinding binding, Func<CancellationToken, Task> validateOwner,
    Func<CancellationToken, Task<bool>> currentCheckoutReadGrant, TimeProvider? clock = null)
{
    private readonly object _gate = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly string _checkoutIdentity = TaskCreationIdentity.Capture(binding.Checkout);
    private TaskDebugStatus _status = new(0, "idle", null, null, 0, null, null, [], [], null, null);
    private Guid? _launch;
    private bool _closed;
    private long _lastEvent;
    private long _pauseSequence;
    private (long Epoch, long Sequence)? _revokedPause;

    public TaskControlBinding Binding => binding;

    public async Task<TaskDebugStatus> StatusAsync(TaskControlBinding expected, CancellationToken ct)
    {
        await ValidateOwnerAsync(expected, ct).ConfigureAwait(false);
        lock (_gate) { CheckAlive(); return _status; }
    }

    public async Task<TaskDebugLaunch> BeginAsync(TaskDebugBegin request, CancellationToken ct)
    {
        await ValidateOwnerAsync(request.Binding, ct).ConfigureAwait(false);
        lock (_gate) CheckBegin(request.Epoch);
        await TaskDebuggerReview.ValidateAsync(binding.Checkout, request, ct).ConfigureAwait(false);
        await ValidateOwnerAsync(request.Binding, ct).ConfigureAwait(false);
        lock (_gate)
        {
            CheckBegin(request.Epoch);
            _status = new(checked(request.Epoch + 1), "launching", request.ConfigurationName, null, 0, null, request.Breakpoint, [], [], null, null);
            _lastEvent = _clock.GetTimestamp();
            _launch = Guid.NewGuid();
            return new(_status.Epoch, _launch.Value);
        }
    }

    public async Task<TaskDebugStatus> ObserveAsync(TaskDebugEvent e, CancellationToken ct)
    {
        var received = _clock.GetTimestamp();
        var receivedAt = _clock.GetUtcNow();
        await ValidateOwnerAsync(e.Binding, ct).ConfigureAwait(false);
        TaskDebugBreakpoint point;
        lock (_gate)
        {
            CheckAlive();
            if (_launch is null || e.LaunchId != _launch || e.Epoch != _status.Epoch || e.Sequence <= _status.Sequence
                || e.Sequence > 9007199254740991 || _status.SessionId is { } pinned && pinned != e.SessionId)
                throw Conflict();
            if (e.SessionId is not null && !ValidSession(e.SessionId)
                || e.Kind != "heartbeat" && e.PausedSequence is not null
                || e.Kind != "paused" && (e.Frames is not null || e.Diagnostics is not null || e.Reason is not null))
                throw new InvalidOperationException("Invalid debugger event.");
            switch (e.Kind)
            {
                case "started" when _status.State == "launching" && e.SessionId is not null:
                    _status = _status with { State = "running", SessionId = e.SessionId, Sequence = e.Sequence };
                    break;
                case "closed" or "uncertain":
                    Retire(e.Kind, e.Sequence);
                    break;
                case "ended" when _status.SessionId is not null:
                    Retire("ended", e.Sequence);
                    break;
                case "heartbeat" when _status.SessionId is not null:
                    if (e.PausedSequence is { } confirmation)
                    {
                        if (_status.State != "paused" || confirmation != _pauseSequence
                            || _clock.GetElapsedTime(received) > TimeSpan.FromSeconds(5)) throw Conflict();
                        _status = _status with { Sequence = e.Sequence, LastConfirmedAt = receivedAt };
                    }
                    else ClearPause(e.Sequence);
                    break;
                case "continued" or "paused" when _status.SessionId is not null:
                    ClearPause(e.Sequence);
                    break;
                default: throw Conflict();
            }
            _lastEvent = received;
            if (e.Kind != "paused") return _status;
            point = _status.Breakpoint!;
        }
        // Consume the watermark and clear the previous stop before touching files. A concurrent
        // continue/close wins even if source verification of its preceding pause finishes later.
        if (e.Reason != "breakpoint" || e.Frames is not { Length: > 0 and <= 8 } || e.Diagnostics?.Length > 8)
            throw new TaskControlConflictException("The reviewed breakpoint location could not be verified.");
        var frames = e.Frames.ToArray();
        var diagnostics = e.Diagnostics?.ToArray() ?? [];
        if (frames[0] is not { } top || top.Path != point.Path || top.Line != point.Line
            || frames.Any(f => f is not { Line: > 0 and <= 10000000, Column: > 0 and <= 10000000 } || !TaskDebuggerReview.SafeSource(binding.Checkout, f.Path))
            || diagnostics.Any(d => d is not { Line: > 0 and <= 10000000, Severity: "error" or "warning" or "information" or "hint" }
                || !TaskDebuggerReview.SafeSource(binding.Checkout, d.Path))
            || !await TaskDebuggerReview.SameSourceAsync(binding.Checkout, point, ct).ConfigureAwait(false))
            throw new TaskControlConflictException("The reviewed breakpoint location could not be verified.");
        await ValidateOwnerAsync(e.Binding, ct).ConfigureAwait(false);
        lock (_gate)
        {
            CheckAlive();
            if (_launch != e.LaunchId || _status.Sequence != e.Sequence || _clock.GetElapsedTime(received) > TimeSpan.FromSeconds(5))
                throw Conflict();
            _pauseSequence = e.Sequence;
            _status = _status with { State = "paused", Reason = e.Reason, Frames = Array.AsReadOnly(frames),
                Diagnostics = Array.AsReadOnly(diagnostics), ObservedAt = receivedAt, LastConfirmedAt = receivedAt };
            return _status;
        }
    }

    /// <summary>Only a recent editor-confirmed observation is returned. The target can resume after any snapshot.</summary>
    public async Task<TaskDebugObservation> InspectAsync(TaskControlBinding expected, Func<bool> hasCurrentScope, CancellationToken ct)
    {
        if (!hasCurrentScope()) throw Denied();
        await ValidateOwnerAsync(expected, ct).ConfigureAwait(false);
        await CheckCheckoutGrantAsync(ct).ConfigureAwait(false);
        TaskDebugStatus captured;
        long sequence;
        lock (_gate)
        {
            CheckInspectable();
            captured = _status;
            sequence = _pauseSequence;
        }
        var current = await TaskDebuggerReview.SameSourceAsync(binding.Checkout, captured.Breakpoint, ct).ConfigureAwait(false)
            && captured.Frames.All(f => TaskDebuggerReview.SafeSource(binding.Checkout, f.Path))
            && captured.Diagnostics.All(d => TaskDebuggerReview.SafeSource(binding.Checkout, d.Path));
        await ValidateOwnerAsync(expected, ct).ConfigureAwait(false);
        await CheckCheckoutGrantAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            CheckInspectable();
            if (_status.Epoch != captured.Epoch || sequence != _pauseSequence) throw Conflict();
            if (!current) { Retire("closed", _status.Sequence); throw Conflict(); }
            if (!hasCurrentScope()) throw Denied();
            return new("observedBreakpoint", _status.Epoch, sequence, _status.ObservedAt!.Value, _status.LastConfirmedAt!.Value,
                _status.Frames, _status.Diagnostics);
        }
    }

    public void Close() { lock (_gate) { _closed = true; Retire("closed", _status.Sequence); } }

    private async Task CheckCheckoutGrantAsync(CancellationToken ct)
    {
        if (await currentCheckoutReadGrant(ct).ConfigureAwait(false)) return;
        lock (_gate)
            if (_status.State == "paused") _revokedPause = (_status.Epoch, _pauseSequence);
        throw Denied();
    }

    private void CheckBegin(long epoch)
    {
        CheckAlive();
        if (_launch.HasValue || epoch != _status.Epoch || epoch < 0 || epoch >= 9007199254740991) throw Conflict();
    }
    private void CheckInspectable()
    {
        CheckAlive();
        if (_status.State != "paused" || _revokedPause == (_status.Epoch, _pauseSequence)
            || _clock.GetElapsedTime(_lastEvent) > TimeSpan.FromSeconds(5)) throw Conflict();
    }
    private void CheckAlive()
    {
        if (_closed) throw Conflict();
        if (_launch.HasValue && _clock.GetElapsedTime(_lastEvent) >= TimeSpan.FromSeconds(15)) Retire("expired", _status.Sequence);
    }
    private async Task ValidateOwnerAsync(TaskControlBinding expected, CancellationToken ct)
    {
        if (expected != binding) throw Conflict();
        ct.ThrowIfCancellationRequested();
        try
        {
            await validateOwner(ct).ConfigureAwait(false);
            if (TaskCreationIdentity.Capture(binding.Checkout) != _checkoutIdentity) throw Conflict();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { Close(); throw Conflict(); }
    }
    private void Retire(string state, long sequence)
    {
        _launch = null;
        _status = _status with { State = state, Sequence = sequence, Frames = [], Diagnostics = [], Reason = null,
            ObservedAt = null, LastConfirmedAt = null };
    }
    private void ClearPause(long sequence) =>
        _status = _status with { State = "running", Sequence = sequence, Frames = [], Diagnostics = [],
            Reason = null, ObservedAt = null, LastConfirmedAt = null };
    private static bool ValidSession(string value) => value is { Length: > 0 and <= 128 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    private static TaskControlConflictException Conflict() => new("The debugger observation changed or expired. Check the attached editor.");
    internal static InvalidOperationException Denied() => new("This turn has no permission to inspect this task's debugger.");
}
