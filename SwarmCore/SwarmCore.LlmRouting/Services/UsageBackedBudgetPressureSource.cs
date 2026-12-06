using SwarmCore.Abstractions.LlmRouting;
using Microsoft.Extensions.Logging;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Computes <see cref="BudgetPressureSnapshot"/> from current-month usage via
/// <see cref="ILlmUsageTracker.GetCostSummaryAsync"/>, divided by the user's configured
/// monthly cap on <see cref="RoutingPolicy"/>. Caches the result for 60 seconds so the
/// router doesn't hit the usage DB on every call. When a monthly budget is configured
/// and the usage store fails, retains the last-known-good snapshot or fails conservative
/// with a short 10-second retry TTL instead of caching <c>Unconstrained</c>.
/// </summary>
public sealed class UsageBackedBudgetPressureSource : IBudgetPressureSource
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FailureRetryTtl = TimeSpan.FromSeconds(10);

    private readonly ILlmUsageTracker _usageTracker;
    private readonly IRoutingPolicyStore _policyStore;
    private readonly ILogger<UsageBackedBudgetPressureSource> _logger;
    private readonly Func<DateTimeOffset> _utcNow;

    private BudgetPressureSnapshot _cached = BudgetPressureSnapshot.Unconstrained;
    private long _cacheExpiresAtUtcTicks = DateTimeOffset.MinValue.UtcTicks;
    private bool _hasLoadedSnapshot;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public UsageBackedBudgetPressureSource(
        ILlmUsageTracker usageTracker,
        IRoutingPolicyStore policyStore,
        ILogger<UsageBackedBudgetPressureSource> logger)
        : this(usageTracker, policyStore, logger, utcNow: null)
    {
    }

    internal UsageBackedBudgetPressureSource(
        ILlmUsageTracker usageTracker,
        IRoutingPolicyStore policyStore,
        ILogger<UsageBackedBudgetPressureSource> logger,
        Func<DateTimeOffset>? utcNow)
    {
        _usageTracker = usageTracker;
        _policyStore = policyStore;
        _logger = logger;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<BudgetPressureSnapshot> GetCurrentAsync(CancellationToken ct = default)
    {
        if (_utcNow().UtcTicks < Interlocked.Read(ref _cacheExpiresAtUtcTicks))
        {
            return Volatile.Read(ref _cached);
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var nowOffset = _utcNow();
            if (nowOffset.UtcTicks < Interlocked.Read(ref _cacheExpiresAtUtcTicks))
            {
                return Volatile.Read(ref _cached);
            }

            var policy = await _policyStore.GetAsync(ct).ConfigureAwait(false);
            var now = nowOffset.UtcDateTime;
            var startOfMonth = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var endOfMonth = startOfMonth.AddMonths(1);

            decimal monthToDate;
            try
            {
                var summary = await _usageTracker.GetCostSummaryAsync(null, startOfMonth, endOfMonth)
                    .ConfigureAwait(false);
                monthToDate = summary.TotalCost;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(
                    ex,
                    "Budget pressure: failed to read month-to-date usage; falling back conservatively");

                if (policy.MonthlyCloudBudgetUsd is not > 0m)
                {
                    _cached = BudgetPressureSnapshot.Unconstrained;
                }
                else if (_hasLoadedSnapshot)
                {
                    _cached = _cached with
                    {
                        MonthlyBudgetUsd = policy.MonthlyCloudBudgetUsd,
                        BurnFraction = _cached.MonthToDateUsd / policy.MonthlyCloudBudgetUsd.Value,
                    };
                }
                else
                {
                    _cached = new BudgetPressureSnapshot(
                        MonthToDateUsd: policy.MonthlyCloudBudgetUsd.Value,
                        MonthlyBudgetUsd: policy.MonthlyCloudBudgetUsd,
                        BurnFraction: 1.0m,
                        ProjectedMonthUsd: policy.MonthlyCloudBudgetUsd.Value);
                }

                Interlocked.Exchange(ref _cacheExpiresAtUtcTicks, (nowOffset + FailureRetryTtl).UtcTicks);
                return _cached;
            }

            var daysElapsed = Math.Max(1, (now - startOfMonth).TotalDays);
            var daysInMonth = (endOfMonth - startOfMonth).TotalDays;
            var projected = daysInMonth > 0
                ? monthToDate * (decimal)(daysInMonth / daysElapsed)
                : monthToDate;

            var burn = policy.MonthlyCloudBudgetUsd is > 0
                ? monthToDate / policy.MonthlyCloudBudgetUsd.Value
                : 0m;

            _cached = new BudgetPressureSnapshot(
                MonthToDateUsd: monthToDate,
                MonthlyBudgetUsd: policy.MonthlyCloudBudgetUsd,
                BurnFraction: burn,
                ProjectedMonthUsd: projected);
            _hasLoadedSnapshot = true;
            Interlocked.Exchange(ref _cacheExpiresAtUtcTicks, (nowOffset + CacheTtl).UtcTicks);
            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }
}
