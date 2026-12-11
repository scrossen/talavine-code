namespace SwarmCore.Diagnostics.Resilience;

/// <summary>
/// An error event published to the error bus for agent handling.
/// </summary>
public record ErrorEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
    public required string Source { get; init; }
    public required string OperationName { get; init; }
    public required Exception Exception { get; init; }
    public required ErrorClassification Classification { get; init; }
    public ResilienceContext? Context { get; init; }
    public int RetryCount { get; init; }
    public bool WasHandled { get; set; }
}

/// <summary>
/// Pub/sub bus for error events. Agents subscribe to receive errors they can handle.
/// The supervisor agent consumes unhandled errors via GetUnhandledErrorsAsync().
/// Registered as Singleton.
/// </summary>
public interface IErrorEventBus
{
    /// <summary>
    /// Publish an error event. Matching subscribers are invoked first;
    /// if no subscriber handles it, the event flows to the unhandled queue.
    /// Never throws — publishing is always safe.
    /// </summary>
    void Publish(ErrorEvent error);

    /// <summary>
    /// Subscribe to error events matching a filter.
    /// Returns a disposable that unsubscribes when disposed.
    /// </summary>
    IDisposable Subscribe(Func<ErrorEvent, bool> filter, Func<ErrorEvent, Task> handler);

    /// <summary>
    /// Get unhandled errors as an async stream (for the supervisor agent).
    /// </summary>
    IAsyncEnumerable<ErrorEvent> GetUnhandledErrorsAsync(CancellationToken ct = default);

    /// <summary>
    /// Get recent error events (for health dashboard).
    /// </summary>
    IReadOnlyList<ErrorEvent> GetRecentErrors(int limit = 50);
}
