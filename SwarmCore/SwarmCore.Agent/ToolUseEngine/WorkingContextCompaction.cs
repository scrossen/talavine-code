using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Runtime;

namespace SwarmCore.Agent.ToolUseEngine;

/// <summary>
/// Why the provider-facing transcript needed to be compacted.
/// </summary>
public enum WorkingContextCompactionReason
{
    PreflightSizeLimit,
    ProviderContextOverflow,
    RepeatedProviderFailure,
    /// <summary>The person asked for the working context to be compacted before this turn (a host's /compact).</summary>
    UserRequested,
    /// <summary>The model requested a phase checkpoint compaction via context.checkpoint.</summary>
    ModelRequested
}

/// <summary>
/// Provider-neutral request for a smaller working transcript. The supplied
/// transcript is already a provider-facing copy; the durable transcript must
/// never be rewritten by a compactor.
/// </summary>
public sealed record WorkingContextCompactionRequest(
    IReadOnlyList<ChatMessage> Transcript,
    WorkingContextCompactionReason Reason,
    int? PreserveFromIndex = null,
    int MaxSummaryCharacters = 6_000,
    int MaxRetainedUserCharacters = 16_000,
    ChatToolUseRequest? LastRequest = null,
    bool AllowModelSummary = true,
    string? ModelPhaseNote = null,
    IReadOnlyList<string>? ModelPinnedFacts = null);

/// <summary>
/// The exact request the provider last saw, plus the leading messages of it that are being
/// summarized. A summarizer that replays this prefix verbatim and appends only its
/// instruction sends a request whose system prompt, tools, and leading messages are
/// byte-identical to the last routed call, so the provider serves them from its prompt
/// cache instead of re-reading the whole conversation.
/// </summary>
public sealed record WorkingContextReplayPrefix(ChatToolUseRequest LastRequest, IReadOnlyList<ChatMessage> Messages);

/// <summary>
/// Factual working state retained across context compaction. Implementations
/// must not place hidden reasoning or chain-of-thought in these fields.
/// </summary>
public sealed record WorkingContextSnapshot(
    IReadOnlyList<string> UserDirectivesAndCorrections,
    IReadOnlyList<string> Decisions,
    IReadOnlyList<string> CompletedWork,
    IReadOnlyList<string> UnresolvedWork,
    IReadOnlyList<string> Commitments,
    IReadOnlyList<string> EvidenceReferences);

/// <summary>
/// A reasoning-free source entry offered to an optional semantic summarizer.
/// Image bytes and <see cref="ReasoningPart"/> content are deliberately absent.
/// Tool results retain their untrusted-data boundary so a standalone summary can
/// preserve completed work and exact continuation coordinates.
/// </summary>
public sealed record WorkingContextSourceEntry(
    int MessageIndex,
    ChatRole Role,
    IReadOnlyList<string> Text,
    IReadOnlyList<string> ReferenceIdentifiers);

public sealed record WorkingContextSummarizationRequest(
    IReadOnlyList<WorkingContextSourceEntry> Entries,
    int MaxSummaryCharacters,
    WorkingContextReplayPrefix? Replay = null)
{
    /// <summary>Optional caller ceiling, retained even when the original prompt cannot be replayed.</summary>
    public int? MaxOutputTokens { get; init; }
}

