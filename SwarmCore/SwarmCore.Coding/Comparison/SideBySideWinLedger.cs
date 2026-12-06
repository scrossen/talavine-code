namespace SwarmCore.Coding.Comparison;

/// <summary>
/// Privacy-safe outcome receipt for one user-picked side-by-side comparison winner.
/// Never stores prompts, repository content, or model replies—only route labels,
/// Context Engine state, blind flag, timing/tool/token metrics, and the chosen winner.
/// </summary>
public sealed record SideBySideWinEntry(
    string ComparisonId,
    DateTimeOffset RecordedUtc,
    SideBySideComparisonMode Mode,
    bool BlindMode,
    bool DecidedWhileBlind,
    string LeftRoute,
    string RightRoute,
    bool? LeftContextEngineEnabled,
    bool? RightContextEngineEnabled,
    SideBySideContinueChoice Winner,
    SideBySideContinueAction Action,
    double LeftElapsedSeconds,
    double RightElapsedSeconds,
    int LeftTools,
    int RightTools,
    long LeftTokens,
    long RightTokens,
    bool LeftUsedCrystal = false)
{
    public static SideBySideWinEntry FromRecord(
        SideBySideComparisonRecord record,
        SideBySideContinueChoice winner,
        SideBySideContinueAction action)
    {
        ArgumentNullException.ThrowIfNull(record);
        return new SideBySideWinEntry(
            ComparisonId: record.Id,
            RecordedUtc: DateTimeOffset.UtcNow,
            Mode: record.Mode,
            BlindMode: record.BlindMode,
            DecidedWhileBlind: record.LabelsHidden,
            LeftRoute: RouteKey(record.Left),
            RightRoute: RouteKey(record.Right),
            LeftContextEngineEnabled: record.Left.ContextEngineEnabled,
            RightContextEngineEnabled: record.Right.ContextEngineEnabled,
            Winner: winner,
            Action: action,
            LeftElapsedSeconds: Math.Round(record.Left.Elapsed.TotalSeconds, 2),
            RightElapsedSeconds: Math.Round(record.Right.Elapsed.TotalSeconds, 2),
            LeftTools: record.Left.CompletedToolCalls,
            RightTools: record.Right.CompletedToolCalls,
            LeftTokens: record.Left.TotalTokens,
            RightTokens: record.Right.TotalTokens,
            LeftUsedCrystal: record.Left.UsedCrystal);
    }

    private static string RouteKey(SideBySidePaneSnapshot pane)
    {
        if (!string.IsNullOrWhiteSpace(pane.ModelDisplay)) return pane.ModelDisplay.Trim();
        if (!string.IsNullOrWhiteSpace(pane.LaneName) && !string.IsNullOrWhiteSpace(pane.ModelOverride))
            return $"{pane.LaneName.Trim()} ({pane.ModelOverride.Trim()})";
        return pane.LaneName?.Trim() ?? pane.Label;
    }
}

public sealed record SideBySideRouteWinCount(string Route, int Wins, int Losses, int Combines);

