using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Routing;
using SwarmCore.Abstractions.Security;

namespace SwarmCore.Coding.Comparison;

public enum SideBySideComparisonMode
{
    ContextEngineAb = 0,
    ModelVersus = 1,
    MarkdownCrystal = 2
}

public enum SideBySidePaneStatus
{
    Pending = 0,
    Running = 1,
    Completed = 2,
    Stopped = 3,
    Failed = 4
}

/// <summary>User's choice for carrying a side-by-side comparison forward into the active coding session.</summary>
public enum SideBySideContinueChoice
{
    Left = 0,
    Right = 1,
    Combine = 2
}

/// <summary>Whether the user wants to continue discussing the chosen answer or directly implement it in the workspace.</summary>
public enum SideBySideContinueAction
{
    Continue = 0,
    Implement = 1
}

/// <summary>Combined winner choice and follow-up action selected by the user from any side-by-side view.</summary>
public sealed record SideBySideContinueSelection(
    SideBySideContinueChoice Choice,
    SideBySideContinueAction Action = SideBySideContinueAction.Continue);

/// <summary>Host-neutral continuation prompt and optional route target derived from a comparison record.</summary>
public sealed record SideBySideContinuationPlan(
    SideBySideContinueChoice Choice,
    string Prompt,
    string? TargetLaneName,
    string? TargetModelOverride,
    string SummaryLabel,
    SideBySideContinueAction Action = SideBySideContinueAction.Continue);

/// <summary>Configuration for one pane of a live side-by-side comparison.</summary>
public sealed record SideBySidePaneSpec(
    string Label,
    string? LaneName,
    string? ModelOverride,
    bool? ContextEngineEnabled,
    bool UseCrystal = false);

/// <summary>Parsed request to run two panes concurrently on the same prompt.</summary>
public sealed record SideBySideComparisonRequest(
    SideBySideComparisonMode Mode,
    string Prompt,
    SideBySidePaneSpec Left,
    SideBySidePaneSpec Right,
    bool BlindMode = false,
    string? MarkdownFile = null);

/// <summary>One tool invocation observed inside a side-by-side pane.</summary>
public sealed record SideBySideToolItem(
    string CallId,
    string ToolName,
    string? Summary,
    bool IsRunning,
    bool Succeeded,
    DateTimeOffset StartedUtc,
    DateTimeOffset? CompletedUtc);

/// <summary>Immutable UI snapshot of one live comparison pane.</summary>
public sealed record SideBySidePaneSnapshot(
    string Label,
    string? LaneName,
    string? ModelDisplay,
    bool? ContextEngineEnabled,
    SideBySidePaneStatus Status,
    TimeSpan Elapsed,
    string Text,
    long InputTokens,
    long OutputTokens,
    int? ContextSourceCount,
    string? ErrorMessage,
    string? Notice,
    IReadOnlyList<SideBySideToolItem> Tools,
    string? ModelOverride = null,
    bool UsedCrystal = false)
{
    public long TotalTokens => InputTokens + OutputTokens;
    public int CompletedToolCalls => Tools.Count(static t => !t.IsRunning);
    public int FailedToolCalls => Tools.Count(static t => !t.IsRunning && !t.Succeeded);
    public int CharacterCount => Text?.Length ?? 0;
    public int WordCount => CountWords(Text);

    private static int CountWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var words = 0;
        var inWord = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)) { inWord = false; }
            else if (!inWord) { inWord = true; words++; }
        }
        return words;
    }
}

