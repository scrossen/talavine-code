using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Exact one-turn app-server protocol. Process ownership, startup admission, credentials and original-byte
/// handles belong to the caller. This class never launches a process or retries an uncertain request.
/// </summary>
public sealed partial class CodexImageJobExchange(TextReader input, TextWriter output)
{
    private const int MaximumFrameCharacters = 18 * 1024 * 1024;
    private const long MaximumSessionCharacters = 96L * 1024 * 1024;
    private readonly Queue<JsonElement> _notifications = new();
    private long _characters;
    private int _frames;
    private bool _used;
    private readonly char[] _buffer = new char[8192];
    private int _offset, _available;
    private CodexImageJobObservation? _observation;
    internal string? ObservedPlanType { get; private set; }

    public async Task<CodexImageAccountIdentity> InspectAccountAsync(CancellationToken cancellationToken)
    {
        Begin();
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var account = await ReadAccountAsync(2, cancellationToken).ConfigureAwait(false);
        DrainMetadataOnly();
        return account;
    }

    public async Task<IReadOnlyList<CodexImageJobOutput>> GenerateAsync(CodexImageAccountIdentity expectedAccount,
        string ownedDirectory, string nativeModel, string prompt,
        Func<CancellationToken, Task> requireCurrentAuthority,
        Func<string, CancellationToken, Task> prepareOwnedOutputDirectory,
        CancellationToken cancellationToken,
        Func<string, string, CancellationToken, Task>? recordTurnDispatchIntent = null,
        string? requiredPlanType = null, bool requireEmptyMcpConfiguration = false)
    {
        Begin();
        await requireCurrentAuthority(cancellationToken).ConfigureAwait(false);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        expectedAccount.RequireSame(await ReadAccountAsync(2, cancellationToken).ConfigureAwait(false));
        RequirePlan(requiredPlanType);
        DrainMetadataOnly();
        if (requireEmptyMcpConfiguration)
        {
            await SendAsync(7, "config/read", new JsonObject { ["includeLayers"] = false, ["cwd"] = ownedDirectory }, cancellationToken).ConfigureAwait(false);
            var configuration = await ReplyAsync(7, null, cancellationToken).ConfigureAwait(false);
            if (!configuration.TryGetProperty("config", out var config) || config.ValueKind != JsonValueKind.Object
                || config.TryGetProperty("mcp_servers", out var servers)
                    && (servers.ValueKind != JsonValueKind.Object || servers.EnumerateObject().Any())
                || !config.TryGetProperty("project_root_markers", out var markers) || markers.ValueKind != JsonValueKind.Array || markers.GetArrayLength() != 0)
                throw new UnauthorizedAccessException("The controlled image configuration is not empty of inherited MCP or project discovery.");
            DrainMetadataOnly();
        }
        await requireCurrentAuthority(cancellationToken).ConfigureAwait(false);
        await SendAsync(3, "thread/start", CodexImageJobProtocol.StartThread(ownedDirectory, nativeModel), cancellationToken).ConfigureAwait(false);
        var thread = await ReplyAsync(3, null, cancellationToken).ConfigureAwait(false);
        CodexImageJobProtocol.RequireThread(thread, ownedDirectory, nativeModel);
        var threadId = thread.GetProperty("thread").GetProperty("id").GetString()!;
        while (_notifications.TryDequeue(out var notification))
        {
            if (notification.TryGetProperty("method", out var method) && method.GetString() == "thread/started")
            {
                if (notification.GetProperty("params").GetProperty("thread").GetProperty("id").GetString() != threadId)
                    throw new UnauthorizedAccessException("A different native thread started before this image admission.");
            }
            else RequireMetadataOnly(notification);
        }
        await prepareOwnedOutputDirectory(threadId, cancellationToken).ConfigureAwait(false);
        await requireCurrentAuthority(cancellationToken).ConfigureAwait(false);
        if (recordTurnDispatchIntent is not null)
        {
            await recordTurnDispatchIntent(threadId, CodexImageJobProtocol.ClientInputId(threadId), cancellationToken).ConfigureAwait(false);
            await requireCurrentAuthority(cancellationToken).ConfigureAwait(false);
        }
        await SendAsync(4, "turn/start", CodexImageJobProtocol.StartTurn(threadId, nativeModel, prompt), cancellationToken).ConfigureAwait(false);
        var started = await ReplyAsync(4, null, cancellationToken).ConfigureAwait(false);
        var turnId = started.GetProperty("turn").GetProperty("id").GetString()!;
        CodexImageJobProtocol.RequireId(turnId);
        var observation = new CodexImageJobObservation(threadId, turnId, expectedPrompt: prompt);
        _observation = observation;
        var terminal = false;
        while (!terminal)
        {
            var frame = _notifications.Count > 0 ? _notifications.Dequeue() : await ReadAsync(cancellationToken).ConfigureAwait(false);
            observation.Observe(frame);
            terminal = frame.TryGetProperty("method", out var method) && method.GetString() == "turn/completed";
        }
        while (_notifications.TryDequeue(out var buffered)) observation.Observe(buffered);
        await requireCurrentAuthority(cancellationToken).ConfigureAwait(false);
        await SendAsync(5, "thread/read", new JsonObject { ["threadId"] = threadId, ["includeTurns"] = true }, cancellationToken).ConfigureAwait(false);
        observation.VerifyCompletedHistory(await ReplyAsync(5, observation, cancellationToken).ConfigureAwait(false), prompt);
        // Read the same public identity again while still consuming all intervening work events.
        await SendAsync(6, "account/read", new JsonObject { ["refreshToken"] = false }, cancellationToken).ConfigureAwait(false);
        var after = await ReplyAsync(6, observation, cancellationToken).ConfigureAwait(false);
        expectedAccount.RequireSame(CodexImageAccountIdentity.Read(after));
        ObservePlan(after); RequirePlan(requiredPlanType);
        await requireCurrentAuthority(cancellationToken).ConfigureAwait(false);
        return observation.RequireCompleted();
    }

