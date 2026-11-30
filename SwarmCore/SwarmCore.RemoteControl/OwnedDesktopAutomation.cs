namespace SwarmCore.RemoteControl;

/// <summary>
/// Non-owning workspace lease. Native reads receive only copied arguments, never a session callback. Late inner
/// cache writes are confined to the retired inner; returned instance identities are namespaced by owner generation.
/// </summary>
internal sealed class OwnedDesktopAutomation(NativeDesktopReadOwner owner, Func<string?>? unavailableReason)
    : IDesktopAutomation, INativeDesktopReadScope, IDisposable
{
    private readonly AsyncLocal<Budget?> budget = new();
    private readonly CancellationTokenSource lifetime = new();
    private int disposed;
    private bool truncated;
    private string? truncation;
    private sealed record Budget(long Deadline, CancellationToken Cancellation, bool Observation,
        long ObservationRead = 0, long ObservationGeneration = 0);

    public NativeDesktopReadStatus NativeReadStatus => owner.Status;

    public IDisposable BeginReadScope(TimeSpan timeout, CancellationToken cancellationToken = default, bool observation = false)
    {
        Check();
        var previous = budget.Value;
        CancellationTokenSource? linked = previous?.Cancellation.CanBeCanceled == true && cancellationToken.CanBeCanceled
            && previous.Cancellation != cancellationToken
                ? CancellationTokenSource.CreateLinkedTokenSource(previous.Cancellation, cancellationToken) : null;
        var deadline = timeout == Timeout.InfiniteTimeSpan ? long.MaxValue : NativeDesktopReadOwner.Deadline(timeout);
        if (previous is not null) deadline = Math.Min(deadline, previous.Deadline);
        // Nested phases inherit cancellation. The session supplies one token for its whole synchronous command.
        budget.Value = new(deadline, linked?.Token ?? (cancellationToken.CanBeCanceled ? cancellationToken : previous?.Cancellation ?? default),
            observation);
        return new Scope(() => { budget.Value = previous; linked?.Dispose(); });
    }
    public void CompleteObservation()
    {
        if (budget.Value is { Observation: true, ObservationRead: > 0 } current)
        {
            using var cancelled = current.Cancellation.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, current.Cancellation) : null;
            owner.CompleteObservation(current.ObservationGeneration, current.Deadline, cancelled?.Token ?? lifetime.Token);
        }
    }

    private void Check()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (unavailableReason?.Invoke() is { Length: > 0 } reason)
            throw new DesktopAutomationException(reason, FailureCategories.Permission);
    }

    private NativeDesktopReadResult<T> ReadSnapshot<T>(Func<IDesktopAutomation, T> read, bool observation = false)
    {
        Check();
        var current = budget.Value;
        var deadline = Math.Min(current?.Deadline ?? long.MaxValue, NativeDesktopReadOwner.Deadline(owner.ReadTimeout));
        using var cancelled = current?.Cancellation.CanBeCanceled == true
            ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, current.Cancellation) : null;
        return owner.Read(read, deadline, cancelled?.Token ?? lifetime.Token, observation && current?.Observation == true);
    }
    private T Read<T>(Func<IDesktopAutomation, T> read, bool observation = false) => ReadSnapshot(read, observation).Value;

    private T Mutate<T>(Func<IDesktopAutomation, T> action)
    {
        Check();
        var current = budget.Value;
        using var cancelled = current?.Cancellation.CanBeCanceled == true
            ? CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, current.Cancellation) : null;
        return owner.Mutate(action, current?.Deadline ?? long.MaxValue, cancelled?.Token ?? lifetime.Token);
    }
    private void Mutate(Action<IDesktopAutomation> action) => Mutate(a => { action(a); return true; });
    private static ControlInfo? Copy(ControlInfo? value, bool focus = false) => value is null ? null : value with
    {
        SupportedActions = Array.AsReadOnly(value.SupportedActions.ToArray()),
        Value = focus ? null : value.Value,
        Name = focus ? "" : value.Name,
        HelpText = focus ? null : value.HelpText,
        AutomationId = focus ? null : value.AutomationId,
    };
    private static ControlInfo? Bind(ControlInfo? value, string prefix) => value is null ? null : value with
        { InstanceId = value.InstanceId is null ? null : prefix + value.InstanceId };
    private static Screenshot Copy(Screenshot value) => value with { Png = (byte[])value.Png.Clone() };

    public IReadOnlyList<DisplayInfo> GetDisplays() => Read(static a => Array.AsReadOnly(a.GetDisplays().ToArray()));
    public DesktopSecretTarget InspectSecretTarget(long windowHandle, string runtimeKey, string instanceId, DesktopSecretRequirement requirement)
    {
        var snapshot = ReadSnapshot(a => a.InspectSecretTarget(windowHandle, runtimeKey, owner.Decode(instanceId), requirement));
        return snapshot.Value with { InstanceId = snapshot.InstancePrefix + snapshot.Value.InstanceId };
    }
    public DesktopSecretDelivery DeliverSecret(DesktopSecretTarget target, string value)
        => Mutate(a => a.DeliverSecret(target with { InstanceId = owner.Decode(target.InstanceId) }, value));
    public IReadOnlyList<WindowInfo> GetWindows() => Read(static a => Array.AsReadOnly(a.GetWindows().ToArray()));
    public WindowInfo? GetWindow(long handle) => Read(a => a.GetWindow(handle));
    public bool FocusWindow(long handle) => Mutate(a => a.FocusWindow(handle));
    public Screenshot CaptureDisplay(int displayIndex) => Read(a => Copy(a.CaptureDisplay(displayIndex)));
    public Screenshot CaptureAllDisplays() => Read(static a => Copy(a.CaptureAllDisplays()));
    // This native method can restore a minimized window. It is an admitted mutation, not a read-timeout promise.
    public Screenshot CaptureWindow(long handle) => Mutate(a => Copy(a.CaptureWindow(handle)));
    public Screenshot CaptureRegion(ScreenRect region) => Read(a => Copy(a.CaptureRegion(region)));

    public IReadOnlyList<ControlInfo> GetControls(long windowHandle, ControlQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var copy = query with { ControlTypes = query.ControlTypes is null ? null : Array.AsReadOnly(query.ControlTypes.ToArray()) };
        var snapshot = ReadSnapshot(a => (Controls: Array.AsReadOnly(a.GetControls(windowHandle, copy).Select(c => Copy(c)!).ToArray()),
            Truncated: a.LastWalkWasTruncated, Reason: a.LastWalkTruncationReason), observation: true);
        var result = snapshot.Value;
        RecordObservation(snapshot.OperationId, snapshot.Generation);
        truncated = result.Truncated;
        truncation = result.Reason;
        return Array.AsReadOnly(result.Controls.Select(c => Bind(c, snapshot.InstancePrefix)!).ToArray());
    }
    public bool LastWalkWasTruncated => truncated;
    public string? LastWalkTruncationReason => truncation;
    public ControlInfo? RefreshControl(long windowHandle, string runtimeKey)
    {
        var snapshot = ReadSnapshot(a => Copy(a.RefreshControl(windowHandle, runtimeKey)), observation: true);
        if (snapshot.Value is not null)
        {
            RecordObservation(snapshot.OperationId, snapshot.Generation);
        }
        return Bind(snapshot.Value, snapshot.InstancePrefix);
    }
    public ControlInfo? GetControlAt(ScreenPoint point)
    {
        var snapshot = ReadSnapshot(a => Copy(a.GetControlAt(point)));
        return Bind(snapshot.Value, snapshot.InstancePrefix);
    }
    public ControlInfo? GetDefaultControl(long windowHandle)
    {
        var snapshot = ReadSnapshot(a => Copy(a.GetDefaultControl(windowHandle)));
        return Bind(snapshot.Value, snapshot.InstancePrefix);
    }
    public ControlInfo? GetFocusedControl()
    {
        var snapshot = ReadSnapshot(static a => Copy(a.GetFocusedControl(), focus: true));
        return Bind(snapshot.Value, snapshot.InstancePrefix);
    }
    public bool IsControlDescendant(long windowHandle, string ancestorRuntimeKey, string descendantRuntimeKey)
        => Read(a => a.IsControlDescendant(windowHandle, ancestorRuntimeKey, descendantRuntimeKey));
    public ControlActionResult PerformAction(long windowHandle, string runtimeKey, ControlAction action, string? value = null)
        => Mutate(a => a.PerformAction(windowHandle, runtimeKey, action, value));
    public ControlActionResult PerformActionOnInstance(long windowHandle, string runtimeKey, string instanceId, ControlAction action, string? value = null)
        => Mutate(a => a.PerformActionOnInstance(windowHandle, runtimeKey, owner.Decode(instanceId), action, value));
    public TimeSpan? GetUserIdleTime() => Read(static a => a.GetUserIdleTime());
    public ScreenPoint GetMousePosition() => Read(static a => a.GetMousePosition());
    public void MoveMouse(ScreenPoint point) => Mutate(a => a.MoveMouse(point));
    public void Click(ScreenPoint point, MouseButton button = MouseButton.Left, int clicks = 1, string? modifiers = null)
        => Mutate(a => a.Click(point, button, clicks, modifiers));
    public void Drag(ScreenPoint from, ScreenPoint to, MouseButton button = MouseButton.Left) => Mutate(a => a.Drag(from, to, button));
    public void Scroll(ScreenPoint point, int deltaX, int deltaY) => Mutate(a => a.Scroll(point, deltaX, deltaY));
    public void TypeText(string text) => Mutate(a => a.TypeText(text));
    public void PressKeys(string chord) => Mutate(a => a.PressKeys(chord));
    private void RecordObservation(long operationId, long generation)
    {
        if (budget.Value is { Observation: true } current)
            budget.Value = current with { ObservationRead = operationId, ObservationGeneration = generation };
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) lifetime.Cancel();
    }
    private sealed class Scope(Action finish) : IDisposable
    {
        private Action? finish = finish;
        public void Dispose() => Interlocked.Exchange(ref finish, null)?.Invoke();
    }
}