/// <summary>
/// Immutable, serializable snapshot of a side-by-side comparison run (both panels,
/// full answers, tool activity, and run statistics) suitable for durable transcript storage
/// and reopening in a results dialog.
/// </summary>
public sealed record SideBySideComparisonRecord(
    string Id,
    SideBySideComparisonMode Mode,
    string Prompt,
    DateTimeOffset StartedUtc,
    DateTimeOffset CompletedUtc,
    SideBySidePaneSnapshot Left,
    SideBySidePaneSnapshot Right,
    bool BlindMode = false,
    bool LabelsRevealed = true,
    SideBySideContinueChoice? SelectedWinner = null,
    SideBySideContinueAction? SelectedAction = null,
    string? MarkdownFile = null)
{
    public string ModeLabel => Describe(Mode);

    public static string Describe(SideBySideComparisonMode mode) => mode switch
    {
        SideBySideComparisonMode.ContextEngineAb => "Context Engine test · ON vs. OFF",
        SideBySideComparisonMode.MarkdownCrystal => "Crystal test · Markdown vs. crystal",
        _ => "Model vs. Model"
    };

    public bool LabelsHidden => BlindMode && !LabelsRevealed;

    public SideBySideComparisonRecord WithLabelsRevealed()
        => LabelsRevealed ? this : this with { LabelsRevealed = true };

    public SideBySideComparisonRecord WithWinner(
        SideBySideContinueChoice winner,
        SideBySideContinueAction action = SideBySideContinueAction.Continue)
        => this with
        {
            SelectedWinner = winner,
            SelectedAction = action,
            LabelsRevealed = true
        };

    public string? WinnerSummaryLabel
    {
        get
        {
            if (SelectedWinner is not { } winner) return null;
            var verb = SelectedAction == SideBySideContinueAction.Implement ? " · Implemented" : " · Continued";
            return winner switch
            {
                SideBySideContinueChoice.Left => $"Winner: Left ({DisplayRoute(Left)}){verb}",
                SideBySideContinueChoice.Right => $"Winner: Right ({DisplayRoute(Right)}){verb}",
                SideBySideContinueChoice.Combine => $"Combined best of both{verb}",
                _ => null
            };
        }
    }

    public const int MaxContinuationAnswerChars = 24_000;

    public bool CanContinue(SideBySideContinueChoice choice) => choice switch
    {
        SideBySideContinueChoice.Left => !string.IsNullOrWhiteSpace(Left.Text),
        SideBySideContinueChoice.Right => !string.IsNullOrWhiteSpace(Right.Text),
        SideBySideContinueChoice.Combine => !string.IsNullOrWhiteSpace(Left.Text) && !string.IsNullOrWhiteSpace(Right.Text),
        _ => false
    };

    public bool CanContinueAny => CanContinue(SideBySideContinueChoice.Left) || CanContinue(SideBySideContinueChoice.Right);

    public SideBySideContinuationPlan BuildContinuation(
        SideBySideContinueChoice choice,
        SideBySideContinueAction action = SideBySideContinueAction.Continue)
    {
        if (!CanContinue(choice))
            throw new InvalidOperationException($"Cannot continue with {choice}: required pane answer is empty.");

        var promptText = MarkdownFile is null ? Prompt.Trim() : $"{MarkdownFile}\n{Prompt.Trim()}";
        var implement = action == SideBySideContinueAction.Implement;

        if (choice == SideBySideContinueChoice.Combine)
        {
            var leftLabel = DisplayRoute(Left);
            var rightLabel = DisplayRoute(Right);
            var directive = implement
                ? "Synthesize the strongest elements from both answers, verify every file reference against the actual workspace, and implement the unified solution directly in the repository. Run the relevant build or tests to verify your changes instead of only describing a plan."
                : "Synthesize the best elements from both answers, verify any file references and resolve any conflicts against the actual workspace, and proceed with the unified approach (or present the merged plan if a decision is needed).";
            var combined = $"""
                {(implement ? "Combine and implement the strongest findings from both answers in our side-by-side comparison." : "Combine the strongest findings from both answers in our side-by-side comparison and continue this session.")}

                Original prompt:
                {promptText}

                Left answer ({leftLabel}):
                {BoundAnswer(Left.Text)}

                Right answer ({rightLabel}):
                {BoundAnswer(Right.Text)}

                {directive}
                """;
            return new SideBySideContinuationPlan(
                SideBySideContinueChoice.Combine,
                combined,
                TargetLaneName: null,
                TargetModelOverride: null,
                SummaryLabel: implement ? "Combine & implement" : "Combine best of both",
                Action: action);
        }

        var isLeft = choice == SideBySideContinueChoice.Left;
        var sideName = isLeft ? "Left" : "Right";
        var chosen = isLeft ? Left : Right;
        var chosenLabel = DisplayRoute(chosen);
        var singleDirective = implement
            ? "Implement this selected solution directly in the repository. Verify all referenced files against the current workspace, make the required code edits, and run the relevant build or tests to verify your changes. Do not stop at re-explaining the plan."
            : "Build directly on this analysis. Verify any file references against the current workspace before editing, and proceed with the next concrete step (or ask if a decision is needed).";
        var single = $"""
            {(implement ? $"Implement the winning {sideName} ({chosenLabel}) solution from our side-by-side comparison." : $"Continue this session using the {sideName} ({chosenLabel}) answer from our side-by-side comparison.")}

            Original prompt:
            {promptText}

            Selected answer ({sideName} — {chosenLabel}):
            {BoundAnswer(chosen.Text)}

            {singleDirective}
            """;
        return new SideBySideContinuationPlan(
            choice,
            single,
            TargetLaneName: string.IsNullOrWhiteSpace(chosen.LaneName) ? null : chosen.LaneName.Trim(),
            TargetModelOverride: ResolveModelOverride(chosen),
            SummaryLabel: implement ? $"Implement {sideName} ({chosenLabel})" : $"Continue with {sideName} ({chosenLabel})",
            Action: action);
    }

    private static string DisplayRoute(SideBySidePaneSnapshot pane)
        => string.IsNullOrWhiteSpace(pane.ModelDisplay) ? pane.Label : pane.ModelDisplay.Trim();

    private static string? ResolveModelOverride(SideBySidePaneSnapshot pane)
    {
        if (!string.IsNullOrWhiteSpace(pane.ModelOverride))
            return pane.ModelOverride.Trim();
        if (!string.IsNullOrWhiteSpace(pane.ModelDisplay))
        {
            var open = pane.ModelDisplay.IndexOf('(');
            var close = pane.ModelDisplay.LastIndexOf(')');
            if (open >= 0 && close > open + 1)
                return pane.ModelDisplay[(open + 1)..close].Trim();
        }
        return null;
    }

    private static string BoundAnswer(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= MaxContinuationAnswerChars
            ? trimmed
            : trimmed[..MaxContinuationAnswerChars].TrimEnd() + "\n\n[truncated]";
    }

    public string ToMarkdownReport()
    {
        var hidden = LabelsHidden;
        var sb = new StringBuilder();
        sb.AppendLine("# Talavine Code — Side-by-Side Comparison");
        sb.AppendLine();
        sb.AppendLine($"- **Mode:** `{(hidden ? "Blind comparison (labels hidden)" : ModeLabel)}`");
        sb.AppendLine($"- **Started (UTC):** `{StartedUtc:yyyy-MM-dd HH:mm:ss}Z`");
        if (MarkdownFile is not null) sb.AppendLine($"- **Markdown file:** {MarkdownFile}");
        sb.AppendLine($"- **Prompt:** {Prompt.Replace("\r\n", "\n").Replace("\n", " ")}");
        sb.AppendLine();
        sb.AppendLine("| Side | Route | Context Engine | Status | Elapsed | Tools | Reported Tokens | Context Sources | Words |");
        sb.AppendLine("| --- | --- | --- | --- | ---: | ---: | ---: | ---: | ---: |");
        sb.AppendLine(FormatSummaryRow(hidden ? "Option A" : "Left", Left, hidden));
        sb.AppendLine(FormatSummaryRow(hidden ? "Option B" : "Right", Right, hidden));
        if (Mode == SideBySideComparisonMode.MarkdownCrystal)
            sb.AppendLine($"\nReported input tokens (A / B): {ReportedInput(Left)} / {ReportedInput(Right)}");
        sb.AppendLine();
        sb.AppendLine(hidden ? "## Option A" : $"## Left — {Left.Label}");
        sb.AppendLine();
        sb.AppendLine(string.IsNullOrWhiteSpace(Left.Text) ? $"_{Left.ErrorMessage ?? Left.Status.ToString()}_" : Left.Text.Trim());
        sb.AppendLine();
        sb.AppendLine(hidden ? "## Option B" : $"## Right — {Right.Label}");
        sb.AppendLine();
        sb.AppendLine(string.IsNullOrWhiteSpace(Right.Text) ? $"_{Right.ErrorMessage ?? Right.Status.ToString()}_" : Right.Text.Trim());
        return sb.ToString();
    }

    public static string ReportedInput(SideBySidePaneSnapshot pane) => pane.InputTokens > 0 ? pane.InputTokens.ToString("N0") : "Unavailable";

    private static string FormatSummaryRow(string side, SideBySidePaneSnapshot pane, bool hidden)
    {
        var ce = hidden ? "Hidden" : pane.ContextEngineEnabled switch { true => "ON", false => "OFF", null => "Default" };
        var tok = pane.TotalTokens > 0 ? pane.TotalTokens.ToString("N0", CultureInfo.InvariantCulture) : "Unavailable";
        var route = hidden ? "Hidden" : (pane.ModelDisplay ?? pane.LaneName ?? pane.Label).Replace("|", "\\|").ReplaceLineEndings(" ");
        var sources = hidden ? "Hidden" : pane.ContextSourceCount?.ToString(CultureInfo.InvariantCulture) ?? "Unavailable";
        return $"| {side} | {route} | {ce} | {pane.Status} | {pane.Elapsed.TotalSeconds:0.0}s | {pane.CompletedToolCalls} | {tok} | {sources} | {pane.WordCount.ToString("N0", CultureInfo.InvariantCulture)} |";
    }
}

