namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>
/// Granularity at which a provider or model failure sidelines routing candidates.
/// </summary>
public enum LlmCooldownScope
{
    /// <summary>Failure does not penalize provider or route rotation.</summary>
    None = 0,

    /// <summary>Failure applies to a single <c>(Provider, Model)</c> deployment.</summary>
    Route = 1,

    /// <summary>Failure applies to the entire provider/credential across all models.</summary>
    Provider = 2,
}

/// <summary>
/// Active route-level cooldown snapshot for a single <c>(Provider, Model)</c> pair.
/// </summary>
public sealed record LlmRouteCooldownRecord(
    string ProviderName,
    string Model,
    DateTime ExhaustedUntilUtc,
    string? Reason,
    DateTime RecordedAtUtc,
    LlmFailureCategory? Category,
    int ConsecutiveFailures);

/// <summary>
/// Single-caller half-open recovery lease acquired when a cooled provider or
/// route reaches its cooldown deadline and is permitted one verification call.
/// Disposing without reporting success or failure releases the trial slot cleanly
/// (for example on caller cancellation).
/// </summary>
public interface ILlmCooldownRecoveryLease : IDisposable
{
    string ProviderName { get; }
    string? Model { get; }

    /// <summary>Marks the recovery trial as healthy and resets stepped refusal backoff.</summary>
    void ReportSuccess();

    /// <summary>
    /// Marks the recovery trial as failed, releasing the trial slot and recording
    /// stepped refusal backoff (or non-doubling rate-limit cooldown).
    /// </summary>
    void ReportFailure(LlmFailureCategory? category, TimeSpan? retryAfter = null);
}

/// <summary>
/// Extended cooldown tracker supporting both provider-wide credential/quota
/// cooldowns and route-level <c>(Provider, Model)</c> cooldowns with
/// single-caller half-open recovery trials and stepped refusal backoff.
/// </summary>
public interface ILlmRouteCooldownTracker : ILlmProviderCooldownTracker
{
    /// <summary>
    /// Synchronous, cache-backed check: returns <see langword="true"/> when
    /// neither the provider nor the specific <paramref name="model"/> route is in
    /// cooldown or currently executing another caller's half-open recovery trial.
    /// </summary>
    bool IsRouteAvailable(string providerName, string? model);

    /// <summary>
    /// Records an exhaustion or refusal event at either <see cref="LlmCooldownScope.Route"/>
    /// or <see cref="LlmCooldownScope.Provider"/> granularity.
    /// </summary>
    Task MarkRouteExhaustedAsync(
        string providerName,
        string? model,
        TimeSpan retryAfter,
        string? reason,
        LlmFailureCategory? category = null,
        LlmCooldownScope scope = LlmCooldownScope.Route,
        CancellationToken ct = default);

    /// <summary>
    /// Attempts to enter or pass through execution for <paramref name="providerName"/>
    /// and <paramref name="model"/>:
    /// <list type="bullet">
    /// <item>If healthy with no pending half-open verification, returns <see langword="true"/> with <paramref name="lease"/> = <see langword="null"/>.</item>
    /// <item>If a cooldown recently expired and requires half-open verification, atomically claims the single recovery slot, returning <see langword="true"/> with a non-null <paramref name="lease"/>.</item>
    /// <item>If actively cooled down or another caller already holds the recovery slot, returns <see langword="false"/> with <paramref name="lease"/> = <see langword="null"/>.</item>
    /// </list>
    /// </summary>
    bool TryAcquireRecoveryTrial(
        string providerName,
        string? model,
        out ILlmCooldownRecoveryLease? lease);

    /// <summary>
    /// Records a healthy completion for <paramref name="providerName"/> / <paramref name="model"/>,
    /// resetting any stepped refusal backoff.
    /// </summary>
    void RecordRouteSuccess(string providerName, string? model);

    /// <summary>Snapshot of all active route-scoped cooldowns.</summary>
    IReadOnlyList<LlmRouteCooldownRecord> GetActiveRouteCooldowns();
}

/// <summary>
/// Convenience helpers for checking route availability cleanly across both
/// legacy <see cref="ILlmProviderCooldownTracker"/> and <see cref="ILlmRouteCooldownTracker"/>.
/// </summary>
public static class LlmProviderCooldownTrackerExtensions
{
    public static bool IsRouteOrProviderAvailable(
        this ILlmProviderCooldownTracker? tracker,
        string providerName,
        string? model = null)
        => tracker is null
           || string.IsNullOrWhiteSpace(providerName)
           || (!string.IsNullOrWhiteSpace(model) && tracker is ILlmRouteCooldownTracker routeTracker
               ? routeTracker.IsRouteAvailable(providerName, model)
               : tracker.IsAvailable(providerName));
}
