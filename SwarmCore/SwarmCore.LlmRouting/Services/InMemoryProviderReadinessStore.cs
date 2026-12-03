using System.Collections.Concurrent;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Thread-safe in-memory implementation of <see cref="IProviderReadinessStore"/>.
/// Shared as a singleton across routing, setup, discovery, and Model Scout so
/// every layer observes one consistent readiness truth per provider.
/// </summary>
public sealed class InMemoryProviderReadinessStore(TimeProvider? timeProvider = null)
    : IProviderReadinessStore
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, ProviderReadinessRecord> _records =
        new(StringComparer.OrdinalIgnoreCase);
    private long _version;

    public long Version => Volatile.Read(ref _version);

    public ProviderReadinessRecord? TryGet(string providerName, TimeSpan? maxAge = null)
    {
        if (string.IsNullOrWhiteSpace(providerName))
        {
            return null;
        }

        if (!_records.TryGetValue(providerName.Trim(), out var record))
        {
            return null;
        }

        if (maxAge is { } limit && limit > TimeSpan.Zero)
        {
            var age = _timeProvider.GetUtcNow().UtcDateTime - record.ObservedAtUtc;
            if (age > limit)
            {
                return null;
            }
        }

        return record;
    }

    public IReadOnlyList<ProviderReadinessRecord> Snapshot(TimeSpan? maxAge = null)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var results = new List<ProviderReadinessRecord>(_records.Count);
        foreach (var record in _records.Values)
        {
            if (maxAge is { } limit && limit > TimeSpan.Zero && now - record.ObservedAtUtc > limit)
            {
                continue;
            }

            results.Add(record);
        }

        return results;
    }

    public void Record(ProviderReadinessRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.ProviderName))
        {
            return;
        }

        var key = record.ProviderName.Trim();
        var stamped = record with
        {
            ProviderName = key,
            ObservedAtUtc = record.ObservedAtUtc == default
                ? _timeProvider.GetUtcNow().UtcDateTime
                : record.ObservedAtUtc,
            AvailableModels = record.AvailableModels is null
                ? []
                : record.AvailableModels
                    .Where(m => !string.IsNullOrWhiteSpace(m))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
        };

        var updated = false;
        _records.AddOrUpdate(
            key,
            _ =>
            {
                updated = true;
                return stamped;
            },
            (_, existing) =>
            {
                // Transient gate/infrastructure blocks must never erase a proven Ready verdict.
                if (stamped.State == ProviderReadinessState.TemporarilyBlocked
                    && existing.State == ProviderReadinessState.Ready)
                {
                    return existing;
                }

                // Preserve known executable/version metadata when a live inference or
                // catalog refresh confirms Ready without re-running `--version`.
                var merged = stamped;
                if (stamped.State == ProviderReadinessState.Ready
                    && existing.State == ProviderReadinessState.Ready)
                {
                    merged = stamped with
                    {
                        ExecutablePath = string.IsNullOrWhiteSpace(stamped.ExecutablePath)
                            ? existing.ExecutablePath
                            : stamped.ExecutablePath,
                        Version = string.IsNullOrWhiteSpace(stamped.Version)
                            ? existing.Version
                            : stamped.Version,
                        AvailableModels = stamped.AvailableModels.Count > 0
                            ? stamped.AvailableModels
                            : existing.AvailableModels,
                    };
                }

                updated = existing.State != merged.State
                          || !string.Equals(existing.ExecutablePath, merged.ExecutablePath, StringComparison.Ordinal)
                          || !string.Equals(existing.Version, merged.Version, StringComparison.Ordinal)
                          || !existing.AvailableModels.SequenceEqual(merged.AvailableModels, StringComparer.OrdinalIgnoreCase);
                return merged;
            });

        if (updated)
        {
            Interlocked.Increment(ref _version);
        }
    }

    public void Invalidate(string providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName))
        {
            return;
        }

        if (_records.TryRemove(providerName.Trim(), out _))
        {
            Interlocked.Increment(ref _version);
        }
    }

    public void InvalidateAll()
    {
        if (!_records.IsEmpty)
        {
            _records.Clear();
            Interlocked.Increment(ref _version);
        }
    }
}