/// <summary>
/// Parses natural-language side-by-side comparison prompts and <c>/versus</c> / <c>/context-engine-test</c>
/// slash commands into a <see cref="SideBySideComparisonRequest"/>.
/// Supports both Model vs. Model (e.g., "side by side comparison between gemini-cli and codex on this prompt: ...")
/// with identical settings on both sides, and Context Engine test ("compare with and without the context engine: ...")
/// which sends the same prompt to the same model with Context Engine ON vs. OFF.
/// </summary>
public static class SideBySideComparisonParser
{
    public const string CrystalCommandName = "crystal-test";
    public const string ContextEngineCommandName = "context-engine-test";

    private static readonly Regex NaturalContextEnginePattern = new(
        @"(?is)\b(?:side[\s-]+by[\s-]+side|compare|comparis[io]{1,2}n|a\s*/?\s*b|test)\b.*?\b(?:with\s+and\s+without\s+(?:the\s+)?context\s+engine|context\s+engine\s+on\s+(?:vs\.?|versus|and)\s+off)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex NaturalBetweenModelsPattern = new(
        @"(?is)(?:side[\s-]+by[\s-]+side(?:\s+comparis[io]{1,2}n)?|compare|comparis[io]{1,2}n|pit|versus)\s+(?:between\s+|of\s+)?(?<left>[A-Za-z0-9._:/-]+)\s+(?:and|vs\.?|versus|against)\s+(?<right>[A-Za-z0-9._:/-]+)\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex SlashModelsPattern = new(
        @"(?is)^(?<left>[A-Za-z0-9._:/-]+)\s+(?:vs\.?|versus|and)\s+(?<right>[A-Za-z0-9._:/-]+)\s*[:\r\n]\s*(?<prompt>.+)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PromptSeparatorPattern = new(
        @"(?is)(?:on\s+this\s+prompt|for\s+this\s+prompt|with\s+this\s+prompt|prompt|on\s+this\s+question|question)?\s*[:\r\n]\s*(?<prompt>.+)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Detects natural-language side-by-side requests typed directly in chat, such as:
    /// "i want to see a side by side comparision between gemini-cli and codex on this prompt:\nhow does..."
    /// or "show me a side by side with and without the context engine: ...".
    /// </summary>
    public static bool TryParseNaturalLanguage(
        string? input,
        IReadOnlyList<CodingLane> lanes,
        string? currentLane,
        string? currentModel,
        out SideBySideComparisonRequest? request,
        out string? error)
    {
        request = null;
        error = null;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var text = input.Trim();
        if (text.StartsWith('/')) return false;

        // 1. Natural-language Context Engine ON vs. OFF
        var contextMatch = NaturalContextEnginePattern.Match(text);
        if (contextMatch.Success)
        {
            var prompt = ExtractPromptAfterHeader(text[(contextMatch.Index + contextMatch.Length)..]);
            if (string.IsNullOrWhiteSpace(prompt)) return false;
            request = CreateContextEngineAbRequest(prompt, lanes, currentLane, currentModel);
            return true;
        }

        // 2. Natural-language Model A vs. Model B
        var match = NaturalBetweenModelsPattern.Match(text);
        if (!match.Success) return false;

        var leftToken = match.Groups["left"].Value.Trim();
        var rightToken = match.Groups["right"].Value.Trim();
        if (IsContextEngineToken(leftToken) || IsContextEngineToken(rightToken))
            return false;

        // Extract prompt starting strictly after the matched "between A and B" header.
        var tail = text[(match.Index + match.Length)..];
        var extractedPrompt = ExtractPromptAfterHeader(tail);
        if (string.IsNullOrWhiteSpace(extractedPrompt))
            return false;

        return TryBuildModelVersusRequest(leftToken, rightToken, extractedPrompt, lanes, out request, out error);
    }

    /// <summary>
    /// Parses <c>/versus</c> or <c>/context-engine-test</c> arguments.
    /// Formats:
    /// - <c>/context-engine-test &lt;prompt&gt;</c> (or <c>/versus context: &lt;prompt&gt;</c>) → Context Engine test (ON vs. OFF, same model)
    /// - <c>/versus &lt;laneA&gt; vs &lt;laneB&gt;: &lt;prompt&gt;</c> → Model A vs. Model B (identical settings)
    /// </summary>
    public static bool TryParseSlashCommand(
        string command,
        string arguments,
        IReadOnlyList<CodingLane> lanes,
        string? currentLane,
        string? currentModel,
        out SideBySideComparisonRequest? request,
        out string? error)
    {
        request = null;
        error = null;
        var arg = (arguments ?? string.Empty).Trim();
        if (arg.Length == 0) return false;

        var blind = false;
        if (arg.StartsWith("--blind ", StringComparison.OrdinalIgnoreCase))
        {
            blind = true;
            arg = arg["--blind ".Length..].Trim();
            if (arg.Length == 0) return false;
        }

        var crystalAlias = string.Equals(command, "versus", StringComparison.OrdinalIgnoreCase)
            && arg.StartsWith("crystal:", StringComparison.OrdinalIgnoreCase);
        if (crystalAlias || string.Equals(command, CrystalCommandName, StringComparison.OrdinalIgnoreCase))
        {
            if (crystalAlias) arg = arg["crystal:".Length..].Trim();
            var separator = arg.IndexOf(':');
            if (separator <= 0 || string.IsNullOrWhiteSpace(arg[(separator + 1)..])
                || !IsMarkdownFile(arg[..separator].Trim()))
            {
                error = "Use /crystal-test docs/guide.md: your question";
                return true;
            }
            var selected = CreateContextEngineAbRequest(arg, lanes, currentLane, currentModel).Left;
            if (!lanes.Any(lane => !lane.IsNative && lane.Name == selected.LaneName))
            {
                error = "Choose an API or tool-loop model for a crystal test.";
                return true;
            }
            request = CreateCrystalRequest(arg[..separator].Trim(), arg[(separator + 1)..].Trim(), selected.LaneName, selected.ModelOverride, blind);
            return true;
        }

        if (string.Equals(command, ContextEngineCommandName, StringComparison.OrdinalIgnoreCase))
        {
            request = CreateContextEngineAbRequest(arg, lanes, currentLane, currentModel) with { BlindMode = blind };
            return true;
        }

        if (!string.Equals(command, "versus", StringComparison.OrdinalIgnoreCase)) return false;

        if (arg.StartsWith("context:", StringComparison.OrdinalIgnoreCase)
            || arg.StartsWith("context ", StringComparison.OrdinalIgnoreCase))
        {
            var prompt = arg.StartsWith("context:", StringComparison.OrdinalIgnoreCase)
                ? arg["context:".Length..].Trim()
                : arg["context ".Length..].Trim();
            if (string.IsNullOrWhiteSpace(prompt))
            {
                error = $"Add a prompt after `/{ContextEngineCommandName}` to test Context Engine ON vs. OFF on the same model.";
                return true;
            }
            request = CreateContextEngineAbRequest(prompt, lanes, currentLane, currentModel) with { BlindMode = blind };
            return true;
        }

        var match = SlashModelsPattern.Match(arg);
        if (!match.Success)
        {
            error = $"Use `/versus modelA vs modelB: <prompt>` to compare two models with identical settings, or `/{ContextEngineCommandName} <prompt>` to test Context Engine ON vs. OFF.";
            return true;
        }

        var ok = TryBuildModelVersusRequest(
            match.Groups["left"].Value.Trim(),
            match.Groups["right"].Value.Trim(),
            match.Groups["prompt"].Value.Trim(),
            lanes,
            out request,
            out error);
        if (ok && request is not null && blind)
            request = request with { BlindMode = true };
        return ok;
    }

    public static bool IsMarkdownFile(string path) =>
        path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase);