/// <summary>Aggregated win-rate summary across recorded side-by-side comparison picks.</summary>
public sealed record SideBySideWinSummary(
    int TotalPicks,
    int BlindPicks,
    int ContextEngineOnWins,
    int ContextEngineOffWins,
    int ContextEngineCombines,
    IReadOnlyList<SideBySideRouteWinCount> ModelRecords,
    int CrystalWins = 0, int MarkdownWins = 0, int CrystalCombines = 0)
{
    public static SideBySideWinSummary Empty { get; } = new(0, 0, 0, 0, 0, []);

    public static SideBySideWinSummary Summarize(IEnumerable<SideBySideWinEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        // Latest pick per ComparisonId wins so re-picking from a saved card updates rather than double-counts.
        var latestById = new Dictionary<string, SideBySideWinEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.ComparisonId)) continue;
            latestById[entry.ComparisonId] = entry;
        }

        if (latestById.Count == 0) return Empty;

        var total = 0;
        var blind = 0;
        var ceOn = 0;
        var ceOff = 0;
        var ceCombine = 0;
        var crystalWins = 0;
        var markdownWins = 0;
        var crystalCombines = 0;
        var routeStats = new Dictionary<string, (int Wins, int Losses, int Combines)>(StringComparer.OrdinalIgnoreCase);

        static void AddRoute(Dictionary<string, (int Wins, int Losses, int Combines)> map, string route, int w, int l, int c)
        {
            if (string.IsNullOrWhiteSpace(route)) return;
            map.TryGetValue(route, out var cur);
            map[route] = (cur.Wins + w, cur.Losses + l, cur.Combines + c);
        }

        foreach (var entry in latestById.Values)
        {
            total++;
            if (entry.DecidedWhileBlind) blind++;

            if (entry.Mode == SideBySideComparisonMode.ContextEngineAb)
            {
                switch (entry.Winner)
                {
                    case SideBySideContinueChoice.Left:
                        if (entry.LeftContextEngineEnabled == true) ceOn++; else ceOff++;
                        break;
                    case SideBySideContinueChoice.Right:
                        if (entry.RightContextEngineEnabled == true) ceOn++; else ceOff++;
                        break;
                    case SideBySideContinueChoice.Combine:
                        ceCombine++;
                        break;
                }
            }
            else if (entry.Mode == SideBySideComparisonMode.MarkdownCrystal)
            {
                if (entry.Winner == SideBySideContinueChoice.Combine) crystalCombines++;
                else if ((entry.Winner == SideBySideContinueChoice.Left) == entry.LeftUsedCrystal) crystalWins++;
                else markdownWins++;
            }
            else if (entry.Mode == SideBySideComparisonMode.ModelVersus)
            {
                switch (entry.Winner)
                {
                    case SideBySideContinueChoice.Left:
                        AddRoute(routeStats, entry.LeftRoute, 1, 0, 0);
                        AddRoute(routeStats, entry.RightRoute, 0, 1, 0);
                        break;
                    case SideBySideContinueChoice.Right:
                        AddRoute(routeStats, entry.RightRoute, 1, 0, 0);
                        AddRoute(routeStats, entry.LeftRoute, 0, 1, 0);
                        break;
                    case SideBySideContinueChoice.Combine:
                        AddRoute(routeStats, entry.LeftRoute, 0, 0, 1);
                        if (!string.Equals(entry.LeftRoute, entry.RightRoute, StringComparison.OrdinalIgnoreCase))
                            AddRoute(routeStats, entry.RightRoute, 0, 0, 1);
                        break;
                }
            }
        }

        var models = routeStats
            .Select(kv => new SideBySideRouteWinCount(kv.Key, kv.Value.Wins, kv.Value.Losses, kv.Value.Combines))
            .OrderByDescending(static r => r.Wins)
            .ThenBy(static r => r.Losses)
            .ThenBy(static r => r.Route, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new SideBySideWinSummary(total, blind, ceOn, ceOff, ceCombine, models, crystalWins, markdownWins, crystalCombines);
    }

    public string? FormatBriefLine()
    {
        if (TotalPicks == 0) return null;
        var parts = new List<string>();
        var ceTotal = ContextEngineOnWins + ContextEngineOffWins + ContextEngineCombines;
        if (ceTotal > 0)
        {
            var cePart = $"Context Engine ON {ContextEngineOnWins}–{ContextEngineOffWins} OFF";
            if (ContextEngineCombines > 0) cePart += $" (+{ContextEngineCombines} combined)";
            parts.Add(cePart);
        }
        if (CrystalWins + MarkdownWins + CrystalCombines > 0)
            parts.Add($"Crystal {CrystalWins}–{MarkdownWins} Markdown ({CrystalCombines} combined)");
        if (ModelRecords.Count > 0)
        {
            var top = ModelRecords.Take(2).Select(static r => $"{r.Route} {r.Wins}W–{r.Losses}L");
            parts.Add("Models: " + string.Join(", ", top));
        }
        if (BlindPicks > 0)
            parts.Add($"{BlindPicks} blind");
        return parts.Count == 0 ? null : $"Your picks ({TotalPicks}): " + string.Join(" · ", parts);
    }
}
