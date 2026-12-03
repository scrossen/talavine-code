namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>
/// Unified observed readiness state for an LLM provider (subscription CLI,
/// local runtime, or cloud API). Produced by setup probes, live inference
/// successes/failures, and background refresh passes; consumed without
/// spawning subprocesses or network I/O on interactive serving turns.
/// </summary>
public enum ProviderReadinessState
{
    Unknown = 0,
    Ready = 1,
    NotInstalled = 2,
    NotAuthenticated = 3,
    Unavailable = 4,
    TemporarilyBlocked = 5,
}

/// <summary>
/// Single authoritative observation of a provider's readiness at a point in time.
/// </summary>
public sealed record ProviderReadinessRecord(
    string ProviderName,
    ProviderReadinessState State,
    IReadOnlyList<string> AvailableModels,
    DateTime ObservedAtUtc,
    string? ExecutablePath = null,
    string? Version = null,
    string? Detail = null,
    string? Source = null);

/// <summary>
/// Shared process-wide store of observed provider readiness. Replaces scattered,
/// disagreeing per-service caches so <c>LlmRouter</c>, <c>ModelScout</c>,
/// <c>SubscriptionCliSetupService</c>, and background refresh workers all read
/// and publish the same per-provider truth.
/// </summary>
public interface IProviderReadinessStore
{
    /// <summary>
    /// Monotonically increasing revision incremented whenever any provider's
    /// readiness record is published or invalidated. Serving snapshots use this
    /// to detect provider state changes without re-probing.
    /// </summary>
    long Version { get; }

    /// <summary>
    /// Returns the current readiness record for <paramref name="providerName"/>
    /// if present and within <paramref name="maxAge"/> (when specified).
    /// </summary>
    ProviderReadinessRecord? TryGet(string providerName, TimeSpan? maxAge = null);

    /// <summary>
    /// Returns all currently known readiness records within <paramref name="maxAge"/>.
    /// </summary>
    IReadOnlyList<ProviderReadinessRecord> Snapshot(TimeSpan? maxAge = null);

    /// <summary>
    /// Records a new readiness observation. A transient <see cref="ProviderReadinessState.TemporarilyBlocked"/>
    /// observation never overwrites an existing <see cref="ProviderReadinessState.Ready"/>
    /// record so brief gate contention does not erase proven readiness.
    /// </summary>
    void Record(ProviderReadinessRecord record);

    /// <summary>Clears cached readiness for a single provider (e.g., on settings change or sign-out).</summary>
    void Invalidate(string providerName);

    /// <summary>Clears cached readiness for all providers.</summary>
    void InvalidateAll();
}
