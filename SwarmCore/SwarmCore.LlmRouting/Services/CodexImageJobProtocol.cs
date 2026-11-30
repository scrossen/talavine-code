using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SwarmCore.LlmRouting.Services;

/// <summary>One generation-only native turn; no environment or host tool can be selected by the model.</summary>
public static class CodexImageJobProtocol
{
    public static JsonObject Initialize() => new()
    {
        ["clientInfo"] = new JsonObject { ["name"] = "talavine_image_job", ["version"] = "1.0" },
        // Only the pinned account identity and no-environment fields are used from this reviewed surface.
        ["capabilities"] = new JsonObject { ["experimentalApi"] = true }
    };

    public static JsonObject StartThread(string ownedDirectory, string nativeModel)
    {
        RequireModel(nativeModel);
        if (!Path.IsPathFullyQualified(ownedDirectory)) throw new ArgumentException("An owned absolute job directory is required.");
        return new()
        {
            ["model"] = nativeModel, ["modelProvider"] = "openai", ["allowProviderModelFallback"] = false,
            ["cwd"] = Path.GetFullPath(ownedDirectory), ["approvalPolicy"] = "never", ["sandbox"] = "read-only",
            ["ephemeral"] = false, ["environments"] = new JsonArray(), ["selectedCapabilityRoots"] = new JsonArray(),
            ["runtimeWorkspaceRoots"] = new JsonArray(), ["dynamicTools"] = new JsonArray(),
            ["developerInstructions"] = "This is one image-generation job. Generate one original image from the user's prompt, then finish. "
                + "No local reference images or edits, files, shell, apps, plugins, MCP, browser, permission requests, other agents or other tasks are admitted. "
                + "Use only the native image-generation tool. Do not repeat generation after an error or unavailable result. "
                + "Do not create reports or code. The host will validate the exact original pixels."
        };
    }

