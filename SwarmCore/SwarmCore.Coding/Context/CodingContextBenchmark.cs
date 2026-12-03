using System.Diagnostics;
using System.Globalization;
using System.Text;
using SwarmCore.HarnessLearning;

namespace SwarmCore.Coding.Context;

/// <summary>One labeled retrieval evaluation case for <see cref="CodingContextBenchmarkRunner"/>.</summary>
public sealed record CodingContextRetrievalCase(
    string Id,
    string Split,
    string Query,
    IReadOnlyList<string> RequiredSourceSubstrings,
    IReadOnlyList<string> RelevantSourceSubstrings,
    IReadOnlyList<string> ForbiddenSourceSubstrings,
    int RecallK = 6,
    string? ExpectedSnippetSubstring = null,
    string? LiveEditRelativePath = null,
    string? LiveEditAppendText = null);

public sealed record CodingContextRetrievalCaseResult(
    string Id,
    string Split,
    string Query,
    int RecallK,
    double RecallAtK,
    double PrecisionAtK,
    int DecoyHits,
    bool SnippetMatched,
    bool LiveEditVerified,
    bool WithinWireBudget,
    int WireCharacters,
    int EstimatedTokens,
    int SourceCount,
    double ElapsedMs,
    IReadOnlyList<string> ReturnedSources)
{
    public bool Passed => RecallAtK >= 1.0 && DecoyHits == 0 && SnippetMatched && LiveEditVerified && WithinWireBudget;
}

public sealed record CodingContextSplitMetrics(
    string Split,
    int CaseCount,
    int PassedCount,
    double MeanRecallAtK,
    double MeanPrecisionAtK,
    int TotalDecoyHits,
    double MeanWireCharacters,
    double MeanEstimatedTokens,
    double P50ElapsedMs,
    double P95ElapsedMs);

public sealed record CodingContextRetrievalBenchmarkReport(
    DateTimeOffset GeneratedAtUtc,
    string CorpusLabel,
    int MaxWireTokens,
    IReadOnlyList<CodingContextSplitMetrics> Splits,
    IReadOnlyList<CodingContextRetrievalCaseResult> Cases)
{
    public bool AllPassed => Cases.Count > 0 && Cases.All(static c => c.Passed);

    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Talavine Code — Context Engine Retrieval & Freshness Benchmark");
        sb.AppendLine();
        sb.AppendLine($"- **Generated (UTC):** `{GeneratedAtUtc:yyyy-MM-dd HH:mm:ss}Z`");
        sb.AppendLine($"- **Corpus:** `{CorpusLabel}`");
        sb.AppendLine($"- **Wire-token ceiling:** `{MaxWireTokens}` tokens (`{MaxWireTokens * 4}` chars)");
        sb.AppendLine($"- **Overall:** `{Cases.Count(static c => c.Passed)}/{Cases.Count}` passed");
        sb.AppendLine();
        sb.AppendLine("## Split summary");
        sb.AppendLine();
        sb.AppendLine("| Split | Cases | Passed | Mean Recall@K | Mean Precision@K | Decoy hits | Mean wire chars | p50 ms | p95 ms |");
        sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var s in Splits)
        {
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "| `{0}` | {1} | {2}/{1} | {3:P1} | {4:P1} | {5} | {6:0} | {7:0.0} | {8:0.0} |",
                s.Split, s.CaseCount, s.PassedCount, s.MeanRecallAtK, s.MeanPrecisionAtK,
                s.TotalDecoyHits, s.MeanWireCharacters, s.P50ElapsedMs, s.P95ElapsedMs));
        }
        sb.AppendLine();
        sb.AppendLine("## Per-case results");
        sb.AppendLine();
        sb.AppendLine("| Case | Split | Pass | Recall@K | Precision@K | Decoys | Wire chars | ms | Returned sources |");
        sb.AppendLine("| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | --- |");
        foreach (var c in Cases)
        {
            var srcs = c.ReturnedSources.Count == 0
                ? "_none_"
                : string.Join(", ", c.ReturnedSources.Take(4).Select(static s => "`" + s.Replace("|", "/") + "`"));
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "| `{0}` | `{1}` | {2} | {3:P0} | {4:P0} | {5} | {6} | {7:0.0} | {8} |",
                c.Id, c.Split, c.Passed ? "PASS" : "FAIL", c.RecallAtK, c.PrecisionAtK,
                c.DecoyHits, c.WireCharacters, c.ElapsedMs, srcs));
        }
        return sb.ToString();
    }
}