    public static SideBySideComparisonRequest CreateCrystalRequest(string file, string prompt, string? lane, string? model, bool blind) =>
        new(SideBySideComparisonMode.MarkdownCrystal, prompt,
            new("Crystal", lane, model, false, UseCrystal: true),
            new("Full Markdown", lane, model, false), blind, file);

    public static SideBySideComparisonRequest CreateContextEngineAbRequest(
        string prompt,
        IReadOnlyList<CodingLane> lanes,
        string? currentLane,
        string? currentModel)
    {
        var lane = ResolvePreferredLane(currentLane, lanes, preferToolLoop: true)
                   ?? lanes.FirstOrDefault(static l => !l.IsNative)
                   ?? lanes.FirstOrDefault();
        var laneName = lane?.Name ?? currentLane;
        var selectedLane = ResolvePreferredLane(currentLane, lanes, preferToolLoop: false);
        var model = !string.IsNullOrWhiteSpace(currentModel) && selectedLane is not null && lane is not null
            && (string.Equals(laneName, selectedLane.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(lane.Model, selectedLane.Model, StringComparison.OrdinalIgnoreCase))
            ? currentModel
            : lane?.Model;
        var modelTag = string.IsNullOrWhiteSpace(model) ? laneName ?? "Current model" : model;

        return new SideBySideComparisonRequest(
            SideBySideComparisonMode.ContextEngineAb,
            prompt.Trim(),
            new SideBySidePaneSpec($"Context Engine ON · {modelTag}", laneName, model, ContextEngineEnabled: true),
            new SideBySidePaneSpec($"Context Engine OFF · {modelTag}", laneName, model, ContextEngineEnabled: false));
    }

    private static bool TryBuildModelVersusRequest(
        string leftToken,
        string rightToken,
        string prompt,
        IReadOnlyList<CodingLane> lanes,
        out SideBySideComparisonRequest? request,
        out string? error)
    {
        request = null;
        error = null;

        var left = ResolvePreferredLane(leftToken, lanes, preferToolLoop: true);
        var right = ResolvePreferredLane(rightToken, lanes, preferToolLoop: true);

        if (left is null || right is null)
        {
            var missing = new List<string>();
            if (left is null) missing.Add($"'{leftToken}'");
            if (right is null) missing.Add($"'{rightToken}'");
            var available = lanes.Count == 0
                ? "none configured"
                : string.Join(", ", lanes.Select(static l => l.Name).Distinct(StringComparer.OrdinalIgnoreCase));
            error = $"Could not match {string.Join(" and ", missing)} to a configured lane. Available lanes: {available}.";
            return true;
        }

        if (string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase))
        {
            error = "Both names point to the same route. Open Side by side to choose two model IDs on that route.";
            return true;
        }

        var leftLabel = left.Name.Equals(leftToken, StringComparison.OrdinalIgnoreCase)
            ? $"{left.Name} ({left.Model})"
            : $"{leftToken} → {left.Name} ({left.Model})";
        var rightLabel = right.Name.Equals(rightToken, StringComparison.OrdinalIgnoreCase)
            ? $"{right.Name} ({right.Model})"
            : $"{rightToken} → {right.Name} ({right.Model})";

        request = new SideBySideComparisonRequest(
            SideBySideComparisonMode.ModelVersus,
            prompt.Trim(),
            new SideBySidePaneSpec(leftLabel, left.Name, left.Model, ContextEngineEnabled: null),
            new SideBySidePaneSpec(rightLabel, right.Name, right.Model, ContextEngineEnabled: null));
        return true;
    }