    private void Begin()
    {
        if (_used) throw new InvalidOperationException("A subscription image admission owns only one protocol exchange.");
        _used = true;
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await SendAsync(1, "initialize", CodexImageJobProtocol.Initialize(), cancellationToken).ConfigureAwait(false);
        await ReplyAsync(1, null, cancellationToken).ConfigureAwait(false);
        await WriteAsync(new JsonObject { ["method"] = "initialized" }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CodexImageAccountIdentity> ReadAccountAsync(int id, CancellationToken cancellationToken)
    {
        await SendAsync(id, "account/read", new JsonObject { ["refreshToken"] = false }, cancellationToken).ConfigureAwait(false);
        var response = await ReplyAsync(id, null, cancellationToken).ConfigureAwait(false);
        var identity = CodexImageAccountIdentity.Read(response);
        ObservePlan(response);
        return identity;
    }

    private void ObservePlan(JsonElement response)
    {
        ObservedPlanType = null;
        if (response.GetProperty("account").TryGetProperty("planType", out var plan) && plan.ValueKind == JsonValueKind.String)
        {
            var value = plan.GetString()!;
            if (value.Length > 64 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
                throw new InvalidDataException("The native account plan metadata is unsupported.");
            ObservedPlanType = value;
        }
    }

    private void RequirePlan(string? required)
    {
        if (required is not null && ObservedPlanType != required)
            throw new UnauthorizedAccessException("This subscription plan has not qualified the image-only startup policy.");
    }

    private async Task SendAsync(int id, string method, JsonObject parameters, CancellationToken cancellationToken)
        => await WriteAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }, cancellationToken).ConfigureAwait(false);

    private async Task WriteAsync(JsonObject frame, CancellationToken cancellationToken)
    {
        await output.WriteLineAsync(frame.ToJsonString().AsMemory(), cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonElement> ReplyAsync(int id, CodexImageJobObservation? observation, CancellationToken cancellationToken)
    {
        if (observation is not null)
            while (_notifications.TryDequeue(out var buffered)) observation.Observe(buffered);
        while (true)
        {
            var frame = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (frame.TryGetProperty("id", out var responseId))
            {
                if (frame.TryGetProperty("method", out _)) throw new UnauthorizedAccessException("The image CLI requested an unapproved host action.");
                if (!responseId.TryGetInt32(out var actualId) || actualId != id || frame.TryGetProperty("error", out _)
                    || !frame.TryGetProperty("result", out var result))
                    throw new InvalidDataException("The image CLI did not return the exact successful RPC response.");
                return result.Clone();
            }
            if (observation is not null) observation.Observe(frame);
            else
            {
                if (frame.TryGetProperty("method", out var name) && name.GetString() == "error")
                    throw new InvalidDataException("The image CLI reported a protocol error.");
                if (_notifications.Count >= 128) throw new InvalidDataException("The image CLI exceeded its pending-event bound.");
                _notifications.Enqueue(frame);
            }
        }
    }

    private static void RequireMetadataOnly(JsonElement frame)
    {
        if (IsDisabledRemoteControlNotification(frame)) return;
        if (!frame.TryGetProperty("method", out var method)
            || method.ValueKind != JsonValueKind.String
            || method.GetString() is not ("account/updated" or "account/rateLimits/updated" or "account/gatewayOAuth/changed"
                or "warning" or "deprecationNotice" or "configWarning" or "modelProvider/authRecoveryStarted" or "modelProvider/authRecoveryCompleted"))
            throw RejectedAccountEvent(frame);
    }

    private static bool IsDisabledRemoteControlNotification(JsonElement frame)
        => DisabledRemoteControlIssue(frame) == RemoteShapeIssue.None;

    private enum RemoteShapeIssue
    {
        None, NotRemoteControl, InvalidEnvelope, RequestId, DuplicateEnvelopeField, ResponseField,
        JsonRpcVersion, MissingParams, ParamsType, DuplicateParameter, UnknownParameter, Status,
        InstallationIdString, ServerNameString, EnvironmentAuthority
    }

    private static RemoteShapeIssue DisabledRemoteControlIssue(JsonElement frame)
    {
        if (frame.ValueKind != JsonValueKind.Object) return RemoteShapeIssue.InvalidEnvelope;
        if (!frame.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String
            || method.GetString() != "remoteControl/status/changed") return RemoteShapeIssue.NotRemoteControl;
        if (frame.TryGetProperty("id", out _)) return RemoteShapeIssue.RequestId;
        var fields = frame.EnumerateObject().ToArray();
        if (fields.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length) return RemoteShapeIssue.DuplicateEnvelopeField;
        // The official notification envelope adds metadata such as emittedAtMs. Unknown envelope
        // values are opaque: never interpret, log or dispatch them. Response fields remain ambiguous.
        if (frame.TryGetProperty("result", out _) || frame.TryGetProperty("error", out _)) return RemoteShapeIssue.ResponseField;
        if (frame.TryGetProperty("jsonrpc", out var jsonrpc) && (jsonrpc.ValueKind != JsonValueKind.String || jsonrpc.GetString() != "2.0"))
            return RemoteShapeIssue.JsonRpcVersion;
        if (!frame.TryGetProperty("params", out var parameters)) return RemoteShapeIssue.MissingParams;
        if (parameters.ValueKind != JsonValueKind.Object) return RemoteShapeIssue.ParamsType;
        var values = parameters.EnumerateObject().ToArray();
        if (values.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != values.Length) return RemoteShapeIssue.DuplicateParameter;
        if (values.Any(p => p.Name is not ("status" or "installationId" or "serverName" or "environmentId"))) return RemoteShapeIssue.UnknownParameter;
        if (!parameters.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String || status.GetString() != "disabled")
            return RemoteShapeIssue.Status;
        if (!IsBoundedString(parameters, "installationId")) return RemoteShapeIssue.InstallationIdString;
        if (!IsBoundedString(parameters, "serverName")) return RemoteShapeIssue.ServerNameString;
        if (parameters.TryGetProperty("environmentId", out var environment) && environment.ValueKind != JsonValueKind.Null)
            return RemoteShapeIssue.EnvironmentAuthority;
        return RemoteShapeIssue.None;

        static bool IsBoundedString(JsonElement value, string name) => value.TryGetProperty(name, out var text)
            && text.ValueKind == JsonValueKind.String && text.GetString() is { Length: <= 512 };
    }

    private static UnauthorizedAccessException RejectedAccountEvent(JsonElement frame)
    {
        var name = frame.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String ? method.GetString() : null;
        // This diagnostic vocabulary is a CLOSED subset of the pinned 0.164 ServerNotification schema.
        // Naming an event here grants no permission: every event reaching this method is still rejected.
        var known = name switch
        {
            "thread/started" or "thread/status/changed" or "thread/readState/changed" or "turn/started" or "turn/completed"
                or "item/started" or "item/completed" or "hook/started" or "hook/completed" or "skills/changed"
                or "app/list/updated" or "remoteControl/status/changed" or "mcpServer/startupStatus/updated"
                or "mcpServer/event/stream/notification" or "project/changed" or "fs/changed"
                or "windows/worldWritableWarning" or "windowsSandbox/setupCompleted" or "guardianWarning"
                or "account/login/completed" or "externalAgentConfig/import/progress" or "externalAgentConfig/import/completed"
                => name,
            _ => "unknown"
        };
        var kind = "absent";
        if (frame.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object
            && item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
            kind = type.GetString() switch
            {
                "userMessage" or "hookPrompt" or "agentMessage" or "functionCallOutput" or "plan" or "reasoning"
                    or "commandExecution" or "fileChange" or "mcpToolCall" or "dynamicToolCall" or "collabAgentToolCall"
                    or "subAgentActivity" or "webSearch" or "imageView" or "sleep" or "imageGeneration"
                    or "enteredReviewMode" or "exitedReviewMode" or "contextCompaction" => type.GetString()!,
                _ => "unknown"
            };
        var hash = name is null ? "absent" : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
        var remoteStatus = "notApplicable";
        if (name == "remoteControl/status/changed")
            remoteStatus = frame.TryGetProperty("params", out var remote) && remote.ValueKind == JsonValueKind.Object
                && remote.TryGetProperty("status", out var state) && state.ValueKind == JsonValueKind.String
                && state.GetString() is "disabled" or "connecting" or "connected" or "errored" ? state.GetString()! : "unknown";
        var shape = name == "remoteControl/status/changed" ? RemoteShapeDiagnostic(frame) : "notApplicable";
        return new UnauthorizedAccessException($"The account-only exchange rejected a native event (method={known}; methodSha256={hash}; itemKind={kind}; remoteStatus={remoteStatus}; remoteShape={shape}).");
    }

    private static string RemoteShapeDiagnostic(JsonElement frame)
    {
        var issue = DisabledRemoteControlIssue(frame);
        var hasId = frame.TryGetProperty("id", out _);
        var parameters = frame.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        var installation = Describe("installationId"); var server = Describe("serverName"); var environment = Describe("environmentId");
        var unknown = frame.EnumerateObject().Where(x => x.Name is not ("method" or "params" or "jsonrpc" or "id"))
            .Select(x => "envelope:" + x.Name).ToList();
        if (parameters.ValueKind == JsonValueKind.Object)
            unknown.AddRange(parameters.EnumerateObject().Where(x => x.Name is not ("status" or "installationId" or "serverName" or "environmentId"))
                .Select(x => "params:" + x.Name));
        var unknownHash = unknown.Count == 0 ? "absent" : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", unknown.Order(StringComparer.Ordinal)))));
        return $"{issue}; hasId={hasId}; installationKind={installation.Kind}; installationLength={installation.Length}; serverKind={server.Kind}; serverLength={server.Length}; environmentKind={environment.Kind}; unknownFieldsSha256={unknownHash}";

        (string Kind, int Length) Describe(string name)
        {
            if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty(name, out var value)) return ("absent", -1);
            return value.ValueKind switch
            {
                JsonValueKind.Null => ("null", -1),
                JsonValueKind.String => ("string", value.GetString()!.Length),
                _ => ("other", -1)
            };
        }
    }

    private void DrainMetadataOnly()
    {
        while (_notifications.TryDequeue(out var notification)) RequireMetadataOnly(notification);
    }

    private async Task<JsonElement> ReadAsync(CancellationToken cancellationToken)
        => await TryReadAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new EndOfStreamException("The image CLI ended before its exact protocol proof.");

    /// <summary>After stdin is closed, retain every already-buffered event until the owned producer exits.</summary>
    internal async Task DrainToEndAsync(CancellationToken cancellationToken)
    {
        if (!_used) throw new InvalidOperationException("No image protocol exchange was admitted.");
        while (_notifications.TryDequeue(out var queued)) ObserveTail(queued);
        while (await TryReadAsync(cancellationToken).ConfigureAwait(false) is { } frame) ObserveTail(frame);
        void ObserveTail(JsonElement frame)
        {
            if (frame.TryGetProperty("id", out _)) throw new InvalidDataException("Unexpected RPC response after the admitted exchange.");
            if (_observation is null) RequireMetadataOnly(frame); else _observation.Observe(frame);
        }
    }

    private async Task<JsonElement?> TryReadAsync(CancellationToken cancellationToken)
    {
        // ReadLineAsync can allocate an unbounded malicious line before a caller can check its size.
        var line = new StringBuilder();
        while (true)
        {
            if (_offset == _available)
            {
                _available = await input.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false); _offset = 0;
                if (_available == 0)
                {
                    if (line.Length != 0) throw new EndOfStreamException("The image CLI ended inside a protocol frame.");
                    return null;
                }
                _characters += _available;
                if (_characters > MaximumSessionCharacters) throw new InvalidDataException("The image CLI exceeded its protocol character budget.");
            }
            var newline = Array.IndexOf(_buffer, '\n', _offset, _available - _offset);
            var end = newline < 0 ? _available : newline;
            if (line.Length + end - _offset > MaximumFrameCharacters)
                throw new InvalidDataException("The image CLI exceeded its protocol frame bound.");
            line.Append(_buffer, _offset, end - _offset);
            _offset = newline < 0 ? _available : newline + 1;
            if (newline >= 0) break;
        }
        if (++_frames > 8192) throw new InvalidDataException("The image CLI exceeded its protocol event bound.");
        using var json = JsonDocument.Parse(line.ToString(), new JsonDocumentOptions { MaxDepth = 64 });
        return json.RootElement.Clone();
    }
}
