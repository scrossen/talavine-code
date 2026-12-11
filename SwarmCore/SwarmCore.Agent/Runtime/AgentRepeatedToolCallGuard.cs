using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Catalog;

namespace SwarmCore.Agent.Runtime;

public sealed class RepeatedToolCallOptions
{
    public const string SectionName = "AgentTools:RepeatedCallGuard";

    /// <summary>Maximum identical failures or empty-success loops before redirecting the model.</summary>
    public int RepeatedCallLimit { get; set; } = 3;
}

/// <summary>
/// Shared invocation guard that stops any agent (Assistant, Coding, or Worker) from repeating the
/// same failing call, the same tool error across arguments, or redundant identical read-only calls
/// without any intervening mutating action. Redirects are advice to the model — never a user prompt.
/// </summary>
public sealed class AgentRepeatedToolCallGuard(IOptions<RepeatedToolCallOptions>? options = null) : IToolInvocationGuard
{
    public bool InspectsReadOnlyCalls => true;

    public const string BlockMarker = "repeated identical call";
    public const string RecoveryMarker = "tool recovery exhausted";
    public const string ReadOnlyRepeatMarker = "redundant read-only call";

    public static bool IsRecoveryBlock(string? result) =>
        result?.Contains(BlockMarker, StringComparison.OrdinalIgnoreCase) == true
        || result?.Contains(RecoveryMarker, StringComparison.OrdinalIgnoreCase) == true;

    public static bool IsFailureResult(bool isError, string content) => isError || LooksLikeError(content);

    private static bool IsReadOnlyRepeatRedirect(string? result) =>
        result?.Contains(ReadOnlyRepeatMarker, StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsGuardRedirect(string? result) => IsRecoveryBlock(result) || IsReadOnlyRepeatRedirect(result);

    private static readonly HashSet<string> MutatingToolIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "fs.write_file", "code.edit_file", "notebook.edit",
        "Edit", "Write", "MultiEdit", "NotebookEdit", "write_file", "replace",
        "write_to_file", "replace_file_content", "multi_replace_file_content", "sed_file",
        "edit_file", "create_file", "apply_patch", "str_replace", "search_replace", "delete_file", "remove_file",
        "git.commit", "shell.exec", "Bash", "PowerShell", "run_shell_command", "run_command",
        "run_terminal_cmd", "shell", "execute_command",
    };

    private static readonly HashSet<string> PureReadOnlyToolIds = new(StringComparer.OrdinalIgnoreCase)
    {
        // Coding & workspace read-only tools
        "fs.read_file",
        "fs.list_files",
        "fs.read_json",
        "code.glob",
        "code.grep",
        "notebook.read",
        "history.search",
        "skills.read",
        "context.search",
        "git.status",
        "git.diff",
        "git.log",
        "credentials.list",
        "catalog.search_tools",
        "models.inspect",
        "memory.search",
        "memory.read",
        "repo_memory.search",
        "repo_memory.read",
        "plan.read",
        "Read",
        "Glob",
        "Grep",
        "LS",
        // Talavine Assistant & Worker read-only tools
        "context.build-pack",
        "messages.search",
        "messages.get",
        "contacts.search",
        "calendar.list",
        "matters.list",
        "matters.get",
        "notes.search",
        "model-scout.status",
        "model-scout.explain-routing",
        "schedules.list",
        "workers.runs",
        "work.read-history",
        "tools.search",
    };