/// <summary>
/// Deterministic, provider-free benchmark evaluating retrieval recall@K, precision@K,
/// decoy rejection, wire-budget compliance, latency, and live <c>.md</c> edit freshness.
/// </summary>
public static class CodingContextBenchmarkRunner
{
    public static async Task<CodingContextRetrievalBenchmarkReport> RunRetrievalAsync(
        ICodingContextPackEngine engine,
        string workspaceRoot,
        string corpusLabel,
        IReadOnlyList<CodingContextRetrievalCase> cases,
        CodingContextEngineOptions? options = null,
        string? userExtensionsDirectory = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(cases);

        var effectiveOpts = options ?? new CodingContextEngineOptions();
        var maxWireChars = effectiveOpts.MaxWireTokens * 4;
        var results = new List<CodingContextRetrievalCaseResult>(cases.Count);

        foreach (var test in cases)
        {
            ct.ThrowIfCancellationRequested();

            // Optional live-edit freshness check: mutate an existing .md file right before querying,
            // then restore its exact original bytes in finally so the workspace stays clean.
            string? liveEditFullPath = null;
            byte[]? originalBytes = null;
            if (!string.IsNullOrWhiteSpace(test.LiveEditRelativePath) && !string.IsNullOrWhiteSpace(test.LiveEditAppendText))
            {
                liveEditFullPath = Path.GetFullPath(Path.Combine(workspaceRoot, test.LiveEditRelativePath));
                if (File.Exists(liveEditFullPath))
                {
                    originalBytes = await File.ReadAllBytesAsync(liveEditFullPath, ct).ConfigureAwait(false);
                    var updated = Encoding.UTF8.GetString(originalBytes) + Environment.NewLine + test.LiveEditAppendText;
                    await File.WriteAllTextAsync(liveEditFullPath, updated, Encoding.UTF8, ct).ConfigureAwait(false);
                    // Ensure mtime advances even on coarse filesystems.
                    File.SetLastWriteTimeUtc(liveEditFullPath, DateTime.UtcNow.AddSeconds(2));
                }
            }

            try
            {
                var sw = Stopwatch.StartNew();
                var pack = await engine.BuildAsync(new CodingContextQueryRequest
                {
                    WorkspaceRoot = workspaceRoot,
                    Query = test.Query,
                    Purpose = "retrieval-benchmark",
                    UserExtensionsDirectory = userExtensionsDirectory,
                    OptionsOverride = effectiveOpts
                }, ct).ConfigureAwait(false);
                sw.Stop();

                var topSources = pack.Sources.Take(Math.Max(1, test.RecallK)).ToArray();
                var labels = topSources.Select(static s => $"{s.Kind}:{s.RecordId ?? s.Title}").ToArray();

                bool MatchesAny(string sourceText, IReadOnlyList<string> needles)
                    => needles.Any(n => sourceText.Contains(n, StringComparison.OrdinalIgnoreCase));

                var matchedRequired = test.RequiredSourceSubstrings.Count == 0
                    ? 1.0
                    : (double)test.RequiredSourceSubstrings.Count(req =>
                        labels.Any(l => l.Contains(req, StringComparison.OrdinalIgnoreCase)))
                      / test.RequiredSourceSubstrings.Count;

                var relevantPool = test.RequiredSourceSubstrings
                    .Concat(test.RelevantSourceSubstrings)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var relevantReturned = labels.Count(l => MatchesAny(l, relevantPool));
                var precision = labels.Length == 0
                    ? (relevantPool.Length == 0 ? 1.0 : 0.0)
                    : (double)relevantReturned / labels.Length;

                var decoyHits = labels.Count(l => MatchesAny(l, test.ForbiddenSourceSubstrings));
                var combinedText = string.Join("\n", pack.Items.Select(static i => i.Text)).Replace("\r\n", "\n");
                var snippetMatched = string.IsNullOrWhiteSpace(test.ExpectedSnippetSubstring)
                    || combinedText.Contains(test.ExpectedSnippetSubstring, StringComparison.OrdinalIgnoreCase);
                var normalizedLiveEdit = test.LiveEditAppendText?.Replace("\r\n", "\n").Trim();
                var liveEditVerified = string.IsNullOrWhiteSpace(normalizedLiveEdit)
                    || combinedText.Contains(normalizedLiveEdit, StringComparison.OrdinalIgnoreCase);
                var withinBudget = pack.WireCharacters <= maxWireChars && !pack.HasBlockingAuditFailure;

                results.Add(new CodingContextRetrievalCaseResult(
                    test.Id,
                    test.Split,
                    test.Query,
                    test.RecallK,
                    Math.Round(matchedRequired, 4),
                    Math.Round(precision, 4),
                    decoyHits,
                    snippetMatched,
                    liveEditVerified,
                    withinBudget,
                    pack.WireCharacters,
                    pack.EstimatedTokens,
                    pack.Sources.Count,
                    Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    labels));
            }
            finally
            {
                if (liveEditFullPath is not null && originalBytes is not null)
                {
                    await File.WriteAllBytesAsync(liveEditFullPath, originalBytes, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        var splits = results
            .GroupBy(static r => r.Split, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var arr = g.ToArray();
                var latencies = arr.Select(static x => x.ElapsedMs).OrderBy(static x => x).ToArray();
                return new CodingContextSplitMetrics(
                    g.Key,
                    arr.Length,
                    arr.Count(static x => x.Passed),
                    Math.Round(arr.Average(static x => x.RecallAtK), 4),
                    Math.Round(arr.Average(static x => x.PrecisionAtK), 4),
                    arr.Sum(static x => x.DecoyHits),
                    Math.Round(arr.Average(static x => x.WireCharacters), 1),
                    Math.Round(arr.Average(static x => x.EstimatedTokens), 1),
                    Percentile(latencies, 0.50),
                    Percentile(latencies, 0.95));
            })
            .ToArray();

        return new CodingContextRetrievalBenchmarkReport(
            DateTimeOffset.UtcNow,
            corpusLabel,
            effectiveOpts.MaxWireTokens,
            splits,
            results);
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
    }
}

/// <summary>One paired OFF-vs-ON live coding task summary for publishable benchmark reports.</summary>
public sealed record CodingContextAbTaskSummary(
    string TaskId,
    string Split,
    double OffMeanScore,
    double OnMeanScore,
    double OffMeanTokens,
    double OnMeanTokens,
    double OffMeanToolCalls,
    double OnMeanToolCalls,
    double OffMeanElapsedMs,
    double OnMeanElapsedMs);

/// <summary>
/// Publishable paired A/B report comparing Context Engine OFF (<c>baseline</c>) vs. ON
/// (<c>context-engine-on</c>) built from an immutable <see cref="HarnessExperimentReport"/>.
/// </summary>
public sealed record CodingContextAbComparisonReport(
    DateTimeOffset GeneratedAtUtc,
    Guid ExperimentId,
    string Provider,
    string Model,
    string EnvironmentHash,
    string SuiteHash,
    int Repetitions,
    string? StopReason,
    string SelectionReason,
    bool Recommended,
    double DevelopmentGain,
    double HeldOutGain,
    IReadOnlyList<CodingContextAbTaskSummary> Tasks,
    string ReproduceCommand)
{
    public static CodingContextAbComparisonReport FromExperiment(
        HarnessExperimentReport report,
        string provider,
        string model,
        int repetitions,
        string reproduceCommand,
        string onRevisionId = "context-engine-on")
    {
        ArgumentNullException.ThrowIfNull(report);
        var comparison = report.Comparisons.FirstOrDefault(c => string.Equals(c.RevisionId, onRevisionId, StringComparison.Ordinal))
                         ?? report.Comparisons.FirstOrDefault();
        var onRevisionHash = comparison?.RevisionHash
            ?? report.Candidates.FirstOrDefault(c => string.Equals(c.Id, onRevisionId, StringComparison.Ordinal))?.Fingerprint
            ?? string.Empty;

        var tasks = report.Trials
            .GroupBy(static t => (t.TaskId, t.Split))
            .OrderBy(static g => g.Key.Split)
            .ThenBy(static g => g.Key.TaskId, StringComparer.Ordinal)
            .Select(g =>
            {
                var off = g.Where(t => !string.Equals(t.RevisionHash, onRevisionHash, StringComparison.Ordinal)).ToArray();
                var on = g.Where(t => string.Equals(t.RevisionHash, onRevisionHash, StringComparison.Ordinal)).ToArray();
                static double Avg(IEnumerable<double> values) { var a = values.ToArray(); return a.Length == 0 ? 0 : a.Average(); }
                return new CodingContextAbTaskSummary(
                    g.Key.TaskId,
                    g.Key.Split.ToString().ToLowerInvariant(),
                    Math.Round(Avg(off.Select(static t => t.Score)), 4),
                    Math.Round(Avg(on.Select(static t => t.Score)), 4),
                    Math.Round(Avg(off.Select(static t => (double)(t.Tokens ?? 0))), 1),
                    Math.Round(Avg(on.Select(static t => (double)(t.Tokens ?? 0))), 1),
                    Math.Round(Avg(off.Select(static t => (double)t.ToolCalls)), 2),
                    Math.Round(Avg(on.Select(static t => (double)t.ToolCalls)), 2),
                    Math.Round(Avg(off.Select(static t => t.DurationMilliseconds)), 1),
                    Math.Round(Avg(on.Select(static t => t.DurationMilliseconds)), 1));
            })
            .ToArray();

        return new CodingContextAbComparisonReport(
            DateTimeOffset.UtcNow,
            report.Id,
            provider,
            model,
            report.Scope.EnvironmentHash,
            report.Scope.SuiteHash,
            repetitions,
            report.StopReason,
            comparison?.Reason ?? "no-comparison",
            comparison?.Accepted == true || string.Equals(report.RecommendedRevisionId, onRevisionId, StringComparison.Ordinal),
            comparison?.DevelopmentGain ?? 0,
            comparison?.HeldOutGain ?? 0,
            tasks,
            reproduceCommand);
    }

    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Talavine Code — Context Engine Paired A/B Benchmark (OFF vs. ON)");
        sb.AppendLine();
        sb.AppendLine($"- **Generated (UTC):** `{GeneratedAtUtc:yyyy-MM-dd HH:mm:ss}Z`");
        sb.AppendLine($"- **Experiment ID:** `{ExperimentId:N}`");
        sb.AppendLine($"- **Provider / Model:** `{Provider}` / `{Model}`");
        sb.AppendLine($"- **Repetitions per task:** `{Repetitions}` (alternating OFF/ON execution order in fresh isolated workspaces)");
        sb.AppendLine($"- **Environment hash:** `{EnvironmentHash}`");
        sb.AppendLine($"- **Suite hash:** `{SuiteHash}`");
        sb.AppendLine($"- **Harness verdict:** `{(Recommended ? "RECOMMENDED" : "NOT RECOMMENDED")}` — {SelectionReason}");
        if (!string.IsNullOrWhiteSpace(StopReason))
            sb.AppendLine($"- **Stop reason:** `{StopReason}`");
        sb.AppendLine();
        sb.AppendLine("## Aggregate comparison");
        sb.AppendLine();

        var offScore = Tasks.Count == 0 ? 0 : Tasks.Average(static t => t.OffMeanScore);
        var onScore = Tasks.Count == 0 ? 0 : Tasks.Average(static t => t.OnMeanScore);
        var offTokens = Tasks.Count == 0 ? 0 : Tasks.Average(static t => t.OffMeanTokens);
        var onTokens = Tasks.Count == 0 ? 0 : Tasks.Average(static t => t.OnMeanTokens);
        var offTools = Tasks.Count == 0 ? 0 : Tasks.Average(static t => t.OffMeanToolCalls);
        var onTools = Tasks.Count == 0 ? 0 : Tasks.Average(static t => t.OnMeanToolCalls);
        var offMs = Tasks.Count == 0 ? 0 : Tasks.Average(static t => t.OffMeanElapsedMs);
        var onMs = Tasks.Count == 0 ? 0 : Tasks.Average(static t => t.OnMeanElapsedMs);

        static string PctDelta(double baseline, double candidate)
            => baseline <= 0 ? "n/a" : string.Format(CultureInfo.InvariantCulture, "{0:+0.0%;-0.0%;0.0%}", (candidate - baseline) / baseline);

        sb.AppendLine("| Metric | Context Engine OFF | Context Engine ON | Delta |");
        sb.AppendLine("| --- | ---: | ---: | ---: |");
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| Mean verified score | {0:P1} | {1:P1} | {2:+0.0%;-0.0%;0.0%} |", offScore, onScore, onScore - offScore));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| Development split gain | — | — | {0:+0.0%;-0.0%;0.0%} |", DevelopmentGain));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| Held-out split gain | — | — | {0:+0.0%;-0.0%;0.0%} |", HeldOutGain));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| Mean reported tokens / task | {0:0} | {1:0} | {2} |", offTokens, onTokens, PctDelta(offTokens, onTokens)));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| Mean tool calls / task | {0:0.0} | {1:0.0} | {2} |", offTools, onTools, PctDelta(offTools, onTools)));
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "| Mean wall time (ms) | {0:0} | {1:0} | {2} |", offMs, onMs, PctDelta(offMs, onMs)));
        sb.AppendLine();
        sb.AppendLine("## Per-task breakdown");
        sb.AppendLine();
        sb.AppendLine("| Task | Split | OFF score | ON score | OFF tokens | ON tokens | OFF tools | ON tools | OFF ms | ON ms |");
        sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var t in Tasks)
        {
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "| `{0}` | `{1}` | {2:P0} | {3:P0} | {4:0} | {5:0} | {6:0.0} | {7:0.0} | {8:0} | {9:0} |",
                t.TaskId, t.Split, t.OffMeanScore, t.OnMeanScore, t.OffMeanTokens, t.OnMeanTokens,
                t.OffMeanToolCalls, t.OnMeanToolCalls, t.OffMeanElapsedMs, t.OnMeanElapsedMs));
        }
        sb.AppendLine();
        sb.AppendLine("## Methodology & limits");
        sb.AppendLine();
        sb.AppendLine("- Both arms use the exact same pinned provider/model, identical tool set, fresh isolated workspace, and independent deterministic host verifiers.");
        sb.AppendLine("- Only `Coding:ContextEngine:Enabled` (OFF vs. ON) differs between arms; execution order alternates across repetitions.");
        sb.AppendLine("- Development and held-out splits are reported separately. Small suites measure bounded plumbing and directional deltas, not universal coding benchmarks.");
        sb.AppendLine("- Reproduce:");
        sb.AppendLine();
        sb.AppendLine("```bash");
        sb.AppendLine(ReproduceCommand);
        sb.AppendLine("```");
        return sb.ToString();
    }
}