    /// <summary>
    /// Resolves a user token (e.g. "gemini-cli", "gemini", "codex", "claude", "ollama", or a model name)
    /// to a configured lane. When <paramref name="preferToolLoop"/> is true, prefers the SwarmCore
    /// tool-loop lane (e.g. <c>codex-tools</c> / <c>gemini-tools</c>) over native CLI lanes so
    /// read-only PlanMode, live streaming, tool telemetry, and Context Engine overrides work consistently.
    /// </summary>
    public static CodingLane? ResolvePreferredLane(string? token, IReadOnlyList<CodingLane> lanes, bool preferToolLoop = true)
    {
        if (string.IsNullOrWhiteSpace(token) || lanes.Count == 0) return null;
        var clean = token.Trim().Trim(',', '.', ':', ';', '"', '\'');
        if (clean.Length == 0) return null;

        var exact = lanes.FirstOrDefault(l => string.Equals(l.Name, clean, StringComparison.OrdinalIgnoreCase));
        if (exact is not null && (!preferToolLoop || !exact.IsNative)) return exact;

        // Canonical family aliases map CLI names to their tool-loop + native equivalents.
        var family = NormalizeFamily(clean);
        if (family is not null)
        {
            var toolLoopName = family + "-tools";
            if (preferToolLoop)
            {
                var toolLoop = lanes.FirstOrDefault(l => string.Equals(l.Name, toolLoopName, StringComparison.OrdinalIgnoreCase));
                if (toolLoop is not null) return toolLoop;
            }
            var familyMatch = lanes
                .OrderBy(l => preferToolLoop && l.IsNative ? 1 : 0)
                .FirstOrDefault(l => NormalizeFamily(l.Name) == family || NormalizeFamily(l.Provider) == family);
            if (familyMatch is not null) return familyMatch;
        }

        // Exact lane name match (or its -tools twin when preferToolLoop is set).
        if (exact is not null)
        {
            if (preferToolLoop && exact.IsNative)
            {
                var twin = lanes.FirstOrDefault(l => !l.IsNative
                    && (string.Equals(l.Name, exact.Name + "-tools", StringComparison.OrdinalIgnoreCase)
                        || (NormalizeFamily(l.Name) is { } f && f == NormalizeFamily(exact.Name))));
                if (twin is not null) return twin;
            }
            return exact;
        }

        // Provider or model substring match.
        return lanes
            .OrderBy(l => preferToolLoop && l.IsNative ? 1 : 0)
            .FirstOrDefault(l =>
                l.Provider.Contains(clean, StringComparison.OrdinalIgnoreCase)
                || l.Model.Contains(clean, StringComparison.OrdinalIgnoreCase)
                || l.Name.Contains(clean, StringComparison.OrdinalIgnoreCase));
    }

