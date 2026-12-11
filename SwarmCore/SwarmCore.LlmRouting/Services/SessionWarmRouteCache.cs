using System.Collections.Concurrent;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Bounded in-memory tracker of recently successful routes per (functionType, sessionKey)
/// so multi-turn agent sessions can preserve server/local KV prompt caches instead of
/// paying cold prefills on mid-session model switches.
/// </summary>
internal sealed class SessionWarmRouteCache
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);
    public const int DefaultMaxEntries = 512;
    public const int MinimumWarmInputTokens = 512;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _ttl;
    private readonly int _maxEntries;
    private readonly Func<DateTimeOffset> _clock;

    private sealed record Entry(
        string Provider,
        string Model,
        int EstimatedCachedInputTokens,
        DateTimeOffset WarmedAtUtc);

    public SessionWarmRouteCache(
        TimeSpan? ttl = null,
        int maxEntries = DefaultMaxEntries,
        Func<DateTimeOffset>? clock = null)
    {
        _ttl = ttl is { } t && t > TimeSpan.Zero ? t : DefaultTtl;
        _maxEntries = Math.Max(1, maxEntries);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public void RecordSuccess(
        string functionType,
        string sessionKey,
        string provider,
        string model,
        int inputTokens,
        int cachedInputTokens)
    {
        if (string.IsNullOrWhiteSpace(functionType)
            || string.IsNullOrWhiteSpace(sessionKey)
            || string.IsNullOrWhiteSpace(provider)
            || string.IsNullOrWhiteSpace(model))
        {
            return;
        }

        if (inputTokens < MinimumWarmInputTokens && cachedInputTokens <= 0)
        {
            return;
        }

        var now = _clock();
        var key = BuildKey(functionType, sessionKey);
        var estimatedCached = Math.Max(cachedInputTokens, inputTokens);
        _entries[key] = new Entry(provider.Trim(), model.Trim(), estimatedCached, now);
        TrimIfNeeded(now);
    }

    public void Invalidate(
        string functionType,
        string sessionKey,
        string provider,
        string model)
    {
        if (string.IsNullOrWhiteSpace(functionType)
            || string.IsNullOrWhiteSpace(sessionKey))
        {
            return;
        }

        var key = BuildKey(functionType, sessionKey);
        if (_entries.TryGetValue(key, out var existing)
            && (string.IsNullOrWhiteSpace(provider)
                || (existing.Provider.Equals(provider.Trim(), StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(model)
                        || StripEffortSuffix(existing.Model).Equals(StripEffortSuffix(model.Trim()), StringComparison.OrdinalIgnoreCase)))))
        {
            _entries.TryRemove(new KeyValuePair<string, Entry>(key, existing));
        }
    }

    public bool TryGetWarmRoute(string functionType, string sessionKey, out ModelScoutWarmRoute warmRoute)
    {
        warmRoute = null!;
        if (string.IsNullOrWhiteSpace(functionType) || string.IsNullOrWhiteSpace(sessionKey))
        {
            return false;
        }

        var key = BuildKey(functionType, sessionKey);
        if (!_entries.TryGetValue(key, out var entry))
        {
            return false;
        }

        var now = _clock();
        if (now - entry.WarmedAtUtc > _ttl)
        {
            _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            return false;
        }

        warmRoute = new ModelScoutWarmRoute(
            entry.Provider,
            entry.Model,
            entry.EstimatedCachedInputTokens,
            entry.WarmedAtUtc);
        return true;
    }

    private static string BuildKey(string functionType, string sessionKey)
        => $"{ModelScoutFunctionEvidence.NormalizeFunctionType(functionType)}|{sessionKey.Trim()}";

    private static string StripEffortSuffix(string model)
    {
        var at = model.LastIndexOf('@');
        return at > 0 ? model[..at] : model;
    }

    private void TrimIfNeeded(DateTimeOffset now)
    {
        if (_entries.Count <= _maxEntries)
        {
            return;
        }

        foreach (var pair in _entries)
        {
            if (now - pair.Value.WarmedAtUtc > _ttl)
            {
                _entries.TryRemove(pair);
            }
        }

        if (_entries.Count <= _maxEntries)
        {
            return;
        }

        var excess = _entries.Count - _maxEntries;
        foreach (var pair in _entries.OrderBy(kv => kv.Value.WarmedAtUtc).Take(excess))
        {
            _entries.TryRemove(pair);
        }
    }
}
