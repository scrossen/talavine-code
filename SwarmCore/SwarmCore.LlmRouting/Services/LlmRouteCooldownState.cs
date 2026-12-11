using System.Collections.Concurrent;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Thread-safe, bounded state machine for route-scoped cooldowns, single-caller
/// half-open recovery trials, and exponential refusal backoff (5m -> 10m -> 20m
/// -> 40m -> 60m cap, with RateLimit exempted from doubling).
/// </summary>
public sealed class LlmRouteCooldownState
{
    public const int MaxScopes = 4096;
    public static readonly TimeSpan DefaultMinCooldown = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultMaxCooldown = TimeSpan.FromHours(24);
    public static readonly TimeSpan DefaultRefusalStepCap = TimeSpan.FromMinutes(60);

    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _minCooldown;
    private readonly TimeSpan _maxCooldown;
    private readonly TimeSpan _refusalStepCap;
    private readonly object _gate = new();
    private readonly Dictionary<string, ScopeEntry> _providerEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Provider, string Model), ScopeEntry> _routeEntries = new(RouteKeyComparer.Instance);

    public LlmRouteCooldownState(
        Func<DateTime>? utcNow = null,
        TimeSpan? minCooldown = null,
        TimeSpan? maxCooldown = null,
        TimeSpan? refusalStepCap = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _minCooldown = minCooldown is { } min && min > TimeSpan.Zero ? min : DefaultMinCooldown;
        _maxCooldown = maxCooldown is { } max && max >= _minCooldown ? max : DefaultMaxCooldown;
        _refusalStepCap = refusalStepCap is { } cap && cap >= _minCooldown ? cap : DefaultRefusalStepCap;
    }

    public bool IsProviderAvailable(string providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName)) return true;
        var now = _utcNow();
        lock (_gate)
        {
            if (!_providerEntries.TryGetValue(providerName.Trim(), out var entry))
                return true;
            return IsEntryAvailableLocked(entry, now);
        }
    }

    public bool IsRouteAvailable(string providerName, string? model)
    {
        if (string.IsNullOrWhiteSpace(providerName)) return true;
        var now = _utcNow();
        var trimmedProvider = providerName.Trim();
        lock (_gate)
        {
            if (_providerEntries.TryGetValue(trimmedProvider, out var providerEntry)
                && !IsEntryAvailableLocked(providerEntry, now))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(model)
                && _routeEntries.TryGetValue((trimmedProvider, model.Trim()), out var routeEntry)
                && !IsEntryAvailableLocked(routeEntry, now))
            {
                return false;
            }

            return true;
        }
    }

    public bool IsProviderTrialInFlight(string providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName)) return false;
        lock (_gate)
        {
            return _providerEntries.TryGetValue(providerName.Trim(), out var entry)
                   && entry.TrialOwner is not null;
        }
    }

    public bool HasPendingProviderHalfOpen(string providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName)) return false;
        lock (_gate)
        {
            return _providerEntries.TryGetValue(providerName.Trim(), out var entry)
                   && entry.PendingHalfOpen;
        }
    }

    public TimeSpan RecordCooldown(
        string providerName,
        string? model,
        LlmCooldownScope scope,
        TimeSpan requestedRetryAfter,
        string? reason,
        LlmFailureCategory? category,
        out DateTime untilUtc,
        out int consecutiveFailures)
    {
        var now = _utcNow();
        var trimmedProvider = providerName.Trim();
        var trimmedModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        var effectiveScope = scope == LlmCooldownScope.Route && trimmedModel is null
            ? LlmCooldownScope.Provider
            : scope;

        lock (_gate)
        {
            ScopeEntry entry;
            if (effectiveScope == LlmCooldownScope.Provider)
            {
                if (!_providerEntries.TryGetValue(trimmedProvider, out entry!))
                {
                    EvictIfNeededLocked(_providerEntries, now);
                    entry = new ScopeEntry();
                    _providerEntries[trimmedProvider] = entry;
                }
            }
            else
            {
                var key = (trimmedProvider, trimmedModel!);
                if (!_routeEntries.TryGetValue(key, out entry!))
                {
                    EvictIfNeededLocked(_routeEntries, now);
                    entry = new ScopeEntry();
                    _routeEntries[key] = entry;
                }
            }

            // Never double-step ConsecutiveRefusalSteps when concurrent in-flight
            // requests fail during an already-active cooldown window; only extend
            // UntilUtc if the new request asks for a longer duration (e.g. 2h AuthInvalid).
            if (entry.UntilUtc > now)
            {
                var requestedClamp = Clamp(requestedRetryAfter);
                var requestedUntil = now + requestedClamp;
                if (requestedUntil > entry.UntilUtc)
                {
                    entry.UntilUtc = requestedUntil;
                    entry.RecordedAtUtc = now;
                    entry.Reason = reason ?? entry.Reason;
                    entry.Category = reason is not null ? category : category ?? entry.Category;
                    entry.PendingHalfOpen = true;
                    entry.TrialOwner = null;
                    untilUtc = entry.UntilUtc;
                    consecutiveFailures = entry.ConsecutiveRefusalSteps;
                    return requestedClamp;
                }

                untilUtc = entry.UntilUtc;
                consecutiveFailures = entry.ConsecutiveRefusalSteps;
                return entry.UntilUtc - now;
            }

            var effectiveSpan = ComputeNextDurationLocked(entry, requestedRetryAfter, category);
            var candidateUntil = now + effectiveSpan;

            entry.UntilUtc = candidateUntil;
            entry.RecordedAtUtc = now;
            entry.Reason = reason ?? entry.Reason;
            entry.Category = reason is not null ? category : category ?? entry.Category;
            entry.PendingHalfOpen = true;
            entry.TrialOwner = null;

            untilUtc = entry.UntilUtc;
            consecutiveFailures = entry.ConsecutiveRefusalSteps;
            return effectiveSpan;
        }
    }

    /// <summary>
    /// Synchronizes an externally persisted provider cooldown (e.g. SQLite hydration)
    /// into the in-memory half-open state without overwriting newer local refusal steps.
    /// </summary>
    public void SyncProviderEntry(
        string providerName,
        DateTime untilUtc,
        string? reason,
        DateTime recordedAtUtc,
        LlmFailureCategory? category)
    {
        if (string.IsNullOrWhiteSpace(providerName)) return;
        var now = _utcNow();
        var trimmed = providerName.Trim();
        lock (_gate)
        {
            if (!_providerEntries.TryGetValue(trimmed, out var entry))
            {
                EvictIfNeededLocked(_providerEntries, now);
                entry = new ScopeEntry();
                _providerEntries[trimmed] = entry;
            }

            if (untilUtc >= entry.UntilUtc)
            {
                entry.UntilUtc = untilUtc;
                entry.Reason = reason;
                entry.RecordedAtUtc = recordedAtUtc;
                entry.Category = category;
                if (untilUtc > now)
                {
                    entry.PendingHalfOpen = true;
                }
            }
        }
    }

    /// <summary>
    /// Synchronizes an externally persisted route cooldown (from SQLite or boss-worker
    /// sync) into the in-memory state machine without shortening newer local state.
    /// </summary>
    public void SyncRouteEntry(
        string providerName,
        string model,
        DateTime untilUtc,
        string? reason,
        DateTime recordedAtUtc,
        LlmFailureCategory? category,
        int consecutiveFailures = 0)
    {
        if (string.IsNullOrWhiteSpace(providerName) || string.IsNullOrWhiteSpace(model)) return;
        var now = _utcNow();
        var key = (providerName.Trim(), model.Trim());
        lock (_gate)
        {
            if (!_routeEntries.TryGetValue(key, out var entry))
            {
                EvictIfNeededLocked(_routeEntries, now);
                entry = new ScopeEntry();
                _routeEntries[key] = entry;
            }

            if (untilUtc >= entry.UntilUtc)
            {
                entry.UntilUtc = untilUtc;
                entry.Reason = reason;
                entry.RecordedAtUtc = recordedAtUtc;
                entry.Category = category;
                entry.ConsecutiveRefusalSteps = Math.Max(entry.ConsecutiveRefusalSteps, consecutiveFailures);
                if (untilUtc > now)
                {
                    entry.PendingHalfOpen = true;
                }
            }
        }
    }

    /// <summary>
    /// Removes in-memory route cooldown entries no longer backed by persisted state,
    /// except active half-open trial leases currently in flight.
    /// </summary>
    public void PruneRoutesNotIn(IReadOnlyCollection<(string Provider, string Model)> retainedKeys)
    {
        var retained = new HashSet<(string Provider, string Model)>(
            retainedKeys.Select(k => (k.Provider.Trim(), k.Model.Trim())),
            RouteKeyComparer.Instance);
        lock (_gate)
        {
            if (_routeEntries.Count == 0) return;
            List<(string Provider, string Model)>? toRemove = null;
            foreach (var kv in _routeEntries)
            {
                if (!retained.Contains(kv.Key)
                    && !kv.Value.PendingHalfOpen
                    && kv.Value.TrialOwner is null)
                {
                    toRemove ??= [];
                    toRemove.Add(kv.Key);
                }
            }

            if (toRemove is not null)
            {
                foreach (var key in toRemove)
                {
                    _routeEntries.Remove(key);
                }
            }
        }
    }

    public bool TryAcquireRecoveryTrial(
        string providerName,
        string? model,
        Action<string, string?, LlmCooldownScope, LlmFailureCategory?, TimeSpan?, int>? onFailure,
        Action<string, string?, LlmCooldownScope>? onSuccess,
        out ILlmCooldownRecoveryLease? lease)
    {
        lease = null;
        if (string.IsNullOrWhiteSpace(providerName)) return true;

        var now = _utcNow();
        var trimmedProvider = providerName.Trim();
        var trimmedModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();

        lock (_gate)
        {
            if (_providerEntries.TryGetValue(trimmedProvider, out var providerEntry))
            {
                if (providerEntry.UntilUtc > now)
                    return false;

                if (providerEntry.TrialOwner is not null)
                    return false;
            }

            ScopeEntry? routeEntry = null;
            if (trimmedModel is not null
                && _routeEntries.TryGetValue((trimmedProvider, trimmedModel), out routeEntry))
            {
                if (routeEntry.UntilUtc > now)
                    return false;

                if (routeEntry.TrialOwner is not null)
                    return false;
            }

            if (providerEntry is { PendingHalfOpen: true })
            {
                var owner = new object();
                providerEntry.TrialOwner = owner;
                lease = new RecoveryLease(
                    this, trimmedProvider, trimmedModel, LlmCooldownScope.Provider,
                    owner, onFailure, onSuccess);
                return true;
            }

            if (routeEntry is { PendingHalfOpen: true })
            {
                var owner = new object();
                routeEntry.TrialOwner = owner;
                lease = new RecoveryLease(
                    this, trimmedProvider, trimmedModel, LlmCooldownScope.Route,
                    owner, onFailure, onSuccess);
                return true;
            }

            return true;
        }
    }

    public void RecordSuccess(string providerName, string? model)
        => RecordSuccessWithResult(providerName, model);

    public bool RecordSuccessWithResult(string providerName, string? model)
    {
        if (string.IsNullOrWhiteSpace(providerName)) return false;
        var now = _utcNow();
        var trimmedProvider = providerName.Trim();
        var trimmedModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        var removed = false;

        lock (_gate)
        {
            if (_providerEntries.TryGetValue(trimmedProvider, out var providerEntry)
                && providerEntry.UntilUtc <= now)
            {
                _providerEntries.Remove(trimmedProvider);
                removed = true;
            }

            if (trimmedModel is not null
                && _routeEntries.TryGetValue((trimmedProvider, trimmedModel), out var routeEntry)
                && routeEntry.UntilUtc <= now)
            {
                _routeEntries.Remove((trimmedProvider, trimmedModel));
                removed = true;
            }
        }

        return removed;
    }

    public void ClearRoute(string providerName, string model)
    {
        if (string.IsNullOrWhiteSpace(providerName) || string.IsNullOrWhiteSpace(model)) return;
        var key = (providerName.Trim(), model.Trim());
        lock (_gate)
        {
            _routeEntries.Remove(key);
        }
    }

    public void ClearProvider(string providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName)) return;
        var trimmed = providerName.Trim();
        lock (_gate)
        {
            _providerEntries.Remove(trimmed);
            var routeKeys = _routeEntries.Keys
                .Where(k => string.Equals(k.Provider, trimmed, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var key in routeKeys)
            {
                _routeEntries.Remove(key);
            }
        }
    }

    public int ClearExpired()
    {
        var now = _utcNow();
        var removed = 0;
        lock (_gate)
        {
            var expiredProviders = _providerEntries
                .Where(kv => kv.Value.UntilUtc <= now && !kv.Value.PendingHalfOpen && kv.Value.TrialOwner is null)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in expiredProviders)
            {
                _providerEntries.Remove(key);
                removed++;
            }

            var expiredRoutes = _routeEntries
                .Where(kv => kv.Value.UntilUtc <= now && !kv.Value.PendingHalfOpen && kv.Value.TrialOwner is null)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in expiredRoutes)
            {
                _routeEntries.Remove(key);
                removed++;
            }
        }

        return removed;
    }

    public IReadOnlyList<LlmRouteCooldownRecord> GetActiveRouteCooldowns()
    {
        var now = _utcNow();
        lock (_gate)
        {
            return _routeEntries
                .Where(kv => kv.Value.UntilUtc > now)
                .Select(kv => new LlmRouteCooldownRecord(
                    kv.Key.Provider,
                    kv.Key.Model,
                    kv.Value.UntilUtc,
                    kv.Value.Reason,
                    kv.Value.RecordedAtUtc,
                    kv.Value.Category,
                    kv.Value.ConsecutiveRefusalSteps))
                .ToList();
        }
    }

    private TimeSpan ComputeNextDurationLocked(
        ScopeEntry entry,
        TimeSpan requestedRetryAfter,
        LlmFailureCategory? category)
    {
        var clampedRequested = Clamp(requestedRetryAfter);
        if (category == LlmFailureCategory.RateLimit)
        {
            // RateLimit cooldowns never exponentially double across consecutive hits.
            return clampedRequested;
        }

        // First refusal uses the requested/min duration; subsequent consecutive
        // failures (including failed half-open recovery trials) step up 5m -> 10m
        // -> 20m -> 40m -> 60m cap, unless a larger explicit duration was requested
        // (such as QuotaExhausted 6h or AuthInvalid 2h).
        var step = entry.ConsecutiveRefusalSteps;
        entry.ConsecutiveRefusalSteps = Math.Min(step + 1, 10);

        if (step == 0)
        {
            return clampedRequested;
        }

        var factor = 1 << Math.Min(step, 10);
        var steppedTicks = _minCooldown.Ticks * factor;
        var stepped = steppedTicks > _refusalStepCap.Ticks
            ? _refusalStepCap
            : TimeSpan.FromTicks(steppedTicks);

        return clampedRequested > stepped ? clampedRequested : Clamp(stepped);
    }

    private static bool IsEntryAvailableLocked(ScopeEntry entry, DateTime now)
    {
        if (entry.UntilUtc > now)
            return false;

        if (entry.TrialOwner is not null)
            return false;

        return true;
    }

    private TimeSpan Clamp(TimeSpan span)
    {
        if (span < _minCooldown) return _minCooldown;
        if (span > _maxCooldown) return _maxCooldown;
        return span;
    }

    private void CompleteLeaseSuccess(
        string providerName,
        string? model,
        LlmCooldownScope scope,
        object owner)
    {
        lock (_gate)
        {
            if (scope == LlmCooldownScope.Provider)
            {
                if (_providerEntries.TryGetValue(providerName, out var entry)
                    && ReferenceEquals(entry.TrialOwner, owner))
                {
                    _providerEntries.Remove(providerName);
                }
            }
            else if (model is not null)
            {
                var key = (providerName, model);
                if (_routeEntries.TryGetValue(key, out var entry)
                    && ReferenceEquals(entry.TrialOwner, owner))
                {
                    _routeEntries.Remove(key);
                }
            }
        }
    }

    private TimeSpan CompleteLeaseFailure(
        string providerName,
        string? model,
        LlmCooldownScope scope,
        object owner,
        LlmFailureCategory? category,
        TimeSpan? retryAfter,
        out int consecutiveFailures)
    {
        var now = _utcNow();
        lock (_gate)
        {
            ScopeEntry? entry = null;
            if (scope == LlmCooldownScope.Provider)
            {
                _providerEntries.TryGetValue(providerName, out entry);
            }
            else if (model is not null)
            {
                _routeEntries.TryGetValue((providerName, model), out entry);
            }

            if (entry is null || !ReferenceEquals(entry.TrialOwner, owner))
            {
                consecutiveFailures = 0;
                return Clamp(retryAfter ?? _minCooldown);
            }

            entry.TrialOwner = null;
            var requested = retryAfter ?? _minCooldown;
            var duration = ComputeNextDurationLocked(entry, requested, category);
            entry.UntilUtc = now + duration;
            entry.RecordedAtUtc = now;
            entry.Category = category ?? entry.Category;
            entry.PendingHalfOpen = true;
            consecutiveFailures = entry.ConsecutiveRefusalSteps;
            return duration;
        }
    }

    private void ReleaseLeaseAborted(
        string providerName,
        string? model,
        LlmCooldownScope scope,
        object owner)
    {
        lock (_gate)
        {
            ScopeEntry? entry = null;
            if (scope == LlmCooldownScope.Provider)
            {
                _providerEntries.TryGetValue(providerName, out entry);
            }
            else if (model is not null)
            {
                _routeEntries.TryGetValue((providerName, model), out entry);
            }

            if (entry is not null && ReferenceEquals(entry.TrialOwner, owner))
            {
                entry.TrialOwner = null;
            }
        }
    }

    private static void EvictIfNeededLocked<TKey>(Dictionary<TKey, ScopeEntry> map, DateTime now)
        where TKey : notnull
    {
        if (map.Count < MaxScopes) return;

        // First evict settled/expired entries without active trials.
        var toRemove = new List<TKey>();
        foreach (var (key, value) in map)
        {
            if (value.UntilUtc <= now && value.TrialOwner is null)
                toRemove.Add(key);
        }

        foreach (var key in toRemove)
        {
            map.Remove(key);
        }

        if (map.Count < MaxScopes) return;

        // Otherwise evict the oldest recorded entry without an active trial.
        TKey? oldestKey = default;
        var oldestTime = DateTime.MaxValue;
        var found = false;
        foreach (var (key, value) in map)
        {
            if (value.TrialOwner is not null) continue;
            if (!found || value.RecordedAtUtc < oldestTime)
            {
                oldestKey = key;
                oldestTime = value.RecordedAtUtc;
                found = true;
            }
        }

        if (found && oldestKey is not null)
        {
            map.Remove(oldestKey);
        }
    }

    private sealed class ScopeEntry
    {
        public DateTime UntilUtc { get; set; }
        public DateTime RecordedAtUtc { get; set; }
        public string? Reason { get; set; }
        public LlmFailureCategory? Category { get; set; }
        public int ConsecutiveRefusalSteps { get; set; }
        public bool PendingHalfOpen { get; set; }
        public object? TrialOwner { get; set; }
    }

    private sealed class RouteKeyComparer : IEqualityComparer<(string Provider, string Model)>
    {
        public static readonly RouteKeyComparer Instance = new();

        public bool Equals((string Provider, string Model) x, (string Provider, string Model) y)
            => string.Equals(x.Provider, y.Provider, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.Model, y.Model, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Provider, string Model) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Provider),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Model));
    }

    private sealed class RecoveryLease : ILlmCooldownRecoveryLease
    {
        private readonly LlmRouteCooldownState _state;
        private readonly LlmCooldownScope _scope;
        private readonly object _owner;
        private readonly Action<string, string?, LlmCooldownScope, LlmFailureCategory?, TimeSpan?, int>? _onFailure;
        private readonly Action<string, string?, LlmCooldownScope>? _onSuccess;
        private int _completed;

        public RecoveryLease(
            LlmRouteCooldownState state,
            string providerName,
            string? model,
            LlmCooldownScope scope,
            object owner,
            Action<string, string?, LlmCooldownScope, LlmFailureCategory?, TimeSpan?, int>? onFailure,
            Action<string, string?, LlmCooldownScope>? onSuccess)
        {
            _state = state;
            ProviderName = providerName;
            Model = model;
            _scope = scope;
            _owner = owner;
            _onFailure = onFailure;
            _onSuccess = onSuccess;
        }

        public string ProviderName { get; }
        public string? Model { get; }

        public void ReportSuccess()
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            _state.CompleteLeaseSuccess(ProviderName, Model, _scope, _owner);
            _onSuccess?.Invoke(ProviderName, Model, _scope);
        }

        public void ReportFailure(LlmFailureCategory? category, TimeSpan? retryAfter = null)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            var duration = _state.CompleteLeaseFailure(
                ProviderName, Model, _scope, _owner, category, retryAfter, out var consecutiveFailures);
            _onFailure?.Invoke(ProviderName, Model, _scope, category, duration, consecutiveFailures);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            _state.ReleaseLeaseAborted(ProviderName, Model, _scope, _owner);
        }
    }
}
