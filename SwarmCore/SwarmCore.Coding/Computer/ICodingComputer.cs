using SwarmCore.Abstractions.Computer;

namespace SwarmCore.Coding.Computer;

/// <summary>Host-owned computer operations. Native workers proxy this contract rather than owning browser processes.</summary>
public interface ICodingComputer
{
    Task<IReadOnlyList<BrowserTabInfo>> BrowserTabsAsync(CancellationToken ct = default);
    Task<BrowserTabInfo> BrowserOpenAsync(string url, CancellationToken ct = default);
    Task<BrowserObservation> BrowserObserveAsync(string tabId, CancellationToken ct = default);
    Task<ComputerActionResult> BrowserActAsync(ComputerActionBatch batch, CancellationToken ct = default);
    Task<IReadOnlyList<DesktopWindowInfo>> WindowsAsync(CancellationToken ct = default);
    Task<ComputerObservation> DesktopObserveAsync(string windowId, CancellationToken ct = default);
    Task<ComputerActionResult> DesktopActAsync(ComputerActionBatch batch, CancellationToken ct = default);
}

public sealed class LocalCodingComputer(ChromeComputerSession browser, WindowsComputerSession desktop, MacComputerSession mac) : ICodingComputer
{
    public Task<IReadOnlyList<BrowserTabInfo>> BrowserTabsAsync(CancellationToken ct = default) => browser.ListAsync(ct);
    public Task<BrowserTabInfo> BrowserOpenAsync(string url, CancellationToken ct = default) => browser.OpenAsync(url, ct);
    public Task<BrowserObservation> BrowserObserveAsync(string tabId, CancellationToken ct = default) => browser.ObserveAsync(tabId, ct);
    public Task<ComputerActionResult> BrowserActAsync(ComputerActionBatch batch, CancellationToken ct = default) => browser.ActAsync(batch, ct);
    public Task<IReadOnlyList<DesktopWindowInfo>> WindowsAsync(CancellationToken ct = default) => OperatingSystem.IsMacOS() ? mac.ListAsync(ct) : desktop.ListAsync(ct);
    public Task<ComputerObservation> DesktopObserveAsync(string windowId, CancellationToken ct = default) => OperatingSystem.IsMacOS() ? mac.ObserveAsync(windowId, ct) : desktop.ObserveAsync(windowId, ct);
    public Task<ComputerActionResult> DesktopActAsync(ComputerActionBatch batch, CancellationToken ct = default) => OperatingSystem.IsMacOS() ? mac.ExecuteBatchAsync(batch, ct) : desktop.ExecuteBatchAsync(batch, ct);
}

/// <summary>
/// A computer operation failed for a reason the session states in its own words (no page, window or credential
/// text). The host broker passes this message to the agent; any other failure is reported generically.
/// </summary>
public class ComputerOperationException : InvalidOperationException
{
    public ComputerOperationException(string message) : base(message) { }
    public ComputerOperationException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// The surface refused this action before posting any input event for it; nothing is in flight. A driver throws
/// it only from a guard that ran before the first event of the current action was posted, so the session reports
/// the attempt as not uncertain and, when no earlier action in the batch sent input, as no physical action. A
/// guard that fails after an event of the same action was posted throws the plain
/// <see cref="ComputerOperationException"/> and the action's outcome stays uncertain.
/// </summary>
public sealed class ComputerInputRefusedException : ComputerOperationException
{
    public ComputerInputRefusedException(string message) : base(message) { }
    /// <summary>Wraps a guard's own <see cref="ComputerOperationException"/> raised before any event of the action was posted.</summary>
    public ComputerInputRefusedException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// The surface posted exactly <c>Progress.Posted</c> of <c>Progress.Total</c> units of this action's input and then
/// failed before posting more; no post was in flight; afterwards the host only released the mouse button or keys that input still held (a drag's button at the last point it reached, a keypress's pressed keys in reverse order) and posted nothing else. A driver throws it only from a guard that ran after the current
/// action's first event was posted and while no event was being posted, so the session reports the attempt as not
/// uncertain with <see cref="ComputerActionResult.PartialAction"/> set to <see cref="Progress"/>. A failure out of an
/// event post itself, a release posted in a <c>finally</c> included (it then replaces the guard's exception), is never
/// wrapped in it and leaves the action's outcome uncertain.
/// </summary>
public sealed class ComputerInputInterruptedException : ComputerOperationException
{
    public ComputerInputInterruptedException(string message, ComputerActionProgress progress) : base(message)
        => Progress = progress ?? throw new ArgumentNullException(nameof(progress));
    /// <summary>Wraps a guard's own <see cref="ComputerOperationException"/> raised after some of the action's events were posted.</summary>
    public ComputerInputInterruptedException(string message, ComputerActionProgress progress, Exception innerException) : base(message, innerException)
        => Progress = progress ?? throw new ArgumentNullException(nameof(progress));
    /// <summary>Exactly how much of the interrupted action's input reached the surface.</summary>
    public ComputerActionProgress Progress { get; }
}