    private static string? NormalizeFamily(string value) => value.Trim().ToLowerInvariant() switch
    {
        "codex" or "codex-cli" or "codexcli" or "codex-tools" or "codexnative" => "codex",
        "gemini" or "gemini-cli" or "geminicli" or "gemini-tools" or "geminiclinative" => "gemini",
        "claude" or "claude-code" or "claudecode" or "claude-tools" or "claudenative" => "claude",
        "grok" or "grok-build" or "grokcli" or "grok-tools" => "grok",
        _ => null
    };

    private static bool IsContextEngineToken(string token)
        => token.Equals("context", StringComparison.OrdinalIgnoreCase)
           || token.Equals("with", StringComparison.OrdinalIgnoreCase)
           || token.Equals("without", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractPromptAfterHeader(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return null;

        var sep = PromptSeparatorPattern.Match(trimmed);
        if (sep.Success)
        {
            var p = sep.Groups["prompt"].Value.Trim();
            if (p.Length > 0) return p;
        }

        var newline = trimmed.IndexOf('\n');
        if (newline >= 0 && newline + 1 < trimmed.Length)
            return trimmed[(newline + 1)..].Trim();

        return null;
    }
}

/// <summary>
/// Runs two <see cref="CodingTurnRequest"/> streams simultaneously on background tasks,
/// exposing coalesced live snapshots for a split UI response panel.
/// </summary>
public sealed class SideBySideComparisonSession : IDisposable
{
    private readonly object _gate = new();
    private readonly MutablePane _left;
    private readonly MutablePane _right;
    private readonly CancellationTokenSource _preparationCts = new();
    private readonly CancellationTokenSource _leftCts = new();
    private readonly CancellationTokenSource _rightCts = new();
    private long _lastNotifyTicks;
    private int _disposed;
    private bool _labelsRevealed;
    private Task? _completion;

    public SideBySideComparisonSession(SideBySideComparisonRequest request, bool? swapBlindSides = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        Id = Guid.NewGuid().ToString("N")[..12];
        var shouldSwap = request.BlindMode && (swapBlindSides ?? (RandomNumberGenerator.GetInt32(2) == 1));
        Request = shouldSwap
            ? request with { Left = request.Right, Right = request.Left }
            : request;
        StartedUtc = DateTimeOffset.UtcNow;
        _labelsRevealed = !Request.BlindMode;
        _left = new MutablePane(Request.Left);
        _right = new MutablePane(Request.Right);
    }

    public string Id { get; }
    public SideBySideComparisonRequest Request { get; }
    public DateTimeOffset StartedUtc { get; }
    public bool BlindMode => Request.BlindMode;

    public bool LabelsRevealed
    {
        get { lock (_gate) return _labelsRevealed; }
    }

    public bool LabelsHidden => BlindMode && !LabelsRevealed;

    public void RevealLabels()
    {
        var changed = false;
        lock (_gate)
        {
            if (!_labelsRevealed)
            {
                _labelsRevealed = true;
                changed = true;
            }
        }
        if (changed) Notify(force: true);
    }