    public static JsonObject StartTurn(string threadId, string nativeModel, string prompt)
    {
        RequireId(threadId); RequireModel(nativeModel);
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 32_000) throw new ArgumentException("A bounded image prompt is required.");
        return new()
        {
            ["threadId"] = threadId, ["model"] = nativeModel, ["approvalPolicy"] = "never",
            ["clientUserMessageId"] = ClientInputId(threadId),
            ["environments"] = new JsonArray(),
            ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt })
        };
    }

    public static void RequireThread(JsonElement response, string ownedDirectory, string nativeModel)
    {
        RequireModel(nativeModel);
        if (response.GetProperty("model").GetString() != nativeModel || response.GetProperty("modelProvider").GetString() != "openai"
            || response.GetProperty("approvalPolicy").GetString() != "never"
            || response.GetProperty("sandbox").GetProperty("type").GetString() != "readOnly"
            || response.GetProperty("sandbox").TryGetProperty("networkAccess", out var network) && network.ValueKind != JsonValueKind.False
            || response.TryGetProperty("instructionSources", out var instructions) && instructions.GetArrayLength() != 0
            || !Path.GetFullPath(response.GetProperty("cwd").GetString()!).Equals(Path.GetFullPath(ownedDirectory),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The image thread did not retain its exact admitted route and directory.");
        RequireId(response.GetProperty("thread").GetProperty("id").GetString()!);
    }

    public static void RequireId(string value)
    {
        if (value is not { Length: > 0 and <= 160 } || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new InvalidDataException("The native image identity is invalid.");
    }

    public static string ClientInputId(string threadId) { RequireId(threadId); return "talavine-image-" + threadId; }

    private static void RequireModel(string value)
    {
        if (value is not { Length: > 0 and <= 160 } || value is "default" or "auto"
            || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Keep the exact selected native model for this image job.");
    }
}

/// <summary>Metadata from one exact typed item. Bytes are read only through the host's owned-file adapter.</summary>
public sealed record CodexImageJobOutput(string ThreadId, string TurnId, string ItemId,
    [property: JsonIgnore] string? SavedPath, [property: JsonIgnore] string? InlineBase64)
{
    public override string ToString() => $"Image output {ThreadId}/{TurnId}/{ItemId}";
}

public sealed class CodexImageJobObservation(string threadId, string turnId, int maximumAcceptedOutputs = 1, string? expectedPrompt = null)
{
    private readonly Dictionary<string, CodexImageJobOutput> _images = new(StringComparer.Ordinal);
    private readonly HashSet<string> _startedImages = new(StringComparer.Ordinal);
    private bool _terminal;
    private bool _faulted;
    private bool _historyVerified;
    private string? _userEchoId;
    private bool _userEchoCompleted;

    public void Observe(JsonElement frame)
    {
        if (_faulted) throw new InvalidDataException("The image job needs inspection after an earlier protocol failure.");
        try { ObserveCore(frame); }
        catch { _faulted = true; throw; }
    }

    private void ObserveCore(JsonElement frame)
    {
        CodexImageJobProtocol.RequireId(threadId); CodexImageJobProtocol.RequireId(turnId);
        if (maximumAcceptedOutputs is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(maximumAcceptedOutputs));
        if (!frame.TryGetProperty("method", out var method)) return; // RPC replies are owned by the duplex exchange.
        if (frame.TryGetProperty("id", out _)) throw new UnauthorizedAccessException("The image job requested an unapproved interactive action.");
        var name = method.GetString();
        if (name == "error") throw new InvalidDataException("The native image job reported a protocol error.");
        if (name == "thread/started")
        {
            if (_terminal || frame.GetProperty("params").GetProperty("thread").GetProperty("id").GetString() != threadId)
                throw new UnauthorizedAccessException("An unadmitted thread was observed during the image job.");
            return;
        }
        if (name == "turn/started")
        {
            var started = frame.GetProperty("params");
            if (_terminal || started.GetProperty("threadId").GetString() != threadId
                || started.GetProperty("turn").GetProperty("id").GetString() != turnId)
                throw new UnauthorizedAccessException("An unadmitted turn was observed during the image job.");
            return;
        }
        if (name is not ("item/started" or "item/completed" or "turn/completed")
            && name is not ("thread/status/changed" or "thread/readState/changed" or "thread/tokenUsage/updated"
                or "item/agentMessage/delta" or "item/plan/delta" or "item/reasoning/summaryTextDelta"
                or "item/reasoning/summaryPartAdded" or "item/reasoning/textDelta" or "turn/plan/updated"
                or "turn/moderationMetadata" or "model/verification" or "model/safetyBuffering/updated"
                or "account/updated" or "account/rateLimits/updated" or "account/gatewayOAuth/changed"
                or "warning" or "guardianWarning" or "deprecationNotice" or "configWarning"
                or "modelProvider/authRecoveryStarted" or "modelProvider/authRecoveryCompleted"))
            throw new UnauthorizedAccessException("The image job observed an unsupported native operation.");
        if (name is not ("item/started" or "item/completed" or "turn/completed")) return;
        if (_terminal) throw new InvalidDataException("Native work continued after its terminal image proof.");
        var p = frame.GetProperty("params");
        if (p.GetProperty("threadId").GetString() != threadId) throw new UnauthorizedAccessException("A different thread supplied image evidence.");
        if (name == "turn/completed")
        {
            var turn = p.GetProperty("turn");
            if (turn.GetProperty("id").GetString() != turnId || turn.GetProperty("status").GetString() != "completed"
                || turn.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                throw new InvalidDataException("The image turn did not complete.");
            // Native 0.164 deliberately emits only Summary/NotLoaded here. A separate
            // read-only thread/read below must prove its complete persisted turn.
            if (!turn.TryGetProperty("itemsView", out var view) || view.GetString() == "full") ValidateFullItems(turn, expectedPrompt);
            else
            {
                if (view.GetString() is not ("summary" or "notLoaded")) throw new InvalidDataException("Unknown native history shape.");
                foreach (var item in turn.GetProperty("items").EnumerateArray()) RequirePassive(item);
            }
            _terminal = true; return;
        }
        if (p.GetProperty("turnId").GetString() != turnId) throw new UnauthorizedAccessException("A different turn supplied image evidence.");
        var observed = p.GetProperty("item");
        if (observed.GetProperty("type").GetString() == "userMessage")
        {
            if (expectedPrompt is null) throw new UnauthorizedAccessException("An unbound user instruction was observed.");
            RequireOriginalInput(observed, expectedPrompt);
            var echoId = observed.GetProperty("id").GetString()!; CodexImageJobProtocol.RequireId(echoId);
            if (name == "item/started")
            {
                if (_userEchoId is not null) throw new InvalidDataException("Another user instruction started in the image job.");
                _userEchoId = echoId;
            }
            else if (_userEchoCompleted || _userEchoId != echoId)
                throw new InvalidDataException("The user instruction echo has no exact unique start.");
            else _userEchoCompleted = true;
            return;
        }
        if (observed.GetProperty("type").GetString() != "imageGeneration") { RequirePassive(observed); return; }
        var id = observed.GetProperty("id").GetString()!; CodexImageJobProtocol.RequireId(id);
        if (name == "item/started")
        {
            if (!_startedImages.Add(id) || _startedImages.Count > maximumAcceptedOutputs)
                throw new InvalidDataException("The image job exceeded its accepted-output contract.");
        }
        else if (!_startedImages.Contains(id) || !_images.TryAdd(id, ReadImage(observed)))
            throw new InvalidDataException("The native image completion has no unique admitted start.");
    }

    public IReadOnlyList<CodexImageJobOutput> RequireCompleted()
        => _terminal && _historyVerified && !_faulted ? _images.Values.ToArray() : throw new InvalidDataException("The image job has no complete terminal and persisted-history proof.");

    public void VerifyCompletedHistory(JsonElement response, string expectedPrompt)
    {
        if (_faulted || !_terminal || _historyVerified) throw new InvalidDataException("This job has no unverified terminal history.");
        try
        {
            var thread = response.GetProperty("thread");
            var turns = thread.GetProperty("turns");
            if (thread.GetProperty("id").GetString() != threadId || turns.GetArrayLength() != 1)
                throw new UnauthorizedAccessException("The persisted image thread is not this exact one-turn job.");
            var turn = turns[0];
            if (turn.GetProperty("id").GetString() != turnId || turn.GetProperty("status").GetString() != "completed"
                || turn.TryGetProperty("itemsView", out var view) && view.GetString() != "full"
                || turn.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                throw new InvalidDataException("The exact image turn has no full completed persisted history.");
            ValidateFullItems(turn, expectedPrompt); _historyVerified = true;
        }
        catch { _faulted = true; throw; }
    }

    private void ValidateFullItems(JsonElement turn, string? expectedPrompt)
    {
        var finalIds = new HashSet<string>(StringComparer.Ordinal); var userMessages = 0;
        foreach (var item in turn.GetProperty("items").EnumerateArray())
            if (item.GetProperty("type").GetString() == "imageGeneration")
            {
                var final = ReadImage(item);
                if (!finalIds.Add(final.ItemId) || !_images.TryGetValue(final.ItemId, out var previous) || final != previous)
                    throw new InvalidDataException("Persisted image evidence differs from the exact completed item.");
            }
            else if (item.GetProperty("type").GetString() == "userMessage" && expectedPrompt is not null)
            {
                RequireOriginalInput(item, expectedPrompt);
                // Persisted history deliberately regenerates item.id; clientId is the
                // supported host identity that survives both stream and projection.
                if (++userMessages != 1 || _userEchoId is not null && !_userEchoCompleted)
                    throw new InvalidDataException("The persisted image job has different or additional instructions.");
            }
            else RequirePassive(item);
        if (finalIds.Count == 0 || !finalIds.SetEquals(_images.Keys) || !_startedImages.SetEquals(finalIds)
            || expectedPrompt is not null && userMessages != 1)
            throw new InvalidDataException("The image job has an incomplete native item history.");
    }

    private void RequireOriginalInput(JsonElement item, string prompt)
    {
        var content = item.GetProperty("content");
        if (!item.TryGetProperty("clientId", out var client) || client.GetString() != CodexImageJobProtocol.ClientInputId(threadId)
            || content.GetArrayLength() != 1 || content[0].GetProperty("type").GetString() != "text"
            || content[0].GetProperty("text").GetString() != prompt)
            throw new InvalidDataException("The native input differs from this image job's exact original prompt.");
    }

    private CodexImageJobOutput ReadImage(JsonElement item)
    {
        if (item.GetProperty("status").GetString() != "completed"
            || item.TryGetProperty("failure", out var failure) && failure.ValueKind != JsonValueKind.Null
            || item.TryGetProperty("inputImages", out var inputs) && inputs.ValueKind != JsonValueKind.Null && inputs.GetArrayLength() != 0)
            throw new InvalidDataException("The image did not complete as original generation without local references.");
        var id = item.GetProperty("id").GetString()!; CodexImageJobProtocol.RequireId(id);
        var path = item.TryGetProperty("savedPath", out var saved) && saved.ValueKind == JsonValueKind.String ? saved.GetString() : null;
        var inline = item.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String ? result.GetString() : null;
        if (path is { Length: > 32_767 } || inline is { Length: > 16_777_216 }
            || string.IsNullOrWhiteSpace(path) && string.IsNullOrEmpty(inline))
            throw new InvalidDataException("The image has no bounded supported original-byte reference.");
        return new(threadId, turnId, id, path, inline);
    }

    private static void RequirePassive(JsonElement item)
    {
        if (item.GetProperty("type").GetString() is not ("agentMessage" or "reasoning" or "plan"))
            throw new UnauthorizedAccessException("The image job attempted another kind of work.");
    }
}
