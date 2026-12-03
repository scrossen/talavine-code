namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>
/// Immutable serving snapshot published by Model Scout's background refresh plane
/// and consumed directly by the interactive serving plane with zero subprocesses,
/// network calls, or hardware probes.
/// </summary>
public sealed record ModelScoutRoutingSnapshot(
    string SnapshotKey,
    long Version,
    long ReadinessVersion,
    DateTime PublishedAtUtc,
    IReadOnlyList<ModelScoutCandidate> Candidates,
    string Source);

/// <summary>
/// Process-wide store separating Model Scout's fast serving plane (pure read +
/// rank over pre-materialized candidates) from its background refresh plane
/// (website catalog updates, Ollama updates, CLI/local inventory refreshes).
/// </summary>
public interface IModelScoutRoutingSnapshotStore
{
    /// <summary>
    /// Returns the current snapshot for <paramref name="snapshotKey"/> when it
    /// exists, is within <paramref name="maxAge"/> (if provided), and matches
    /// <paramref name="requiredReadinessVersion"/> (if provided).
    /// </summary>
    ModelScoutRoutingSnapshot? TryGetCurrent(
        string snapshotKey,
        TimeSpan? maxAge = null,
        long? requiredReadinessVersion = null);

    /// <summary>
    /// Atomically publishes a new immutable serving snapshot for <paramref name="snapshotKey"/>.
    /// </summary>
    ModelScoutRoutingSnapshot Publish(
        string snapshotKey,
        IReadOnlyList<ModelScoutCandidate> candidates,
        long readinessVersion = 0,
        string source = "refresh");

    /// <summary>Invalidates one snapshot key, or all snapshots when <paramref name="snapshotKey"/> is null.</summary>
    void Invalidate(string? snapshotKey = null);

    /// <summary>Monotonically increasing store revision across publishes and invalidations.</summary>
    long Version { get; }
}