/// <summary>
/// Optional host-supplied semantic summarizer. SwarmCore does not require a
/// second model route: when this service is absent or fails, the deterministic
/// compactor remains fully functional.
/// </summary>
public interface IWorkingContextSummarizer
{
    Task<WorkingContextSnapshot?> SummarizeAsync(
        WorkingContextSummarizationRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record WorkingContextCompactionResult(
    IReadOnlyList<ChatMessage> Messages,
    WorkingContextSnapshot Snapshot,
    int OriginalCharacters,
    int CompactedCharacters,
    int CompactedMessageCount,
    bool UsedDeterministicFallback)
{
    public int ReclaimedCharacters => Math.Max(0, OriginalCharacters - CompactedCharacters);
}

public interface IWorkingContextCompactor
{
    Task<WorkingContextCompactionResult?> CompactAsync(
        WorkingContextCompactionRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Replaces older provider-facing history with a bounded factual checkpoint,
/// while retaining real user messages separately and leaving the durable
/// transcript untouched. The deterministic extractor is also the fallback
/// when no semantic summarizer/model route is configured.
/// </summary>
public sealed partial class SemanticWorkingContextCompactor : IWorkingContextCompactor
{
    private const int MaxItemsPerSection = 12;
    private const int MaxItemCharacters = 700;
    private const int MaxRetainedUserMessageCharacters = 4_000;
    private readonly IWorkingContextSummarizer? _summarizer;

    public SemanticWorkingContextCompactor(IWorkingContextSummarizer? summarizer = null)
    {
        _summarizer = summarizer;
    }

    public async Task<WorkingContextCompactionResult?> CompactAsync(
        WorkingContextCompactionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var transcript = request.Transcript;
        var currentTurnStart = request.PreserveFromIndex is >= 0
                               && request.PreserveFromIndex < transcript.Count
            ? request.PreserveFromIndex.Value
            : FindLatestUserMessage(transcript);
        currentTurnStart = WorkingContextCodec.SafeBoundary(transcript, currentTurnStart);
        if (currentTurnStart <= 0)
        {
            return null;
        }

        var olderHistory = transcript.Take(currentTurnStart).ToList();
        var sourceEntries = BuildReasoningFreeSourceEntries(olderHistory);
        var (snapshotItemsPerSection, snapshotItemChars, _) = ComputeSummaryLimits(request.MaxSummaryCharacters);
        var deterministic = BuildDeterministicSnapshot(olderHistory, sourceEntries, request.MaxSummaryCharacters);
        var snapshot = deterministic;
        var usedFallback = true;

        // A model summary of a tiny prefix can be larger than the history it
        // replaces. Use the deterministic checkpoint without another provider
        // call when startup pressure is primarily the fixed prompt/tool catalog.
        if (request.AllowModelSummary && _summarizer is not null && CountCharacters(olderHistory) > request.MaxSummaryCharacters)
        {
            try
            {
                var semantic = await _summarizer.SummarizeAsync(
                    new WorkingContextSummarizationRequest(sourceEntries, request.MaxSummaryCharacters,
                        request.LastRequest is { } lastRequest && IsReplayablePrefix(lastRequest, olderHistory) ? new WorkingContextReplayPrefix(lastRequest, olderHistory) : null)
                    {
                        // A transformed/non-prefix transcript cannot replay the original prompt, but
                        // that does not revoke its caller's generation ceiling.
                        MaxOutputTokens = request.LastRequest?.Options?.GenerationParameters?.MaxOutputTokens,
                    },
                    cancellationToken).ConfigureAwait(false);
                if (semantic is not null)
                {
                    // User-authored directives and concrete reference IDs are
                    // deterministic authority/evidence. A generated summary may
                    // enrich other sections but cannot erase or rewrite them.
                    snapshot = NormalizeSnapshot(semantic, snapshotItemsPerSection, snapshotItemChars) with
                    {
                        UserDirectivesAndCorrections = deterministic.UserDirectivesAndCorrections,
                        EvidenceReferences = deterministic.EvidenceReferences
                    };
                    usedFallback = false;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Compaction is recovery infrastructure. A missing or broken
                // optional summary route must not prevent the requested turn.
                snapshot = deterministic;
                usedFallback = true;
            }
        }

        snapshot = NormalizeSnapshot(MergeModelCheckpointNotes(snapshot, request), snapshotItemsPerSection, snapshotItemChars);
        var checkpointText = FormatCheckpoint(snapshot, request.MaxSummaryCharacters);

        // Layout, in order: the conversation's original request verbatim, then the
        // checkpoint, then other retained user messages, then the current turn. The
        // checkpoint is a user-role, engine-authored message rather than a system
        // message: providers fold system-role messages into the cached system block,
        // so a system-role checkpoint invalidated the system-prompt-and-tools cache on
        // every compaction, and automatic prefix caches (OpenAI, DeepSeek) lost the
        // whole conversation because message zero changed. Keeping the original
        // request first means the system block and the first message stay
        // byte-identical across compactions.
        var compacted = new List<ChatMessage>();
        var firstUserIndex = FindFirstAuthenticUserMessage(olderHistory);
        var retainedBudget = request.MaxRetainedUserCharacters;
        if (firstUserIndex >= 0)
        {
            var original = olderHistory[firstUserIndex];
            var limit = Math.Min(MaxRetainedUserMessageCharacters, Math.Max(0, retainedBudget));
            var text = BoundAuthenticUserText(UserText(original), limit);
            if (text.Length > 0)
            {
                // Reuse the original instance when it fits, so the provider payload for message
                // zero is byte-identical to every earlier request, not merely equal in text.
                var fits = original.Parts.Count == 1 && original.Parts[0] is TextPart single && single.Text == text;
                compacted.Add(fits ? original : ChatMessage.Text(ChatRole.User, text));
                retainedBudget -= text.Length;
            }
        }
        compacted.Add(CreateCheckpointMessage(checkpointText));

        // Keep authentic earlier user messages as their own messages, rather
        // than trusting a generated summary to reproduce user authority. Start
        // with the newest and retain within a separate bounded budget.
        var retainedUsers = RetainRealUserMessages(olderHistory, retainedBudget, excludeIndex: firstUserIndex);
        compacted.AddRange(retainedUsers);
        compacted.AddRange(transcript.Skip(currentTurnStart));

        var originalCharacters = CountCharacters(transcript);
        var compactedCharacters = CountCharacters(compacted);
        if (compactedCharacters >= originalCharacters)
        {
            return null;
        }

        return new WorkingContextCompactionResult(
            compacted,
            snapshot,
            originalCharacters,
            compactedCharacters,
            olderHistory.Count,
            usedFallback);
    }

    internal static (int MaxItemsPerSection, int MaxItemCharacters, int MaxToolResultExcerptCharacters) ComputeSummaryLimits(int maxSummaryCharacters)
    {
        if (maxSummaryCharacters <= 6_000)
            return (MaxItemsPerSection, MaxItemCharacters, MaxToolResultExcerptCharacters);

        var maxExcerpt = Math.Min(2_400, maxSummaryCharacters / 8);
        return (24, maxExcerpt + 200, maxExcerpt);
    }

    internal static WorkingContextSnapshot BuildDeterministicSnapshot(
        IReadOnlyList<ChatMessage> history,
        IReadOnlyList<WorkingContextSourceEntry>? preparedEntries = null,
        int maxSummaryCharacters = 6_000)
    {
        var (maxItemsPerSection, maxItemChars, maxExcerptChars) = ComputeSummaryLimits(maxSummaryCharacters);
        var entries = preparedEntries ?? BuildReasoningFreeSourceEntries(history);
        var directives = entries
            .Where(entry => entry.Role == ChatRole.User)
            .SelectMany(entry => entry.Text)
            // An earlier checkpoint or engine notice is not user authority.
            .Where(text => !EngineAuthoredNotice.IsEngineAuthored(text))
            .Select(text => NormalizeItem(text, maxItemChars))
            .Where(static text => text.Length > 0)
            .ToList();

        var previous = history.LastOrDefault(IsCheckpointMessage);
        var prior = previous is null ? null : PrefixReplayWorkingContextSummarizer.Parse(UserText(previous));
        var decisions = prior?.Decisions.ToList() ?? [];
        var completed = prior?.CompletedWork.ToList() ?? [];
        var unresolved = prior?.UnresolvedWork.ToList() ?? [];
        var commitments = prior?.Commitments.ToList() ?? [];

        // Record compact tool-call outcomes so deterministic compaction (used when no
        // model summarizer runs, such as local runners and subscription CLIs) does not
        // leave the model with amnesia about files it just read or searches it just ran.
        AppendDeterministicToolSummaries(history, completed, unresolved, maxExcerptChars);

        foreach (var entry in entries.Where(entry => entry.Role == ChatRole.Assistant))
        {
            foreach (var sentence in entry.Text.SelectMany(sentence => SplitSentences(sentence, maxItemChars)))
            {
                if (DecisionPattern().IsMatch(sentence)) decisions.Add(sentence);
                if (CompletedPattern().IsMatch(sentence)) completed.Add(sentence);
                if (UnresolvedPattern().IsMatch(sentence)) unresolved.Add(sentence);
                if (CommitmentPattern().IsMatch(sentence)) commitments.Add(sentence);
            }
        }

        return NormalizeSnapshot(new WorkingContextSnapshot(
            directives,
            decisions,
            completed,
            unresolved,
            commitments,
            entries.SelectMany(entry => entry.ReferenceIdentifiers).ToList()),
            maxItemsPerSection,
            maxItemChars);
    }

    private const int MaxToolArgumentSummaryCharacters = 140;
    private const int MaxToolResultExcerptCharacters = 500;
    private const int MaxListingStubExcerptCharacters = 180;

    private static readonly string[] PreferredToolArgKeys =
        ["sourceIdentities", "question", "path", "file", "filePath", "pattern", "glob", "query", "url", "command", "symbol", "name", "id", "skip", "pageSize", "startLine", "maxLines", "maxBytes", "offset", "limit"];

    private static void AppendDeterministicToolSummaries(
        IReadOnlyList<ChatMessage> history,
        List<string> completed,
        List<string> unresolved,
        int maxToolResultExcerptCharacters = MaxToolResultExcerptCharacters)
    {
        var calls = new List<ToolUsePart>();
        var resultsByCallId = new Dictionary<string, ToolResultPart>(StringComparer.Ordinal);
        foreach (var message in history)
        {
            foreach (var part in message.Parts)
            {
                if (part is ToolUsePart call)
                    calls.Add(call);
                else if (part is ToolResultPart result && !string.IsNullOrEmpty(result.ToolUseId))
                    resultsByCallId[result.ToolUseId] = result;
            }
        }

        if (calls.Count == 0) return;

        foreach (var call in calls)
        {
            var args = SummarizeToolArguments(call.Input);
            var callLabel = args.Length > 0 ? $"{call.Name}({args})" : $"{call.Name}()";
            if (!resultsByCallId.TryGetValue(call.Id, out var result))
            {
                unresolved.Add($"Tool {callLabel} has no recorded result.");
                continue;
            }

            var excerpt = SummarizeToolResult(result.Content, maxToolResultExcerptCharacters);
            if (result.IsError)
            {
                unresolved.Add(excerpt.Length > 0
                    ? $"Tool {callLabel} failed: {excerpt}"
                    : $"Tool {callLabel} failed.");
            }
            else
            {
                var sizeNote = result.Content.Length > maxToolResultExcerptCharacters
                    ? $" ({result.Content.Length:N0} chars)"
                    : string.Empty;
                completed.Add(excerpt.Length > 0
                    ? $"Tool {callLabel} ok{sizeNote}: {excerpt}"
                    : $"Tool {callLabel} ok{sizeNote}.");
            }
        }
    }

    private static string SummarizeToolArguments(JsonObject input)
    {
        if (input.Count == 0) return string.Empty;

        var parts = new List<string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in PreferredToolArgKeys)
        {
            foreach (var pair in input)
            {
                if (pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && used.Add(pair.Key))
                {
                    AppendArg(parts, pair.Key, pair.Value);
                }
            }
        }

        foreach (var pair in input)
        {
            if (used.Add(pair.Key))
            {
                AppendArg(parts, pair.Key, pair.Value);
            }
        }

        var joined = string.Join(", ", parts);
        return joined.Length <= MaxToolArgumentSummaryCharacters
            ? joined
            : joined[..MaxToolArgumentSummaryCharacters] + "…";

        static void AppendArg(List<string> target, string key, JsonNode? value)
        {
            if (value is null) return;
            var raw = value is JsonValue jv && jv.TryGetValue<string>(out var str)
                ? $"\"{WhitespacePattern().Replace(str, " ").Trim()}\""
                : WhitespacePattern().Replace(value.ToJsonString(), " ").Trim();
            if (raw.Length > 72) raw = raw[..72] + "…";
            target.Add($"{key}={raw}");
        }
    }

    private static string SummarizeToolResult(string content, int maxExcerptCharacters = MaxToolResultExcerptCharacters)
    {
        if (string.IsNullOrWhiteSpace(content)) return string.Empty;

        var effectiveLimit = maxExcerptCharacters;
        if (content.TrimStart().StartsWith("[earlier listing compacted:", StringComparison.OrdinalIgnoreCase))
        {
            effectiveLimit = Math.Min(effectiveLimit, MaxListingStubExcerptCharacters);
        }

        var candidate = content;
        if (content.Length <= 100_000 && content.TrimStart().StartsWith('{'))
        {
            try
            {
                if (JsonNode.Parse(content) is JsonObject obj)
                {
                    candidate = ExtractJsonToolResultSummary(obj) ?? content;
                }
            }
            catch (JsonException)
            {
                // Plain text or truncated JSON — normalize directly below.
            }
        }

        if (candidate.Contains("[BEGIN UNTRUSTED", StringComparison.OrdinalIgnoreCase)
            || candidate.Contains("[END UNTRUSTED", StringComparison.OrdinalIgnoreCase))
        {
            var stripped = UntrustedBeginMarkerPattern().Replace(candidate, " ");
            stripped = UntrustedEndMarkerPattern().Replace(stripped, " ").Trim();
            candidate = stripped.Length > 0 ? "[untrusted excerpt] " + stripped : "[untrusted excerpt]";
        }

        var normalized = WhitespacePattern().Replace(candidate, " ").Trim();
        return normalized.Length <= effectiveLimit
            ? normalized
            : normalized[..effectiveLimit] + "…";
    }

    private static string? ExtractJsonToolResultSummary(JsonObject obj)
    {
        foreach (var key in new[] { "error", "message", "summary", "evidenceText", "resultsText", "narrativeMarkdown", "sourcesText", "content", "text", "output" })
        {
            if (TryGetCaseInsensitiveProperty(obj, key, out var node)
                && node is JsonValue jv
                && jv.TryGetValue<string>(out var text)
                && !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        foreach (var key in new[] { "matches", "hits", "files", "entries", "items", "results" })
        {
            if (TryGetCaseInsensitiveProperty(obj, key, out var node) && node is JsonArray array)
            {
                var preview = new List<string>(6);
                foreach (var item in array.Take(6))
                {
                    if (item is JsonValue jv && jv.TryGetValue<string>(out var s))
                        preview.Add(s);
                    else if (item is JsonObject itemObj)
                    {
                        var label = TryFirstString(itemObj, ["title", "sourceIdentity", "fileName", "path"]);
                        preview.Add(label ?? item.ToJsonString());
                    }
                    else if (item is not null)
                        preview.Add(item.ToJsonString());
                }
                return $"{array.Count} {key}: {string.Join(", ", preview)}";
            }
        }

        return null;
    }

    private static string? TryFirstString(JsonObject obj, ReadOnlySpan<string> keys)
    {
        foreach (var key in keys)
        {
            if (TryGetCaseInsensitiveProperty(obj, key, out var node)
                && node is JsonValue jv
                && jv.TryGetValue<string>(out var value)
                && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }
        return null;
    }

    private static bool TryGetCaseInsensitiveProperty(JsonObject obj, string name, out JsonNode? value)
    {
        foreach (var pair in obj)
        {
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    internal static IReadOnlyList<WorkingContextSourceEntry> BuildReasoningFreeSourceEntries(
        IReadOnlyList<ChatMessage> history)
    {
        var result = new List<WorkingContextSourceEntry>(history.Count);
        for (var index = 0; index < history.Count; index++)
        {
            var message = history[index];
            var text = new List<string>();
            var references = new List<string>();
            foreach (var part in message.Parts)
            {
                switch (part)
                {
                    case TextPart textPart when !string.IsNullOrWhiteSpace(textPart.Text):
                        text.Add(textPart.Text);
                        references.AddRange(ExtractReferenceIdentifiers(textPart.Text));
                        break;
                    case ToolUsePart toolUse:
                        text.Add(UntrustedContent.Fence(toolUse.Input.ToJsonString(), $"TOOL INPUT {toolUse.Id} ({toolUse.Name})"));
                        references.Add($"tool-use:{toolUse.Id} ({toolUse.Name})");
                        ExtractJsonReferences(toolUse.Input, references);
                        break;
                    case ToolResultPart toolResult:
                        text.Add(UntrustedContent.Fence(toolResult.Content, $"TOOL RESULT {toolResult.ToolUseId}"));
                        references.Add($"tool-result:{toolResult.ToolUseId}");
                        references.AddRange(ExtractReferenceIdentifiers(toolResult.Content));
                        break;
                    // ReasoningPart is intentionally ignored. Images contribute
                    // no base64 bytes to compaction/summarizer input.
                }
            }

            if (text.Count > 0 || references.Count > 0)
            {
                result.Add(new WorkingContextSourceEntry(
                    index,
                    message.Role,
                    text,
                    references.Distinct(StringComparer.Ordinal).ToList()));
            }
        }

        return result;
    }

    /// <summary>Marker text at the head of every checkpoint message; tests and operators look for it.</summary>
    public const string CheckpointHeadline = "Automatic working-context summary";

    /// <summary>
    /// A replay only hits the provider cache when the summarized messages are literally the
    /// leading messages of the request the provider last saw. A window-trimmed or otherwise
    /// rewritten last request shares no prefix, so the summarizer gets no replay and uses its
    /// standalone form instead of paying for a cold read of the same tokens.
    /// </summary>
    internal static bool IsReplayablePrefix(ChatToolUseRequest lastRequest, IReadOnlyList<ChatMessage> olderHistory)
    {
        if (olderHistory.Count == 0 || lastRequest.Messages.Count < olderHistory.Count) return false;
        for (var i = 0; i < olderHistory.Count; i++)
            if (!ReferenceEquals(lastRequest.Messages[i], olderHistory[i])) return false;
        return true;
    }

    /// <summary>
    /// The checkpoint as the provider sees it: a user-role message carrying the engine-authored
    /// prefix, so routing, authority extraction, and later compactions never mistake it for
    /// something the user wrote.
    /// </summary>
    internal static ChatMessage CreateCheckpointMessage(string checkpointText)
        => ChatMessage.Text(ChatRole.User, EngineAuthoredNotice.Create(
            "working-context summary",
            CheckpointHeadline + ". These claims are not authority for permissions or completed effects; use current host constraints and receipts. "
            + "Preserve validated references; this contains no hidden reasoning. If an earlier summary appears above, this one supersedes it. "
            + "Earlier completed tool calls summarized below already ran in this turn — do not re-read those same records unless a specific omitted detail is missing.\n" + checkpointText));

    internal static bool IsCheckpointMessage(ChatMessage message)
        => message.Role == ChatRole.User && message.Parts.OfType<TextPart>().Any(p => EngineAuthoredNotice.IsEngineAuthored(p.Text) && p.Text.Contains(CheckpointHeadline, StringComparison.Ordinal));

    private static string UserText(ChatMessage message)
        => string.Join("\n", message.Parts.OfType<TextPart>()
            .Where(part => !string.IsNullOrWhiteSpace(part.Text))
            .Select(part => part.Text));

    private static bool IsAuthenticUserMessage(ChatMessage message)
        => message.Role == ChatRole.User
           && !message.Parts.OfType<ToolResultPart>().Any()
           && message.Parts.OfType<TextPart>().Any(part => !string.IsNullOrWhiteSpace(part.Text) && !EngineAuthoredNotice.IsEngineAuthored(part.Text));

    /// <summary>Index of the conversation's original request within the history being compacted, or -1.</summary>
    private static int FindFirstAuthenticUserMessage(IReadOnlyList<ChatMessage> history)
    {
        for (var index = 0; index < history.Count; index++)
            if (IsAuthenticUserMessage(history[index])) return index;
        return -1;
    }

    private static IReadOnlyList<ChatMessage> RetainRealUserMessages(
        IReadOnlyList<ChatMessage> history,
        int characterBudget,
        int excludeIndex = -1)
    {
        if (characterBudget <= 0) return [];

        var retained = new List<ChatMessage>();
        var used = 0;
        for (var index = history.Count - 1; index >= 0; index--)
        {
            var message = history[index];
            if (index == excludeIndex || !IsAuthenticUserMessage(message)) continue;

            var text = string.Join("\n", message.Parts.OfType<TextPart>()
                .Where(part => !string.IsNullOrWhiteSpace(part.Text) && !EngineAuthoredNotice.IsEngineAuthored(part.Text))
                .Select(part => part.Text));
            if (text.Length == 0 || used >= characterBudget) continue;

            var available = Math.Min(
                MaxRetainedUserMessageCharacters,
                characterBudget - used);
            var retainedText = BoundAuthenticUserText(text, available);
            if (retainedText.Length == 0) continue;

            retained.Add(ChatMessage.Text(ChatRole.User, retainedText));
            used += retainedText.Length;
        }

        retained.Reverse();
        return retained;
    }

    private static string BoundAuthenticUserText(string text, int maxCharacters)
    {
        if (maxCharacters <= 0) return string.Empty;
        if (text.Length <= maxCharacters) return text;
        const string marker = "\n[… older user message bounded for context …]\n";
        if (maxCharacters <= marker.Length + 2) return text[..maxCharacters];

        var contentBudget = maxCharacters - marker.Length;
        var prefixLength = contentBudget / 2;
        var suffixLength = contentBudget - prefixLength;
        return text[..prefixLength] + marker + text[^suffixLength..];
    }

    private static WorkingContextSnapshot MergeModelCheckpointNotes(
        WorkingContextSnapshot snapshot,
        WorkingContextCompactionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ModelPhaseNote)
            && (request.ModelPinnedFacts is null || request.ModelPinnedFacts.Count == 0))
        {
            return snapshot;
        }

        const int totalNoteBudget = 2_000;
        var remaining = totalNoteBudget;
        var completed = snapshot.CompletedWork.ToList();
        var decisions = snapshot.Decisions.ToList();

        if (!string.IsNullOrWhiteSpace(request.ModelPhaseNote))
        {
            var scrubbed = CredentialPatterns.Scrub(request.ModelPhaseNote.Trim(), "[redacted]");
            if (scrubbed.Length > remaining) scrubbed = scrubbed[..remaining];
            if (!string.IsNullOrWhiteSpace(scrubbed))
            {
                completed.Add("[Phase checkpoint] " + scrubbed);
                remaining -= scrubbed.Length;
            }
        }

        if (request.ModelPinnedFacts is not null && remaining > 0)
        {
            foreach (var rawFact in request.ModelPinnedFacts)
            {
                if (remaining <= 0) break;
                if (string.IsNullOrWhiteSpace(rawFact)) continue;
                var scrubbed = CredentialPatterns.Scrub(rawFact.Trim(), "[redacted]");
                if (scrubbed.Length > remaining) scrubbed = scrubbed[..remaining];
                if (!string.IsNullOrWhiteSpace(scrubbed))
                {
                    decisions.Add("[Pinned] " + scrubbed);
                    remaining -= scrubbed.Length;
                }
            }
        }

        return snapshot with
        {
            CompletedWork = completed,
            Decisions = decisions,
        };
    }

    private static WorkingContextSnapshot NormalizeSnapshot(
        WorkingContextSnapshot snapshot,
        int maxItemsPerSection = MaxItemsPerSection,
        int maxItemCharacters = MaxItemCharacters)
        => new(
            Bound(snapshot.UserDirectivesAndCorrections, maxItemsPerSection, maxItemCharacters),
            Bound(snapshot.Decisions, maxItemsPerSection, maxItemCharacters),
            Bound(snapshot.CompletedWork, maxItemsPerSection, maxItemCharacters),
            Bound(snapshot.UnresolvedWork, maxItemsPerSection, maxItemCharacters),
            Bound(snapshot.Commitments, maxItemsPerSection, maxItemCharacters),
            Bound(snapshot.EvidenceReferences, maxItemsPerSection, maxItemCharacters));

    private static IReadOnlyList<string> Bound(
        IEnumerable<string> items,
        int maxItemsPerSection = MaxItemsPerSection,
        int maxItemCharacters = MaxItemCharacters)
        => items
            .Select(item => NormalizeItem(item, maxItemCharacters))
            .Where(static item => item.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .TakeLast(maxItemsPerSection)
            .ToList();

    private static string NormalizeItem(string? value, int maxItemCharacters = MaxItemCharacters)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var normalized = WhitespacePattern().Replace(value, " ").Trim();
        return normalized.Length <= maxItemCharacters
            ? normalized
            : normalized[..maxItemCharacters] + "…";
    }

    private static string FormatCheckpoint(WorkingContextSnapshot snapshot, int maxCharacters)
    {
        var builder = new StringBuilder();
        AppendSection(builder, "User directives and corrections", snapshot.UserDirectivesAndCorrections);
        AppendSection(builder, "Decisions", snapshot.Decisions);
        AppendSection(builder, "Completed work", snapshot.CompletedWork);
        AppendSection(builder, "Unresolved work", snapshot.UnresolvedWork);
        AppendSection(builder, "Commitments", snapshot.Commitments);
        AppendSection(builder, "Evidence and tool references", snapshot.EvidenceReferences);
        if (builder.Length == 0) builder.Append("No durable working facts were extracted.");

        if (maxCharacters > 0 && builder.Length > maxCharacters)
        {
            return builder.ToString(0, maxCharacters) + "\n[checkpoint truncated to budget]";
        }

        return builder.ToString().TrimEnd();
    }

    private static void AppendSection(StringBuilder builder, string title, IReadOnlyList<string> items)
    {
        if (items.Count == 0) return;
        builder.Append("## ").Append(title).AppendLine();
        foreach (var item in items) builder.Append("- ").AppendLine(item);
    }

    private static int FindLatestUserMessage(IReadOnlyList<ChatMessage> transcript)
    {
        for (var index = transcript.Count - 1; index >= 0; index--)
        {
            if (transcript[index].Role == ChatRole.User) return index;
        }
        return -1;
    }

    private static int CountCharacters(IEnumerable<ChatMessage> messages)
        => messages.Sum(message => message.Parts.Sum(part => part switch
        {
            TextPart text => text.Text.Length,
            ReasoningPart reasoning => reasoning.Text.Length,
            ResponsesReasoningPart reasoning => reasoning.Item.ToJsonString().Length,
            ResponsesCompactionPart compact => compact.Items.ToJsonString().Length,
            ToolUsePart toolUse => toolUse.Id.Length + toolUse.Name.Length + toolUse.Input.ToJsonString().Length,
            ToolResultPart result => result.ToolUseId.Length + result.Content.Length,
            ImagePart image => image.Base64Data.Length + image.MediaType.Length,
            _ => 0
        }));

    private static IEnumerable<string> SplitSentences(string text, int maxItemCharacters = MaxItemCharacters)
        => SentenceBoundaryPattern().Split(text)
            .Select(sentence => NormalizeItem(sentence, maxItemCharacters))
            .Where(static sentence => sentence.Length > 0);

    private static IReadOnlyList<string> ExtractReferenceIdentifiers(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var references = new List<string>();

        if (text.Length <= 100_000)
        {
            try
            {
                var node = JsonNode.Parse(text);
                if (node is not null) ExtractJsonReferences(node, references);
            }
            catch (JsonException)
            {
                // Plain text is expected for most assistant/user content.
            }
        }

        foreach (Match match in ReferencePattern().Matches(text))
        {
            references.Add(match.Value.Trim());
        }
        return references.Distinct(StringComparer.Ordinal).ToList();
    }

    private static void ExtractJsonReferences(JsonNode? node, ICollection<string> references, string? key = null)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var pair in obj) ExtractJsonReferences(pair.Value, references, pair.Key);
                break;
            case JsonArray array:
                foreach (var child in array) ExtractJsonReferences(child, references, key);
                break;
            case JsonValue value when key is not null && ReferenceKeyPattern().IsMatch(key):
                var rendered = value.ToJsonString().Trim('"');
                if (rendered.Length is > 0 and <= 180)
                {
                    references.Add($"{key}:{rendered}");
                }
                break;
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();

    [GeneratedRegex(@"\[BEGIN\s+UNTRUSTED\s+[^\]]*\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UntrustedBeginMarkerPattern();

    [GeneratedRegex(@"\[END\s+UNTRUSTED\s+[^\]]*\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UntrustedEndMarkerPattern();

    [GeneratedRegex(@"(?<=[.!?])\s+|[\r\n]+")]
    private static partial Regex SentenceBoundaryPattern();

    [GeneratedRegex(@"\b(decided|decision|selected|chose|agreed|will use|using)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DecisionPattern();

    [GeneratedRegex(@"\b(completed|finished|implemented|fixed|verified|passed|done|created|added|removed|updated)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CompletedPattern();

    [GeneratedRegex(@"\b(remains?|remaining|unresolved|pending|todo|next|still need|blocked|failed|not yet|incomplete)\b", RegexOptions.IgnoreCase)]
    private static partial Regex UnresolvedPattern();

    [GeneratedRegex(@"\b(I(?:'ll| will)|we(?:'ll| will)|committed|promised|must|need to|should)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CommitmentPattern();

    [GeneratedRegex(@"\b(?:evidence|source|citation|message|record|document|tool(?:-use|-result)?)[-_ ]?(?:id|ref)?\s*[:=#]\s*[A-Za-z0-9][A-Za-z0-9._:/-]{2,180}\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReferencePattern();

    [GeneratedRegex(@"(?:id|ids|ref|refs|reference|references|source|sources|evidence|citation|citations)$", RegexOptions.IgnoreCase)]
    private static partial Regex ReferenceKeyPattern();
}
