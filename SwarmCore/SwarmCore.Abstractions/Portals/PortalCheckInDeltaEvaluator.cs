using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SwarmCore.Abstractions.Portals;

/// <summary>Computed difference between a current portal read and the previous confirmed receipt.</summary>
public sealed record PortalCheckInDiff(
    bool HasMaterialChange,
    string? DiffSummary,
    IReadOnlyList<string> ChangedKeys);

/// <summary>Result of evaluating a portal check-in run against its prior confirmed baseline and delta policy.</summary>
public sealed record PortalCheckInDeltaEvaluation(
    PortalCheckInDiff Diff,
    bool ShouldSurfaceOnToday);

/// <summary>
/// Deterministic fact extractor and delta evaluator for read-only portal check-ins.
/// Keeps Today quiet by default unless material change, configured threshold, failure,
/// or <see cref="PortalCheckInDeltaPolicy.AlwaysBriefOnToday"/> applies.
/// </summary>
public static partial class PortalCheckInDeltaEvaluator
{
    public const int MaxFacts = 16;
    public const int MaxFactValueLength = 120;
    public const int MaxExcerptLength = 1200;

    private static readonly string[] DefaultThresholdKeywords =
    [
        "failed", "failure", "past due", "past-due", "overdue", "suspended",
        "declined", "Action required", "action needed", "expired", "unpaid", "error"
    ];

    private sealed record ThresholdRuleConfig(
        string[]? ContainsAny = null,
        double? NumericDeltaPercent = null);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Deterministically extracts compact <c>Label: Value</c> facts (bounded to 16 entries)
    /// while dropping credential-like keys so secret values never leak into receipts.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ExtractStructuredFacts(string? text)
    {
        var facts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return facts;

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        // Split both newlines and sentence boundaries where browsers flatten elements into spaces.
        foreach (var rawSegment in normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (facts.Count >= MaxFacts) break;
            foreach (Match m in LabelValueRegex().Matches(rawSegment))
            {
                if (facts.Count >= MaxFacts) break;
                var label = WhitespaceRegex().Replace(m.Groups["label"].Value.Trim(), " ");
                var value = WhitespaceRegex().Replace(m.Groups["value"].Value.Trim(), " ");
                if (label.Length is < 2 or > 48 || value.Length == 0) continue;
                if (CredentialKeyRegex().IsMatch(label)) continue;
                if (value.Length > MaxFactValueLength) value = value[..MaxFactValueLength];
                facts.TryAdd(label, value);
            }
        }

        return facts;
    }

