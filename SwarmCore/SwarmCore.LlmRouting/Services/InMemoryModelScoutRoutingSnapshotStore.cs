using System.Collections.Concurrent;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Thread-safe, bounded in-memory implementation of
/// <see cref="IModelScoutRoutingSnapshotStore"/>. Holds immutable serving
/// snapshots published by Model Scout's background refresh plane so interactive
/// serving turns can rank immediately without running live probes.
/// </summary>
public sealed class InMemoryModelScoutRoutingSnapshotStore(
    TimeProvider? timeProvider = null,
    int maxEntries = 64)
    : IModelScoutRoutingSnapshotStore
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly int _maxEntries = Math.Max(4, maxEntries);
    private readonly ConcurrentDictionary<string, ModelScoutRoutingSnapshot> _snapshots =
        new(StringComparer.Ordinal);
    private long _version;

    public long Version => Volatile.Read(ref _version);

    public ModelScoutRoutingSnapshot? TryGetCurrent(
        string snapshotKey,
        TimeSpan? maxAge = null,
        long? requiredReadinessVersion = null)
    {
        if (string.IsNullOrWhiteSpace(snapshotKey))
        {
            return null;
        }

        if (!_snapshots.TryGetValue(snapshotKey, out var snapshot))
        {
            return null;
        }

        if (requiredReadinessVersion is { } expectedVersion
            && snapshot.ReadinessVersion != expectedVersion)
        {
            return null;
        }

        if (maxAge is { } limit && limit > TimeSpan.Zero)
        {
            var age = _timeProvider.GetUtcNow().UtcDateTime - snapshot.PublishedAtUtc;
            if (age > limit)
            {
                return null;
            }
        }

        return snapshot;
    }

    public ModelScoutRoutingSnapshot Publish(
        string snapshotKey,
        IReadOnlyList<ModelScoutCandidate> candidates,
        long readinessVersion = 0,
        string source = "refresh")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotKey);
        ArgumentNullException.ThrowIfNull(candidates);

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var nextVersion = Interlocked.Increment(ref _version);
        var snapshot = new ModelScoutRoutingSnapshot(
            SnapshotKey: snapshotKey,
            Version: nextVersion,
            ReadinessVersion: readinessVersion,
            PublishedAtUtc: now,
            Candidates: candidates.ToArray(),
            Source: string.IsNullOrWhiteSpace(source) ? "refresh" : source.Trim());

        if (!_snapshots.ContainsKey(snapshotKey) && _snapshots.Count >= _maxEntries)
        {
            var oldest = _snapshots.OrderBy(pair => pair.Value.PublishedAtUtc).FirstOrDefault();
            if (!string.IsNullOrEmpty(oldest.Key))
            {
                _snapshots.TryRemove(oldest.Key, out _);
            }
        }

        _snapshots[snapshotKey] = snapshot;
        return snapshot;
    }

    public void Invalidate(string? snapshotKey = null)
    {
        if (string.IsNullOrWhiteSpace(snapshotKey))
        {
            if (!_snapshots.IsEmpty)
            {
                _snapshots.Clear();
                Interlocked.Increment(ref _version);
            }

            return;
        }

        if (_snapshots.TryRemove(snapshotKey, out _))
        {
            Interlocked.Increment(ref _version);
        }
    }
}
