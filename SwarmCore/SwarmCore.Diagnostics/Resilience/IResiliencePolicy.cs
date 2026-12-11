namespace SwarmCore.Diagnostics.Resilience;

/// <summary>
/// Classifies errors to determine retry strategy.
/// </summary>
public enum ErrorClassification
{
    /// <summary>Retry immediately — network blip, transient IO error</summary>
    Transient,

    /// <summary>Retry with longer backoff — API rate limit hit</summary>
    RateLimited,

    /// <summary>Retry with long backoff — service down, Ollama not running</summary>
    ResourceUnavailable,

    /// <summary>Do not retry — invalid data, auth failure, permanent error</summary>
    Permanent,

    /// <summary>Unknown error type — escalate to supervisor for analysis</summary>
    Unknown
}

/// <summary>
/// Context for a resilience-wrapped operation.
/// </summary>
public record ResilienceContext(
    string OperationName,
    string Source,
    int MaxRetries = 3,
    TimeSpan? InitialDelay = null,
    bool UseExponentialBackoff = true,
    Guid? CorrelationId = null)
{
    /// <summary>
    /// How many retries have been attempted so far (set by the policy during execution).
    /// </summary>
    public int RetryCount { get; internal set; }
}

/// <summary>
/// Result of a resilience-wrapped operation that failed permanently.
/// </summary>
public record ResilienceFailure(
    Exception Exception,
    ErrorClassification Classification,
    int RetriesAttempted,
    string OperationName,
    string Source);

/// <summary>
/// Wraps operations with retry, exponential backoff, and circuit breaker logic.
/// Registered as Singleton.
/// </summary>
public interface IResiliencePolicy
{
    /// <summary>
    /// Execute an operation with retry and circuit breaker protection.
    /// </summary>
    Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        ResilienceContext context,
        CancellationToken ct = default);

    /// <summary>
    /// Execute a void operation with retry and circuit breaker protection.
    /// </summary>
    Task ExecuteAsync(
        Func<CancellationToken, Task> operation,
        ResilienceContext context,
        CancellationToken ct = default);

    /// <summary>
    /// Classify an exception to determine retry strategy.
    /// </summary>
    ErrorClassification ClassifyError(Exception ex);

    /// <summary>
    /// Get the current circuit breaker state for a source.
    /// </summary>
    CircuitState GetCircuitState(string source);
}

/// <summary>
/// Circuit breaker state for a specific source.
/// </summary>
public record CircuitState(
    string Source,
    CircuitStatus Status,
    int ConsecutiveFailures,
    DateTime? OpenedAt,
    DateTime? NextRetryAt)
{
    public static CircuitState Closed(string source) =>
        new(source, CircuitStatus.Closed, 0, null, null);
}

public enum CircuitStatus
{
    Closed,
    Open,
    HalfOpen
}