    /// <summary>Produces a bounded, normalized excerpt suitable for receipt inspection.</summary>
    public static string? BoundExcerpt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var collapsed = WhitespaceRegex().Replace(text.Trim(), " ");
        return collapsed.Length <= MaxExcerptLength ? collapsed : collapsed[..MaxExcerptLength];
    }

    public static PortalCheckInDeltaEvaluation Evaluate(
        PortalCheckInDefinition definition,
        PortalCheckInOutcome outcome,
        IReadOnlyDictionary<string, string> currentFacts,
        string? currentExcerpt,
        PortalCheckInReceipt? priorConfirmed)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(currentFacts);

        var boundExcerpt = BoundExcerpt(currentExcerpt);

        if (outcome is PortalCheckInOutcome.Failed or PortalCheckInOutcome.SessionExpired or PortalCheckInOutcome.PausedForHuman)
        {
            var reason = outcome switch
            {
                PortalCheckInOutcome.PausedForHuman => "Needs a quick human step in the browser to continue.",
                PortalCheckInOutcome.SessionExpired => "Session expired and needs a sign-in refresh.",
                _ => "Check-in failed.",
            };
            return new(new PortalCheckInDiff(HasMaterialChange: true, DiffSummary: reason, ChangedKeys: []), ShouldSurfaceOnToday: true);
        }

        if (priorConfirmed is null)
        {
            var hasExplicitRule = !string.IsNullOrWhiteSpace(definition.ThresholdRuleJson);
            string? matchedSummary = null;
            var thresholdMatched = (definition.DeltaPolicy == PortalCheckInDeltaPolicy.NotifyOnThresholdOrError || hasExplicitRule)
                && MatchesThresholdRule(definition.ThresholdRuleJson, currentFacts, boundExcerpt, priorFacts: null, out matchedSummary);
            var surfaceFirst = definition.DeltaPolicy == PortalCheckInDeltaPolicy.AlwaysBriefOnToday || thresholdMatched;
            var summary = thresholdMatched && !string.IsNullOrWhiteSpace(matchedSummary)
                ? matchedSummary
                : BuildFirstRunSummary(currentFacts, boundExcerpt);
            return new(
                new PortalCheckInDiff(HasMaterialChange: false, DiffSummary: summary, ChangedKeys: []),
                ShouldSurfaceOnToday: surfaceFirst);
        }

        var changedKeys = new List<string>();
        var changeDescriptions = new List<string>();

        foreach (var (key, value) in currentFacts)
        {
            if (priorConfirmed.ExtractedFacts.TryGetValue(key, out var priorValue))
            {
                if (!string.Equals(NormalizeComparisonValue(priorValue), NormalizeComparisonValue(value), StringComparison.OrdinalIgnoreCase))
                {
                    changedKeys.Add(key);
                    changeDescriptions.Add($"{key}: {priorValue} → {value}");
                }
            }
            else
            {
                changedKeys.Add(key);
                changeDescriptions.Add($"{key}: {value} (new)");
            }
        }

        foreach (var (key, priorValue) in priorConfirmed.ExtractedFacts)
        {
            if (!currentFacts.ContainsKey(key))
            {
                changedKeys.Add(key);
                changeDescriptions.Add($"{key}: removed (was {priorValue})");
            }
        }

        var hasFactChanges = changedKeys.Count > 0;
        var hasTextChange = !hasFactChanges
            && currentFacts.Count == 0
            && priorConfirmed.ExtractedFacts.Count == 0
            && !string.Equals(
                NormalizeComparisonValue(priorConfirmed.TextExcerpt),
                NormalizeComparisonValue(boundExcerpt),
                StringComparison.OrdinalIgnoreCase);

        var hasMaterialChange = hasFactChanges || hasTextChange;
        string? diffSummary = hasFactChanges
            ? string.Join("; ", changeDescriptions.Take(4)) + (changeDescriptions.Count > 4 ? $" (+{changeDescriptions.Count - 4} more)" : "")
            : hasTextChange
                ? "Portal content changed since last confirmed check-in."
                : "No change since last confirmed check-in.";

        var diff = new PortalCheckInDiff(hasMaterialChange, diffSummary, changedKeys);
        string? thresholdSummary = null;
        var shouldSurface = definition.DeltaPolicy switch
        {
            PortalCheckInDeltaPolicy.AlwaysBriefOnToday => true,
            PortalCheckInDeltaPolicy.NotifyOnAnyChange => hasMaterialChange,
            PortalCheckInDeltaPolicy.NotifyOnThresholdOrError => MatchesThresholdRule(
                definition.ThresholdRuleJson,
                currentFacts,
                boundExcerpt,
                priorConfirmed.ExtractedFacts,
                out thresholdSummary),
            _ => hasMaterialChange,
        };

        if (definition.DeltaPolicy == PortalCheckInDeltaPolicy.NotifyOnThresholdOrError && shouldSurface && !string.IsNullOrWhiteSpace(thresholdSummary))
            diff = diff with { DiffSummary = thresholdSummary };

        return new(diff, shouldSurface);
    }

    private static string BuildFirstRunSummary(IReadOnlyDictionary<string, string> facts, string? excerpt)
    {
        if (facts.Count > 0)
            return "Initial check-in captured: " + string.Join("; ", facts.Take(3).Select(kv => $"{kv.Key}: {kv.Value}"));
        if (!string.IsNullOrWhiteSpace(excerpt))
            return excerpt.Length <= 140 ? excerpt : excerpt[..140] + "…";
        return "Initial check-in captured.";
    }

    private static bool MatchesThresholdRule(
        string? ruleJson,
        IReadOnlyDictionary<string, string> currentFacts,
        string? currentExcerpt,
        IReadOnlyDictionary<string, string>? priorFacts,
        out string? summary)
    {
        summary = null;
        ThresholdRuleConfig? config = null;
        if (!string.IsNullOrWhiteSpace(ruleJson))
        {
            try
            {
                config = JsonSerializer.Deserialize<ThresholdRuleConfig>(ruleJson, JsonOptions);
            }
            catch (JsonException)
            {
                // Fallback to keyword list split if user supplied plain comma-separated keywords.
                var fallbackTerms = ruleJson.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (fallbackTerms.Length > 0)
                    config = new ThresholdRuleConfig(ContainsAny: fallbackTerms);
            }
        }

        var keywords = config?.ContainsAny is { Length: > 0 } configuredKeywords
            ? configuredKeywords
            : DefaultThresholdKeywords;

        var searchable = (currentExcerpt ?? "") + "\n" + string.Join("\n", currentFacts.Select(kv => $"{kv.Key}: {kv.Value}"));
        foreach (var kw in keywords)
        {
            if (string.IsNullOrWhiteSpace(kw)) continue;
            var term = kw.Trim();
            if (!searchable.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
            if (config?.ContainsAny is not { Length: > 0 } && IsZeroValuedMetricLine(currentFacts, searchable, term))
                continue;

            summary = $"Matched threshold alert '{term}'.";
            return true;
        }

        if (config?.NumericDeltaPercent is { } pctThreshold and > 0 && priorFacts is not null)
        {
            foreach (var (key, val) in currentFacts)
            {
                if (!priorFacts.TryGetValue(key, out var priorVal)) continue;
                if (!TryExtractNumber(priorVal, out var prevNum) || !TryExtractNumber(val, out var curNum)) continue;
                if (Math.Abs(prevNum) < 0.0001)
                {
                    if (Math.Abs(curNum - prevNum) > 0.01)
                    {
                        summary = $"{key} changed from {priorVal} to {val}.";
                        return true;
                    }
                    continue;
                }
                var pctChange = Math.Abs(curNum - prevNum) / Math.Abs(prevNum) * 100.0;
                if (pctChange >= pctThreshold)
                {
                    summary = $"{key} moved {pctChange:0.#}% ({priorVal} → {val}).";
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsZeroValuedMetricLine(
        IReadOnlyDictionary<string, string> facts,
        string searchable,
        string term)
    {
        foreach (var kv in facts)
        {
            if (!kv.Key.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
            if (TryExtractNumber(kv.Value, out var n) && Math.Abs(n) < 0.0001)
                return true;
        }
        var pattern = $@"\b{Regex.Escape(term)}[^:\n]{{0,24}}[:=]\s*\$?0+(?:\.0+)?\b";
        return Regex.IsMatch(searchable, pattern, RegexOptions.IgnoreCase);
    }

    private static bool TryExtractNumber(string raw, out double number)
    {
        var m = NumberRegex().Match(raw.Replace(",", "", StringComparison.Ordinal));
        if (!m.Success)
        {
            number = 0;
            return false;
        }
        return double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    private static string NormalizeComparisonValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? "" : WhitespaceRegex().Replace(value.Trim(), " ");

    [GeneratedRegex(@"(?:^|[;\n\|])\s*(?<label>[A-Za-z][A-Za-z0-9 &/\-\(\)]{1,46})\s*:\s*(?<value>[^\n;|]{1,120})")]
    private static partial Regex LabelValueRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\b(password|passwd|secret|token|cookie|totp|seed|otp|verification code|pin)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialKeyRegex();

    [GeneratedRegex(@"-?\d+(?:\.\d+)?")]
    private static partial Regex NumberRegex();
}