    private static readonly HashSet<string> PollingOrLiveObservationToolIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "agents.wait",
        "agents.status",
        "agents.list",
        "shell.background.output",
        "shell.background.list",
        "browser.observe",
        "computer.observe",
        "computer.windows",
        "desktop.inspect",
        "desktop.list_windows",
        "preview.observe",
        "peers.wait",
        "peers.inbox",
        "peers.screen",
        "peers.transfer_status",
        "goal_email.status",
        "message_watch.wait",
        "wait_for_message",
    };

    private static readonly HashSet<string> ResponseSizingKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "maxTokens",
        "pageCharacters",
        "pageSize",
        "take",
        "limit",
        "maxResults",
    };

    private static readonly HashSet<string> ContinuationCursorKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "nextCursor",
        "nextStart",
        "nextSkip",
        "nextOffset",
        "nextPageToken",
    };

    private static readonly JsonSerializerOptions Canonical = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    public Task<ToolGuardDecision> InspectAsync(ToolInvocationRequest request, CancellationToken ct = default)
        => InspectWithLimitAsync(request, options?.Value.RepeatedCallLimit ?? 3);

    public Task<ToolGuardDecision> InspectWithLimitAsync(ToolInvocationRequest request, int configuredLimit)
    {
        var limit = Math.Max(2, configuredLimit);
        var transcript = request.Transcript;
        if (transcript is null || transcript.Count == 0) return Task.FromResult(ToolGuardDecision.Allow());

        JsonNode? rawInputNode;
        string inputJson;
        try
        {
            rawInputNode = request.RawInput ?? JsonSerializer.SerializeToNode(request.Input, Canonical);
            inputJson = Normalize(rawInputNode);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException) { return Task.FromResult(ToolGuardDecision.Allow()); }

        if (ShouldGuardRepeatedReadOnlySuccess(request))
        {
            var readOnlyLimit = Math.Min(2, limit);
            var repeatedReads = CountIdenticalReadOnlySuccesses(transcript, request.ToolId, inputJson, out var priorRedirects, request.ReadOnlyToolIds, rawInputNode);
            if (repeatedReads >= readOnlyLimit)
            {
                if (priorRedirects > 0)
                    return Task.FromResult(ToolGuardDecision.Redirect(
                        $"{RecoveryMarker}: {request.ToolId} was already redirected as a {ReadOnlyRepeatMarker} after returning identical results {repeatedReads} times with no changes since then. " +
                        "Use the result you already have, call a different tool, or provide your answer."));

                return Task.FromResult(ToolGuardDecision.Redirect(
                    $"This is a {ReadOnlyRepeatMarker}: you already ran {request.ToolId} with these exact arguments {repeatedReads} times earlier in this turn and received the result above; " +
                    "no changes were made since then. Use the result you already have, call a different tool, or provide your answer."));
            }
        }

        if (request.EffectiveSideEffect is not (ToolSideEffect.ReadOnly or ToolSideEffect.ExecutionMetadata)
            && CountEmptySuccesses(transcript, request.ToolId, inputJson) >= limit)
            return Task.FromResult(ToolGuardDecision.Redirect(
                $"{RecoveryMarker}: this identical command already returned success without output {limit} times. " +
                "Inspect the actual files or owning service result before repeating it. A successful exit code does not prove the goal is complete. " +
                "Use a different verification step or approach; do not repeat a completed or uncertain effect."));

        var failures = CountIdenticalFailures(transcript, request.ToolId, inputJson);
        if (failures < limit)
        {
            var repeatedError = CountRepeatedError(transcript, request.ToolId);
            if (repeatedError < limit) return Task.FromResult(ToolGuardDecision.Allow());
            return Task.FromResult(ToolGuardDecision.Redirect(
                $"{RecoveryMarker}: {request.ToolId} returned the same failure {repeatedError} times despite retries. " +
                "Stop guessing arguments. Inspect the tool contract or use a different tool to make progress. " +
                "Do not repeat an external action whose outcome is uncertain. If no workaround succeeds, explain the blocker; the harness can hand off to another lane."));
        }

        return Task.FromResult(ToolGuardDecision.Redirect(
            $"This is a {BlockMarker}: {request.ToolId} has already run {failures} times with exactly these arguments and failed every time. " +
            "Running it again will fail the same way. Read the earlier error, change the approach (different arguments, a different tool, or inspect the state first), " +
            "or explain the blocker to the user."));
    }

    public static bool IsPollingOrLiveObservationTool(string toolId)
        => PollingOrLiveObservationToolIds.Contains(toolId);

    private static bool ShouldGuardRepeatedReadOnlySuccess(ToolInvocationRequest request)
        => request.EffectiveSideEffect is ToolSideEffect.ReadOnly or ToolSideEffect.ExecutionMetadata
           && !MutatingToolIds.Contains(request.ToolId)
           && !PollingOrLiveObservationToolIds.Contains(request.ToolId);

    private static bool IsPureReadOnlyHistoryTool(string historyToolId, string guardedToolId, IReadOnlySet<string>? readOnlyToolIds)
        => PureReadOnlyToolIds.Contains(historyToolId)
           || (readOnlyToolIds?.Contains(historyToolId) == true)
           || historyToolId.Equals(guardedToolId, StringComparison.OrdinalIgnoreCase);

    public static int CountIdenticalReadOnlySuccesses(
        IReadOnlyList<ChatMessage> transcript,
        string toolId,
        string inputJson,
        out int priorRedirects,
        IReadOnlySet<string>? readOnlyToolIds = null,
        JsonNode? currentRawInput = null)
    {
        var currentTurn = CurrentTurn(transcript);
        HashSet<string>? inFlightTrailingBatchCallIds = null;
        for (var i = currentTurn.Count - 1; i >= 0; i--)
        {
            if (currentTurn[i].Role != ChatRole.Assistant) continue;
            HashSet<string>? candidateIds = null;
            foreach (var part in currentTurn[i].Parts)
            {
                if (part is ToolUsePart use)
                    (candidateIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(use.Id);
            }
            if (candidateIds is { Count: > 0 })
            {
                var resolvedCount = 0;
                for (var j = i + 1; j < currentTurn.Count; j++)
                {
                    foreach (var part in currentTurn[j].Parts)
                    {
                        if (part is ToolResultPart res && candidateIds.Contains(res.ToolUseId))
                            resolvedCount++;
                    }
                }
                if (resolvedCount < candidateIds.Count)
                    inFlightTrailingBatchCallIds = candidateIds;
            }
            break;
        }

        var calls = new Dictionary<string, ToolUsePart>(StringComparer.Ordinal);
        var successes = 0;
        priorRedirects = 0;
        foreach (var message in currentTurn)
        foreach (var part in message.Parts)
        {
            if (part is ToolUsePart use) calls[use.Id] = use;
            if (part is not ToolResultPart result || !calls.TryGetValue(result.ToolUseId, out var call)) continue;

            var sameTool = call.Name.Equals(toolId, StringComparison.OrdinalIgnoreCase);
            var sameExactCall = sameTool && Normalize(call.Input) == inputJson;

            if (IsGuardRedirect(result.Content))
            {
                if (sameTool
                    && IsReadOnlyRepeatRedirect(result.Content)
                    && inFlightTrailingBatchCallIds?.Contains(result.ToolUseId) != true
                    && (sameExactCall || MatchesWithoutSizingKeys(currentRawInput, call.Input, out _, out _)))
                {
                    priorRedirects++;
                }
                continue;
            }

            if (!IsPureReadOnlyHistoryTool(call.Name, toolId, readOnlyToolIds))
            {
                successes = 0;
                priorRedirects = 0;
                continue;
            }

            if (sameTool && !IsFailureResult(result.IsError, result.Content)
                && (sameExactCall || IsRedundantReadOnlyVariant(currentRawInput, call.Input, result.Content)))
            {
                successes++;
            }
        }
        return successes;
    }

    private static bool IsRedundantReadOnlyVariant(JsonNode? currentRawInput, JsonNode? priorRawInput, string priorResultContent)
    {
        if (!MatchesWithoutSizingKeys(currentRawInput, priorRawInput, out var currentObj, out var priorObj))
            return false;

        return IsCompleteReadOnlyResult(priorResultContent)
               || AllCurrentSizingLessOrEqualPrior(currentObj!, priorObj!);
    }

    private static bool MatchesWithoutSizingKeys(
        JsonNode? currentRawInput,
        JsonNode? priorRawInput,
        out JsonObject? currentObj,
        out JsonObject? priorObj)
    {
        currentObj = currentRawInput as JsonObject;
        priorObj = priorRawInput as JsonObject;
        if (currentObj is null || priorObj is null)
            return false;

        var hasSizingKey = false;
        foreach (var kv in currentObj)
        {
            if (ResponseSizingKeys.Contains(kv.Key))
            {
                hasSizingKey = true;
                break;
            }
        }
        if (!hasSizingKey)
        {
            foreach (var kv in priorObj)
            {
                if (ResponseSizingKeys.Contains(kv.Key))
                {
                    hasSizingKey = true;
                    break;
                }
            }
        }

        if (!hasSizingKey)
            return false;

        return NormalizeWithoutSizingKeys(currentObj) == NormalizeWithoutSizingKeys(priorObj);
    }

    private static string NormalizeWithoutSizingKeys(JsonObject obj)
    {
        var stripped = new JsonObject();
        foreach (var kv in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (kv.Value is null || ResponseSizingKeys.Contains(kv.Key)) continue;
            stripped[kv.Key] = JsonNode.Parse(Normalize(kv.Value));
        }
        return stripped.ToJsonString(Canonical);
    }

    private static bool IsCompleteReadOnlyResult(string content)
    {
        if (string.IsNullOrWhiteSpace(content) || !content.AsSpan().TrimStart().StartsWith("{"))
            return false;

        try
        {
            if (JsonNode.Parse(content) is not JsonObject obj)
                return false;

            foreach (var kv in obj)
            {
                if (ContinuationCursorKeys.Contains(kv.Key))
                {
                    if (kv.Value is null) continue;
                    if (kv.Value is JsonValue scalar && scalar.TryGetValue<string>(out var str) && string.IsNullOrWhiteSpace(str))
                        continue;
                    return false;
                }

                if (kv.Key.Equals("hasMore", StringComparison.OrdinalIgnoreCase)
                    && kv.Value is JsonValue hasMoreVal
                    && hasMoreVal.TryGetValue<bool>(out var hasMore)
                    && hasMore)
                {
                    return false;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool AllCurrentSizingLessOrEqualPrior(JsonObject currentObj, JsonObject priorObj)
    {
        var checkedAny = false;
        foreach (var kv in currentObj)
        {
            if (!ResponseSizingKeys.Contains(kv.Key) || kv.Value is null)
                continue;

            if (!TryGetNumericSizing(kv.Value, out var currentSize))
                return false;

            JsonNode? priorVal = null;
            foreach (var pkv in priorObj)
            {
                if (pkv.Key.Equals(kv.Key, StringComparison.OrdinalIgnoreCase))
                {
                    priorVal = pkv.Value;
                    break;
                }
            }

            if (priorVal is null || !TryGetNumericSizing(priorVal, out var priorSize) || currentSize > priorSize)
                return false;

            checkedAny = true;
        }

        return checkedAny;
    }

    private static bool TryGetNumericSizing(JsonNode node, out double value)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<double>(out value)) return true;
            if (jv.TryGetValue<long>(out var l)) { value = l; return true; }
            if (jv.TryGetValue<int>(out var i)) { value = i; return true; }
        }
        value = 0;
        return false;
    }

    private static int CountEmptySuccesses(IReadOnlyList<ChatMessage> transcript, string toolId, string inputJson)
    {
        var calls = new Dictionary<string, ToolUsePart>(StringComparer.Ordinal);
        var count = 0;
        foreach (var message in CurrentTurn(transcript))
        foreach (var part in message.Parts)
        {
            if (part is ToolUsePart use) calls[use.Id] = use;
            if (part is not ToolResultPart result || !calls.TryGetValue(result.ToolUseId, out var call) || IsGuardRedirect(result.Content)) continue;
            var emptySuccess = false;
            if (!result.IsError && call.Name.Equals(toolId, StringComparison.OrdinalIgnoreCase) && Normalize(call.Input) == inputJson)
            {
                try
                {
                    if (JsonNode.Parse(result.Content) is JsonObject obj)
                    {
                        var fields = obj.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                        emptySuccess = fields.TryGetValue("exitCode", out var code) && code is JsonValue value && value.TryGetValue<int>(out var exit) && exit == 0
                            && fields.TryGetValue("stdout", out var stdout) && stdout is JsonValue output && output.TryGetValue<string>(out var text) && string.IsNullOrWhiteSpace(text)
                            && fields.TryGetValue("stderr", out var stderr) && stderr is JsonValue error && error.TryGetValue<string>(out var diagnostic) && string.IsNullOrWhiteSpace(diagnostic);
                    }
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException) { }
            }
            count = emptySuccess ? count + 1 : 0;
        }
        return count;
    }

    public static int CountIdenticalFailures(IReadOnlyList<ChatMessage> transcript, string toolId, string inputJson)
    {
        transcript = CurrentTurn(transcript);
        var calls = new Dictionary<string, ToolUsePart>(StringComparer.Ordinal);
        var failures = 0;
        foreach (var message in transcript)
        foreach (var part in message.Parts)
        {
            if (part is ToolUsePart use) calls[use.Id] = use;
            if (part is not ToolResultPart result || !calls.TryGetValue(result.ToolUseId, out var call)) continue;
            if (IsGuardRedirect(result.Content)) continue;
            if (!result.IsError && !LooksLikeError(result.Content)) { failures = 0; continue; }
            if (call.Name.Equals(toolId, StringComparison.OrdinalIgnoreCase) && Normalize(call.Input) == inputJson) failures++;
        }
        return failures;
    }

    public static int CountRepeatedError(IReadOnlyList<ChatMessage> transcript, string toolId)
    {
        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        string? previous = null;
        var count = 0;
        foreach (var message in CurrentTurn(transcript))
        foreach (var part in message.Parts)
        {
            if (part is ToolUsePart use) calls[use.Id] = use.Name;
            if (part is not ToolResultPart result || !calls.TryGetValue(result.ToolUseId, out var tool)) continue;
            if (IsGuardRedirect(result.Content)) continue;
            var failed = result.IsError || LooksLikeError(result.Content);
            if (!failed) { count = 0; previous = null; continue; }
            if (!tool.Equals(toolId, StringComparison.OrdinalIgnoreCase)) continue;
            var error = FailureIdentity(result.Content);
            count = error == previous ? count + 1 : 1;
            previous = error;
        }
        return count;
    }

    private static string FailureIdentity(string content)
    {
        try
        {
            if (JsonNode.Parse(content) is JsonObject obj)
                foreach (var (key, value) in obj)
                    if (key.Equals("error", StringComparison.OrdinalIgnoreCase) && value is JsonValue scalar
                        && scalar.TryGetValue<string>(out var error) && !string.IsNullOrWhiteSpace(error)) return error.Trim();
        }
        catch (JsonException) { }
        return content.Trim();
    }

    private static IReadOnlyList<ChatMessage> CurrentTurn(IReadOnlyList<ChatMessage> transcript)
    {
        for (var i = transcript.Count - 1; i >= 0; i--)
            if (transcript[i].Role == ChatRole.User
                && transcript[i].Parts.OfType<TextPart>().Any(p => !string.IsNullOrWhiteSpace(p.Text) && !EngineAuthoredNotice.IsEngineAuthored(p.Text)))
                return transcript.Skip(i).ToArray();
        return transcript;
    }

    private static bool LooksLikeError(string content)
    {
        if (string.IsNullOrEmpty(content)) return false;
        try
        {
            if (JsonNode.Parse(content) is not JsonObject obj) return false;
            foreach (var (key, value) in obj)
            {
                if (value is not JsonValue scalar) continue;
                if ((key.Equals("succeeded", StringComparison.OrdinalIgnoreCase) || key.Equals("success", StringComparison.OrdinalIgnoreCase)
                     || key.Equals("ok", StringComparison.OrdinalIgnoreCase)) && scalar.TryGetValue<bool>(out var ok) && !ok) return true;
                if (key.Equals("exitCode", StringComparison.OrdinalIgnoreCase) && scalar.TryGetValue<int>(out var code) && code != 0) return true;
                if (key.Equals("error", StringComparison.OrdinalIgnoreCase) && scalar.TryGetValue<string>(out var error) && !string.IsNullOrWhiteSpace(error)) return true;
            }
        }
        catch (JsonException) { }
        return false;
    }

    internal static string Normalize(JsonNode? node)
    {
        if (node is null) return "null";
        if (node is JsonObject obj)
        {
            var sorted = new JsonObject();
            foreach (var kv in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (kv.Value is null) continue;
                sorted[kv.Key] = JsonNode.Parse(Normalize(kv.Value));
            }
            return sorted.ToJsonString(Canonical);
        }
        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr) copy.Add(item is null ? null : JsonNode.Parse(Normalize(item)));
            return copy.ToJsonString(Canonical);
        }
        return node.ToJsonString(Canonical);
    }
}
