using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.Logging;

namespace SwarmCore.Diagnostics.Resilience;

/// <summary>
/// Implements retry logic with exponential backoff, jitter, and circuit breaker.
/// Singleton: maintains circuit breaker state across calls.
/// </summary>
public class ResiliencePolicyService : IResiliencePolicy
{
    private readonly IErrorEventBus _errorBus;
    private readonly ILogger<ResiliencePolicyService> _logger;
    private readonly ConcurrentDictionary<string, CircuitBreakerState> _circuits = new();

    private const int FailureThreshold = 5;
    private static readonly TimeSpan CircuitOpenDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(2);

    public ResiliencePolicyService(
        IErrorEventBus errorBus,
        ILogger<ResiliencePolicyService> logger)
    {
        _errorBus = errorBus;
        _logger = logger;
    }

    public async Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        ResilienceContext context,
        CancellationToken ct = default)
    {
        var circuitKey = context.Source;
        context.RetryCount = 0;

        for (var attempt = 0; attempt <= context.MaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            context.RetryCount = attempt;

            // Check circuit breaker
            var circuit = GetOrCreateCircuit(circuitKey);
            if (circuit.Status == CircuitStatus.Open)
            {
                if (DateTime.UtcNow < circuit.NextRetryAt)
                {
                    _logger.LogWarning(
                        "Circuit breaker OPEN for {Source}, next retry at {NextRetry}",
                        circuitKey, circuit.NextRetryAt);

                    throw new CircuitBreakerOpenException(circuitKey, circuit.NextRetryAt!.Value);
                }

                // Transition to half-open
                circuit.Status = CircuitStatus.HalfOpen;
                _logger.LogInformation("Circuit breaker half-open for {Source}, testing...", circuitKey);
            }

            try
            {
                var result = await operation(ct);

                // Success — reset circuit breaker
                ResetCircuit(circuitKey);
                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // Don't retry cancellation
            }
            catch (Exception ex)
            {
                var classification = ClassifyError(ex);

                // Permanent errors are never retried
                if (classification == ErrorClassification.Permanent)
                {
                    RecordCircuitFailure(circuitKey);
                    PublishError(context, ex, classification, attempt);
                    throw;
                }

                // Last attempt — publish and throw
                if (attempt >= context.MaxRetries)
                {
                    RecordCircuitFailure(circuitKey);
                    PublishError(context, ex, classification, attempt);
                    throw;
                }

                // Retry with backoff
                var delay = CalculateDelay(attempt, context, classification);
                _logger.LogWarning(
                    ex,
                    "Operation {Operation} from {Source} failed (attempt {Attempt}/{MaxRetries}), " +
                    "classification={Classification}, retrying in {Delay}ms",
                    context.OperationName, context.Source,
                    attempt + 1, context.MaxRetries + 1,
                    classification, delay.TotalMilliseconds);

                await Task.Delay(delay, ct);
            }
        }

        // Should not reach here, but just in case
        throw new InvalidOperationException("Resilience policy exhausted without result or exception");
    }

    public async Task ExecuteAsync(
        Func<CancellationToken, Task> operation,
        ResilienceContext context,
        CancellationToken ct = default)
    {
        await ExecuteAsync(async token =>
        {
            await operation(token);
            return true; // dummy return value
        }, context, ct);
    }

    public ErrorClassification ClassifyError(Exception ex) => ex switch
    {
        // Network/transient
        SocketException => ErrorClassification.Transient,
        TimeoutException => ErrorClassification.Transient,
        IOException { InnerException: SocketException } => ErrorClassification.Transient,

        // HTTP-specific
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => ErrorClassification.RateLimited,
        HttpRequestException { StatusCode: HttpStatusCode.ServiceUnavailable } => ErrorClassification.ResourceUnavailable,
        HttpRequestException { StatusCode: HttpStatusCode.GatewayTimeout } => ErrorClassification.Transient,
        HttpRequestException { StatusCode: HttpStatusCode.BadGateway } => ErrorClassification.Transient,
        HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError } => ErrorClassification.ResourceUnavailable,
        HttpRequestException { StatusCode: HttpStatusCode.BadRequest } => ErrorClassification.Permanent,
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => ErrorClassification.Permanent,
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => ErrorClassification.Permanent,
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => ErrorClassification.Permanent,

        // Auth
        AuthenticationException => ErrorClassification.Permanent,

        // Data/logic
        ArgumentException => ErrorClassification.Permanent,
        FormatException => ErrorClassification.Permanent,
        InvalidOperationException => ErrorClassification.Permanent,
        NotSupportedException => ErrorClassification.Permanent,

        // Circuit breaker
        CircuitBreakerOpenException => ErrorClassification.ResourceUnavailable,

        // Task/cancellation (TaskCanceledException inherits from OperationCanceledException)
        OperationCanceledException => ErrorClassification.Transient,

        // Aggregate — classify by inner
        AggregateException agg when agg.InnerException != null => ClassifyError(agg.InnerException),

        // Unknown — escalate
        _ => ErrorClassification.Unknown
    };

    public CircuitState GetCircuitState(string source)
    {
        if (_circuits.TryGetValue(source, out var state))
        {
            return new CircuitState(
                source,
                state.Status,
                state.ConsecutiveFailures,
                state.OpenedAt,
                state.NextRetryAt);
        }

        return CircuitState.Closed(source);
    }

    private CircuitBreakerState GetOrCreateCircuit(string source)
    {
        return _circuits.GetOrAdd(source, _ => new CircuitBreakerState());
    }

    private void ResetCircuit(string source)
    {
        if (_circuits.TryGetValue(source, out var state))
        {
            state.ConsecutiveFailures = 0;
            state.Status = CircuitStatus.Closed;
            state.OpenedAt = null;
            state.NextRetryAt = null;
        }
    }

    private void RecordCircuitFailure(string source)
    {
        var state = GetOrCreateCircuit(source);
        state.ConsecutiveFailures++;

        if (state.ConsecutiveFailures >= FailureThreshold && state.Status != CircuitStatus.Open)
        {
            state.Status = CircuitStatus.Open;
            state.OpenedAt = DateTime.UtcNow;
            state.NextRetryAt = DateTime.UtcNow.Add(CircuitOpenDuration);

            _logger.LogWarning(
                "Circuit breaker OPENED for {Source} after {Failures} consecutive failures. " +
                "Will retry at {NextRetry}",
                source, state.ConsecutiveFailures, state.NextRetryAt);
        }
    }

    private void PublishError(ResilienceContext context, Exception ex, ErrorClassification classification, int retryCount)
    {
        _errorBus.Publish(new ErrorEvent
        {
            Source = context.Source,
            OperationName = context.OperationName,
            Exception = ex,
            Classification = classification,
            Context = context,
            RetryCount = retryCount
        });
    }

    private TimeSpan CalculateDelay(int attempt, ResilienceContext context, ErrorClassification classification)
    {
        var baseDelay = context.InitialDelay ?? DefaultInitialDelay;

        // Rate-limited errors use longer base delay
        if (classification == ErrorClassification.RateLimited)
            baseDelay = TimeSpan.FromSeconds(Math.Max(baseDelay.TotalSeconds, 5));

        if (!context.UseExponentialBackoff)
            return baseDelay;

        // Exponential backoff: base * 2^attempt
        var exponentialMs = baseDelay.TotalMilliseconds * Math.Pow(2, attempt);

        // Add jitter (0-25% of delay) to prevent thundering herd
        var jitter = Random.Shared.NextDouble() * 0.25 * exponentialMs;
        var totalMs = exponentialMs + jitter;

        // Cap at MaxDelay
        return TimeSpan.FromMilliseconds(Math.Min(totalMs, MaxDelay.TotalMilliseconds));
    }

    /// <summary>
    /// Internal mutable state for circuit breaker per source.
    /// </summary>
    private class CircuitBreakerState
    {
        public CircuitStatus Status { get; set; } = CircuitStatus.Closed;
        public int ConsecutiveFailures { get; set; }
        public DateTime? OpenedAt { get; set; }
        public DateTime? NextRetryAt { get; set; }
    }
}

/// <summary>
/// Thrown when a circuit breaker is open and the operation cannot proceed.
/// </summary>
public class CircuitBreakerOpenException : Exception
{
    public new string Source { get; }
    public DateTime NextRetryAt { get; }

    public CircuitBreakerOpenException(string source, DateTime nextRetryAt)
        : base($"Circuit breaker is open for '{source}'. Next retry at {nextRetryAt:HH:mm:ss}")
    {
        Source = source;
        NextRetryAt = nextRetryAt;
    }
}
