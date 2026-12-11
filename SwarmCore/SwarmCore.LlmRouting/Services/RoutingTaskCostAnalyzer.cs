namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Minimal non-sensitive call telemetry row consumed by <see cref="RoutingTaskCostAnalyzer"/>.
/// Carries no prompt, response, or error text.
/// </summary>
public sealed record RoutingUsageSample(
    string FunctionType,
    string Provider,
    string Model,
    string? SessionId,
    bool WasSuccessful,
    bool FallbackUsed,
    int InputTokens,
    int OutputTokens,
    int TotalTokens,
    int? ResponseTimeMs,
    decimal CostUsd,
    DateTime TimestampUtc);

/// <summary>
/// Per-route task-level economics aggregated across multi-turn sessions.
/// Captures total cost per finished task (including retries, extra turns, and
/// incomplete runs) rather than raw per-call token price.
/// </summary>
public sealed record RoutingTaskRouteSummary(
    string Provider,
    string Model,
    string RouteKey,
    int Tasks,
    int CompletedTasks,
    decimal CompletionRate,
    int TotalCalls,
    decimal AvgCallsPerTask,
    double AvgTokensPerTask,
    decimal TotalCostUsd,
    decimal AvgCostPerTaskUsd,
    decimal MedianCostPerTaskUsd,
    decimal? CostPerCompletedTaskUsd,
    double AvgLatencyPerTaskMs,
    decimal RouteSwitchRate,
    decimal FallbackTaskRate,
    decimal AvgCostPerCallUsd);

public sealed record RoutingTaskFunctionSummary(
    string FunctionType,
    int AttributedTasks,
    int CompletedTasks,
    int UnattributedCalls,
    decimal? ObservationalBaselineCostPerCompletedTaskUsd,
    IReadOnlyList<RoutingTaskRouteSummary> Routes,
    IReadOnlyList<string> CostTrapWarnings);

/// <summary>
/// Aggregates call-level telemetry by <c>(FunctionType, SessionId)</c> to surface
/// true cost per completed task, multi-turn looping, and mid-session route switches.
/// </summary>
public static class RoutingTaskCostAnalyzer
{
    private sealed record TaskOutcome(
        string PrimaryProvider,
        string PrimaryModel,
        bool Completed,
        bool SwitchedRoute,
        bool UsedFallback,
        int Calls,
        long TotalTokens,
        decimal TotalCostUsd,
        double? LatencyMs);