    public event Action? Changed;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _left.Status is SideBySidePaneStatus.Pending or SideBySidePaneStatus.Running
                       || _right.Status is SideBySidePaneStatus.Pending or SideBySidePaneStatus.Running;
            }
        }
    }

    public (SideBySidePaneSnapshot Left, SideBySidePaneSnapshot Right) Snapshot()
    {
        lock (_gate)
        {
            return (_left.ToSnapshot(), _right.ToSnapshot());
        }
    }

    /// <summary>Starts both panes concurrently on background thread-pool tasks.</summary>
    public void Start(
        ICodingTurnOrchestrator orchestrator,
        CodingWorkspace workspace,
        CodingPermissionPolicy? permissions,
        bool localInferenceOnly,
        string? ownerSessionId = null,
        bool suppressSavedChats = false,
        Func<CodingTurnRequest, CancellationToken, Task<CodingTurnRequest>>? bindTurn = null,
        Func<string, Task>? releasePane = null,
        MarkdownCrystalBenchmark? crystalBenchmark = null)
    {
        ArgumentNullException.ThrowIfNull(orchestrator);
        ArgumentNullException.ThrowIfNull(workspace);

        lock (_gate)
        {
            if (_completion is not null || Volatile.Read(ref _disposed) != 0) return;
            var leftToken = _leftCts.Token;
            var rightToken = _rightCts.Token;
            // A single immutable pair keeps concurrent and blind runs on the same source revision.
            var evidence = Request.Mode == SideBySideComparisonMode.MarkdownCrystal
                ? new Lazy<Task<CrystalComparisonEvidence>>(() =>
                    (crystalBenchmark ?? throw new InvalidOperationException("Markdown crystals are unavailable."))
                    .PrepareAsync(workspace.FullRoot, Request.MarkdownFile!, Request.Prompt, _preparationCts.Token))
                : null;
            _completion = Task.WhenAll(
                Task.Run(() => RunPaneAsync(_left, "L", orchestrator, workspace, permissions, localInferenceOnly, ownerSessionId, suppressSavedChats, bindTurn, releasePane, evidence, leftToken)),
                Task.Run(() => RunPaneAsync(_right, "R", orchestrator, workspace, permissions, localInferenceOnly, ownerSessionId, suppressSavedChats, bindTurn, releasePane, evidence, rightToken)));
        }
    }

    public void CancelLeft()
    {
        try { _leftCts.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void CancelRight()
    {
        try { _rightCts.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void CancelAll()
    {
        try { _preparationCts.Cancel(); } catch (ObjectDisposedException) { }
        CancelLeft();
        CancelRight();
    }

    public SideBySideComparisonRecord ToRecord()
    {
        var (left, right) = Snapshot();
        return new SideBySideComparisonRecord(
            Id,
            Request.Mode,
            Request.Prompt,
            StartedUtc,
            DateTimeOffset.UtcNow,
            left,
            right,
            BlindMode: Request.BlindMode,
            LabelsRevealed: LabelsRevealed, MarkdownFile: Request.MarkdownFile);
    }

    public string ToMarkdownReport() => ToRecord().ToMarkdownReport();

    private async Task RunPaneAsync(
        MutablePane pane,
        string sideCode,
        ICodingTurnOrchestrator orchestrator,
        CodingWorkspace workspace,
        CodingPermissionPolicy? permissions,
        bool localInferenceOnly,
        string? ownerSessionId,
        bool suppressSavedChats,
        Func<CodingTurnRequest, CancellationToken, Task<CodingTurnRequest>>? bindTurn,
        Func<string, Task>? releasePane,
        Lazy<Task<CrystalComparisonEvidence>>? evidence,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        lock (_gate)
        {
            pane.Status = SideBySidePaneStatus.Running;
            pane.Stopwatch = sw;
        }
        Notify(force: true);

        var conversationId = $"split-{Id}-{sideCode}";

        var turnRequest = new CodingTurnRequest
        {
            ConversationId = conversationId,
            PolicyOwnerTask = ownerSessionId,
            UserMessage = Request.Prompt,
            AuthenticatedOriginalUserMessage = Request.Prompt,
            LaneName = pane.Spec.LaneName,
            ModelOverride = pane.Spec.ModelOverride,
            Workspace = workspace,
            CommunicationScope = AgentCommunicationScope.UserRequested("swarmcode-side-by-side"),
            Permissions = permissions,
            PlanMode = true,
            ReviewOnly = true,
            SelectionPinned = true,
            AllowHandOff = false,
            StopOnRefusal = true,
            DisableRouteFallback = true,
            LocalInferenceOnly = localInferenceOnly,
            ContextEngineEnabledOverride = pane.Spec.ContextEngineEnabled,
            SuppressSavedChatContext = suppressSavedChats || localInferenceOnly,
            Metadata = new Dictionary<string, string> { [Planning.CodingPlanMode.ComparisonMetadataKey] = "true" },
            ContextObservation = new ContextAttemptObservation(conversationId, 1, observed =>
            {
                if (observed.Native) return;
                lock (_gate)
                    pane.ContextSourceCount = observed.Sources.Count(s => s.Kind.StartsWith("ContextEngine:", StringComparison.Ordinal));
                Notify(force: false);
            }),
            RememberModelResponses = false
        };

        try
        {
            ct.ThrowIfCancellationRequested();
            if (bindTurn is not null) turnRequest = await bindTurn(turnRequest, ct).ConfigureAwait(false);
            if (evidence is not null)
            {
                if (turnRequest.Workspace?.FullRoot != workspace.FullRoot)
                    throw new InvalidOperationException("The task checkout changed. Reopen the comparison.");
                var policy = turnRequest.Permissions ?? CodingPermissionPolicy.AutoNoRules;
                foreach (var tool in new[] { "fs.read_file", Crystals.MarkdownCrystalTools.QueryMdToolId })
                    if (policy.Decide(tool, SwarmCore.Agent.Catalog.ToolSideEffect.ReadOnly).Verdict != CodingPermissionVerdict.Run)
                        throw new InvalidOperationException($"The task permission rules block {tool}.");
                var pair = await evidence.Value.WaitAsync(ct).ConfigureAwait(false);
                turnRequest = turnRequest with
                {
                    UserMessage = pair.Frame(Request.Prompt, pane.Spec.UseCrystal),
                    HostToolsWithheld = true, ReadOnlyInspection = true, SuppressSavedChatContext = true,
                    ContextEngineEnabledOverride = false, RequireSelectedRoute = true
                };
            }
            var replyCompleted = false;
            await foreach (var evt in orchestrator.RunAsync(turnRequest, ct).ConfigureAwait(false))
            {
                var force = false;
                lock (_gate)
                {
                    switch (evt)
                    {
                        case CodingLaneSelected selected:
                            pane.ModelDisplay = $"{selected.Lane.Name} ({selected.Lane.Model})";
                            pane.ExecutedModelId = selected.Lane.Model;
                            force = true;
                            break;
                        case TextChunk delta:
                            pane.Text.Append(delta.Delta);
                            break;
                        case ToolCallStarted started:
                            pane.Tools.Add(new SideBySideToolItem(
                                started.ToolCallId,
                                started.ToolName,
                                SummarizeToolInput(started.Input?.ToJsonString()),
                                IsRunning: true,
                                Succeeded: false,
                                DateTimeOffset.UtcNow,
                                null));
                            force = true;
                            break;
                        case ToolCallCompleted toolCompleted:
                            var idx = pane.Tools.FindLastIndex(t => string.Equals(t.CallId, toolCompleted.ToolCallId, StringComparison.Ordinal));
                            if (idx >= 0)
                            {
                                var prev = pane.Tools[idx];
                                pane.Tools[idx] = prev with
                                {
                                    IsRunning = false,
                                    Succeeded = !toolCompleted.IsError,
                                    CompletedUtc = DateTimeOffset.UtcNow
                                };
                            }
                            force = true;
                            break;
                        case TurnUsageReported usage:
                            // Mixed measured and estimated deltas cannot establish measured savings.
                            pane.HasEstimatedUsage |= evidence is not null && usage.Estimated;
                            if (usage.InputTokens > 0) pane.InputTokens += usage.InputTokens;
                            if (usage.OutputTokens > 0) pane.OutputTokens += usage.OutputTokens;
                            force = true;
                            break;
                        case CodingLaneNotice notice:
                            pane.Notice = notice.Message;
                            force = true;
                            break;
                        case TurnCompleted done:
                            if (pane.Text.Length == 0 && !string.IsNullOrWhiteSpace(done.FinalText))
                                pane.Text.Append(done.FinalText);
                            replyCompleted = true;
                            force = true;
                            break;
                        case TurnErrored err:
                            pane.ErrorMessage = CredentialPatterns.Scrub(err.Message, "[redacted]");
                            force = true;
                            break;
                        case CodingLanesExhausted exhausted:
                            pane.ErrorMessage = CredentialPatterns.Scrub(exhausted.Reason, "[redacted]");
                            force = true;
                            break;
                    }
                }
                Notify(force);
            }

            lock (_gate)
            {
                sw.Stop();
                pane.FinalElapsed = sw.Elapsed;
                pane.Status = ct.IsCancellationRequested ? SideBySidePaneStatus.Stopped
                    : replyCompleted && pane.ErrorMessage is null ? SideBySidePaneStatus.Completed : SideBySidePaneStatus.Failed;
                if (pane.Status == SideBySidePaneStatus.Failed)
                    pane.ErrorMessage ??= "The model stopped without finishing its reply.";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_gate)
            {
                sw.Stop();
                pane.FinalElapsed = sw.Elapsed;
                pane.Status = SideBySidePaneStatus.Stopped;
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                sw.Stop();
                pane.FinalElapsed = sw.Elapsed;
                pane.ErrorMessage = CredentialPatterns.Scrub(ex.Message, "[redacted]");
                pane.Status = SideBySidePaneStatus.Failed;
            }
        }
        finally
        {
            if (releasePane is not null)
            {
                try { await releasePane(conversationId).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    lock (_gate) pane.Notice = "The comparison's temporary data could not be cleared.";
                }
            }
            Notify(force: true);
        }
    }

    private static string? SummarizeToolInput(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson)) return null;
        var flat = CredentialPatterns.Scrub(argsJson.ReplaceLineEndings(" ").Trim(), "[redacted]");
        return flat.Length <= 80 ? flat : flat[..80] + "…";
    }

    private void Notify(bool force)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var now = Environment.TickCount64;
        if (!force && now - Interlocked.Read(ref _lastNotifyTicks) < 80) return;
        Interlocked.Exchange(ref _lastNotifyTicks, now);
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Task? completion;
        lock (_gate) completion = _completion;
        CancelAll();
        _ = DisposeTokensAsync(completion);
    }

    private async Task DisposeTokensAsync(Task? completion)
    {
        try { if (completion is not null) await completion.ConfigureAwait(false); }
        finally
        {
            _preparationCts.Dispose();
            _leftCts.Dispose();
            _rightCts.Dispose();
        }
    }

    private sealed class MutablePane(SideBySidePaneSpec spec)
    {
        public SideBySidePaneSpec Spec { get; } = spec;
        public string? ModelDisplay { get; set; } = spec.ModelOverride;
        public string? ExecutedModelId { get; set; } = spec.ModelOverride;
        public SideBySidePaneStatus Status { get; set; } = SideBySidePaneStatus.Pending;
        public Stopwatch? Stopwatch { get; set; }
        public TimeSpan? FinalElapsed { get; set; }
        public StringBuilder Text { get; } = new();
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
        public bool HasEstimatedUsage { get; set; }
        public int? ContextSourceCount { get; set; }
        public string? ErrorMessage { get; set; }
        public string? Notice { get; set; }
        public List<SideBySideToolItem> Tools { get; } = [];

        public SideBySidePaneSnapshot ToSnapshot() => new(
            Spec.Label,
            Spec.LaneName,
            ModelDisplay,
            Spec.ContextEngineEnabled,
            Status,
            FinalElapsed ?? Stopwatch?.Elapsed ?? TimeSpan.Zero,
            Text.ToString(),
            HasEstimatedUsage ? 0 : InputTokens,
            HasEstimatedUsage ? 0 : OutputTokens,
            ContextSourceCount,
            ErrorMessage,
            Notice,
            Tools.ToArray(),
            ExecutedModelId,
            Spec.UseCrystal);
    }
}