    public static IReadOnlyList<RoutingTaskFunctionSummary> Analyze(
        IEnumerable<RoutingUsageSample> samples,
        string? functionFilter = null)
    {
        ArgumentNullException.ThrowIfNull(samples);

        var byFunction = samples
            .Where(s => !string.IsNullOrWhiteSpace(s.FunctionType))
            .Where(s => functionFilter is null
                        || string.Equals(s.FunctionType, functionFilter, StringComparison.OrdinalIgnoreCase))
            .GroupBy(s => s.FunctionType.Trim(), StringComparer.OrdinalIgnoreCase);

        var summaries = new List<RoutingTaskFunctionSummary>();
        foreach (var fnGroup in byFunction)
        {
            var unattributedCalls = 0;
            var sessionGroups = new Dictionary<string, List<RoutingUsageSample>>(StringComparer.OrdinalIgnoreCase);

            foreach (var sample in fnGroup)
            {
                if (string.IsNullOrWhiteSpace(sample.SessionId))
                {
                    unattributedCalls++;
                    continue;
                }

                var sid = sample.SessionId.Trim();
                if (!sessionGroups.TryGetValue(sid, out var list))
                {
                    list = [];
                    sessionGroups[sid] = list;
                }
                list.Add(sample);
            }

            if (sessionGroups.Count == 0 && unattributedCalls == 0)
            {
                continue;
            }

            var tasks = new List<TaskOutcome>(sessionGroups.Count);
            foreach (var list in sessionGroups.Values)
            {
                var ordered = list.OrderBy(s => s.TimestampUtc).ToList();
                var first = ordered[0];
                var last = ordered[^1];
                var primaryProvider = (first.Provider ?? "unknown").Trim();
                var primaryModel = (first.Model ?? "unknown").Trim();

                var distinctRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long tokens = 0;
                decimal cost = 0m;
                double latencySum = 0d;
                var hasLatency = false;
                var usedFallback = false;

                foreach (var call in ordered)
                {
                    distinctRoutes.Add($"{(call.Provider ?? "unknown").Trim()}/{(call.Model ?? "unknown").Trim()}");
                    tokens += call.TotalTokens > 0
                        ? call.TotalTokens
                        : Math.Max(0, call.InputTokens) + Math.Max(0, call.OutputTokens);
                    cost += call.CostUsd;
                    if (call.ResponseTimeMs is > 0 and var ms)
                    {
                        latencySum += ms;
                        hasLatency = true;
                    }
                    if (call.FallbackUsed)
                    {
                        usedFallback = true;
                    }
                }

                tasks.Add(new TaskOutcome(
                    primaryProvider,
                    primaryModel,
                    last.WasSuccessful,
                    SwitchedRoute: distinctRoutes.Count > 1,
                    UsedFallback: usedFallback,
                    Calls: ordered.Count,
                    TotalTokens: tokens,
                    TotalCostUsd: cost,
                    LatencyMs: hasLatency ? latencySum : null));
            }

            var routeSummaries = tasks
                .GroupBy(t => $"{t.PrimaryProvider}/{t.PrimaryModel}", StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var taskCount = group.Count();
                    var completed = group.Count(t => t.Completed);
                    var totalCalls = group.Sum(t => t.Calls);
                    var totalCost = group.Sum(t => t.TotalCostUsd);
                    var sortedCosts = group.Select(t => t.TotalCostUsd).OrderBy(c => c).ToArray();
                    var medianCost = Median(sortedCosts);
                    var latencies = group.Where(t => t.LatencyMs is not null).Select(t => t.LatencyMs!.Value).ToArray();
                    var firstTask = group.First();

                    return new RoutingTaskRouteSummary(
                        firstTask.PrimaryProvider,
                        firstTask.PrimaryModel,
                        group.Key,
                        Tasks: taskCount,
                        CompletedTasks: completed,
                        CompletionRate: taskCount > 0 ? completed / (decimal)taskCount : 0m,
                        TotalCalls: totalCalls,
                        AvgCallsPerTask: taskCount > 0 ? totalCalls / (decimal)taskCount : 0m,
                        AvgTokensPerTask: taskCount > 0 ? group.Average(t => (double)t.TotalTokens) : 0d,
                        TotalCostUsd: totalCost,
                        AvgCostPerTaskUsd: taskCount > 0 ? totalCost / taskCount : 0m,
                        MedianCostPerTaskUsd: medianCost,
                        CostPerCompletedTaskUsd: completed > 0 ? totalCost / completed : null,
                        AvgLatencyPerTaskMs: latencies.Length > 0 ? latencies.Average() : 0d,
                        RouteSwitchRate: taskCount > 0 ? group.Count(t => t.SwitchedRoute) / (decimal)taskCount : 0m,
                        FallbackTaskRate: taskCount > 0 ? group.Count(t => t.UsedFallback) / (decimal)taskCount : 0m,
                        AvgCostPerCallUsd: totalCalls > 0 ? totalCost / totalCalls : 0m);
                })
                .OrderByDescending(r => r.Tasks)
                .ThenBy(r => r.RouteKey, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var totalFunctionCompleted = tasks.Count(t => t.Completed);
            var totalFunctionCost = tasks.Sum(t => t.TotalCostUsd);
            decimal? baseline = totalFunctionCompleted > 0
                ? totalFunctionCost / totalFunctionCompleted
                : null;

            var warnings = FindCostTraps(routeSummaries);

            summaries.Add(new RoutingTaskFunctionSummary(
                fnGroup.Key,
                AttributedTasks: tasks.Count,
                CompletedTasks: totalFunctionCompleted,
                UnattributedCalls: unattributedCalls,
                ObservationalBaselineCostPerCompletedTaskUsd: baseline,
                Routes: routeSummaries,
                CostTrapWarnings: warnings));
        }

        return summaries
            .OrderByDescending(s => s.AttributedTasks)
            .ThenBy(s => s.FunctionType, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IReadOnlyList<string> FindCostTraps(IReadOnlyList<RoutingTaskRouteSummary> routes)
    {
        var warnings = new List<string>();
        foreach (var candidate in routes)
        {
            if (candidate.Tasks < 3 || candidate.CompletedTasks < 1 || candidate.CostPerCompletedTaskUsd is not { } candidateTaskCost)
            {
                continue;
            }

            var better = routes
                .Where(other => !string.Equals(other.RouteKey, candidate.RouteKey, StringComparison.OrdinalIgnoreCase)
                                && other.CompletedTasks >= 3
                                && other.CostPerCompletedTaskUsd is { } otherTaskCost
                                && candidate.AvgCostPerCallUsd < other.AvgCostPerCallUsd
                                && candidateTaskCost > otherTaskCost * 1.10m)
                .OrderBy(other => other.CostPerCompletedTaskUsd!.Value)
                .FirstOrDefault();

            if (better is not null)
            {
                warnings.Add(
                    $"{candidate.RouteKey} looks cheaper per call (${candidate.AvgCostPerCallUsd:0.####}/call vs ${better.AvgCostPerCallUsd:0.####}) "
                    + $"but costs more per completed task (${candidateTaskCost:0.####} at {candidate.CompletionRate:P0} completion, {candidate.AvgCallsPerTask:0.0} calls/task "
                    + $"vs {better.RouteKey} at ${better.CostPerCompletedTaskUsd!.Value:0.####} and {better.CompletionRate:P0} completion).");
            }
        }
        return warnings;
    }

    private static decimal Median(decimal[] sorted)
    {
        if (sorted.Length == 0) return 0m;
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1
            ? sorted[mid]
            : (sorted[mid - 1] + sorted[mid]) / 2m;
    }
}
