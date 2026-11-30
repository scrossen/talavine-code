using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SwarmCore.Coding.Ide;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.AppControl;

namespace SwarmCore.Coding.TaskControl;

public sealed record TaskControlBinding(string ProfileId, string TaskId, string Checkout, string BindingId, Guid OwnerGeneration);
public sealed record TaskControlCommand(int Version, string Operation, TaskControlBinding Binding, string? ExpectedRunId,
    long ExpectedRevision, Guid OperationId, string? ExpectedLastRunId, string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpectedSettingsStamp = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TaskControlValue? Value = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TaskEditorContextRef? EditorContext = null);
public sealed record TaskControlValue(bool? Enabled = null, string? ProposalId = null, string? InputId = null,
    string? Choice = null, string? Text = null, string[]? Selected = null, string? Lane = null, string? Provider = null, string? Model = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BudgetRoot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? BudgetRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? LimitUsd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ChargeId = null);
public sealed record TaskEditorContextRef(string Token, string DocumentId, int DocumentVersion, string ContentSha256);
public sealed record TaskControlPlanEntry(string Text, string Status);
public sealed record TaskControlProposal(string Id, string Text, bool Truncated);
public sealed record TaskControlInput(string Id, string Kind, string Title, IReadOnlyList<string> Permissions,
    IReadOnlyList<string> Options, bool AllowMultiple, bool AllowFreeText, bool CanApprove = true, bool Truncated = false, string? Reason = null);
public sealed record TaskControlOption(string Lane, string Provider, string Model, string Label, bool IsNative, bool LocalQualified, bool CanStart, bool CanSwitch);
public sealed record TaskControlSwitch(string RequestId, string TurnId, string LaneName, string Provider, string Model, string Status, string? Reason);
public sealed record TaskControlReceipt(Guid OperationId, long Revision, string Operation, string State, string? RunId, string Detail);
public sealed record TaskControlEntry(string Id, string Kind, string Text, bool Truncated);
public sealed record TaskControlRoute(string? Provider, string? Model);
public sealed record TaskEditorEditResult(string RunId, string State, string Detail, string? Replacement = null,
    TaskControlRoute? Starting = null, TaskControlRoute? Selected = null, TaskControlRoute? Reported = null, bool UsedFallback = false);
public sealed record TaskControlStatus(TaskControlBinding Binding, long Revision, string? RunId, string? LastRunId, string State, string? Hold,
    TaskControlRoute Starting, TaskControlRoute? Reported, string FallbackState, TaskControlRoute Fallback,
    bool LocalInferenceOnly, bool PlanMode, string PermissionMode, int NextCursor, bool HasMore,
    IReadOnlyList<TaskControlEntry> Entries, IReadOnlyList<TaskControlReceipt> Receipts)
{
    public IReadOnlyList<TaskControlPlanEntry> PlanEntries { get; init; } = [];
    public string? FallbackExplanation { get; init; }
    public string? BudgetError { get; init; }
    public SwarmCore.Abstractions.Budgets.TaskModelBudgetView? Budget { get; init; }
    public string OwnerKind { get; init; } = "headless";
    public string SettingsStamp { get; init; } = "";
    public int EntryCount { get; init; }
    public string? StartingLane { get; init; }
    public TaskControlRoute? Selected { get; init; }
    public bool ActiveLocalInferenceOnly { get; init; }
    public bool HandOffOnRefusal { get; init; }
    public TaskControlProposal? Proposal { get; init; }
    public IReadOnlyList<TaskControlInput> PendingInputs { get; init; } = [];
    public IReadOnlyList<TaskControlOption> Routes { get; init; } = [];
    public IReadOnlyList<TaskControlSwitch> Switches { get; init; } = [];
}

public interface ILocalTaskControl
{
    TaskControlBinding Binding { get; }
    string OwnerKind => "headless";
    Task<string> ReadTitleAsync(CancellationToken ct) => Task.FromResult(Binding.TaskId);
    TaskEditorSelections EditorSelections => throw new NotSupportedException();
    Task<TaskEditorEditResult> ReadEditorEditAsync(string runId, TaskEditorContextRef selection, CancellationToken ct) => throw new NotSupportedException();
    Task<TaskControlStatus> ReadAsync(int cursor, CancellationToken ct);
    Task<TaskControlReceipt> ApplyAsync(TaskControlCommand command, CancellationToken ct);
}

public sealed class TaskControlConflictException(string reason) : InvalidOperationException(reason);

/// <summary>One authenticated loopback endpoint per live task owner. The record has no authority to execute a task itself.</summary>
public sealed class LocalTaskControlServer(ILocalTaskControl owner, string discoveryDirectory, ILogger logger) : IAsyncDisposable
{
    public const int Version = 1;
    public const int EditorVersion = 2;
    private static readonly string[] Capabilities = ["status", "send", "stop", "budget.set", "budget.account", "plan.set", "plan.approve", "permission.respond", "question.answer", "route.setStarting", "route.switchActive", "context.open", "context.stage", "context.invalidate", "editorEdit.request", "editorEdit.result", "editorEdit.cancel"];
    public const int MaxPromptChars = 16_000;
    public const string Route = "/task/control";
    // Canonical network-order GUID bytes: 8-byte observed revision followed by an 8-byte random nonce.
    // A discarded ID can never gain fresh authority by replacing its expected revision.
    public static Guid NewOperationId(long revision)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(revision);
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteInt64BigEndian(bytes, revision);
        RandomNumberGenerator.Fill(bytes[8..]);
        return new Guid(bytes, bigEndian: true);
    }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false };
    private readonly LoopbackDiscoveryDirectory _discovery = new(discoveryDirectory);
    private LoopbackJsonEndpoint? _endpoint;
    public static string DiscoveryKey(string profileId, string taskId) => "task-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profileId + "\n" + taskId)))[..32].ToLowerInvariant();

    public async Task StartAsync()
    {
        if (_endpoint is not null) throw new InvalidOperationException("This task endpoint has already started.");
        var secret = LoopbackMcpServer.NewToken();
        var endpoint = new LoopbackJsonEndpoint(Route, secret, HandleAsync, logger, 128 * 1024);
        try
        {
            endpoint.Start();
            if (!_discovery.Publish(new(DiscoveryKey(owner.Binding.ProfileId, owner.Binding.TaskId), "Talavine Code task",
                endpoint.Url, secret, Environment.ProcessId, owner.Binding.ProfileId, "2", DateTimeOffset.UtcNow), requirePrivateAcl: true))
                throw new IOException("Another task endpoint is still published.");
            _endpoint = endpoint;
        }
        catch { await endpoint.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private async Task<LoopbackJsonResult> HandleAsync(JsonObject body, CancellationToken ct)
    {
        try
        {
            var version = body["version"]?.GetValue<int>();
            if (version is not (Version or EditorVersion)) return LoopbackJsonResult.Fail(426, "Update the task control client.");
            var operation = body["operation"]?.GetValue<string>();
            if (version == EditorVersion && operation == "hello")
            {
                var checkout = body["checkout"]?.GetValue<string>();
                if (body["profileId"]?.GetValue<string>() != owner.Binding.ProfileId || checkout is null || !Path.IsPathFullyQualified(checkout)
                    || body["taskId"]?.GetValue<string>() is { } taskId && taskId != owner.Binding.TaskId
                    || !string.Equals(PhysicalPathIdentity.Resolve(checkout), owner.Binding.Checkout, StringComparison.Ordinal))
                    return LoopbackJsonResult.Fail(409, "This owner serves a different checkout.");
                var title = await owner.ReadTitleAsync(ct).ConfigureAwait(false);
                var capabilities = new List<string>(Capabilities);
                if (owner is ILocalInlineCompletion) capabilities.Add("inlineCompletion.v1");
                if (owner is ILocalTaskDebugger) capabilities.Add("debugger.v1");
                return Reply(new { version, owner.Binding, title, owner.OwnerKind, capabilities });
            }
            if (version == EditorVersion && owner is ILocalTaskDebugger debug && operation is "debug.status" or "debug.begin" or "debug.event")
            {
                if (body["binding"]?.Deserialize<TaskControlBinding>(Json) is not { } binding || binding != owner.Binding)
                    return LoopbackJsonResult.Fail(409, "This task owner changed.");
                if (operation == "debug.status") return Reply(await debug.Debugger.StatusAsync(binding, ct).ConfigureAwait(false));
                if (operation == "debug.begin")
                {
                    if (!body.ContainsKey("epoch")) return LoopbackJsonResult.Fail(422, "Include the observed debugger epoch.");
                    return Reply(await debug.Debugger.BeginAsync(body.Deserialize<TaskDebugBegin>(Json)!, ct).ConfigureAwait(false));
                }
                return Reply(await debug.Debugger.ObserveAsync(body.Deserialize<TaskDebugEvent>(Json)!, ct).ConfigureAwait(false));
            }
            if (version == EditorVersion && owner is ILocalInlineCompletion inline && operation is "completion.open" or "completion.request" or "completion.cancel")
            {
                if (body["binding"]?.Deserialize<TaskControlBinding>(Json) != owner.Binding)
                    return LoopbackJsonResult.Fail(409, "This task owner changed.");
                if (operation == "completion.open")
                {
                    await owner.ReadTitleAsync(ct).ConfigureAwait(false);
                    return Reply(inline.Completions.Open());
                }
                if (operation == "completion.cancel")
                {
                    if (!Guid.TryParseExact(body["clientId"]?.GetValue<string>(), "D", out var client)
                        || body["throughSequence"]?.GetValue<int>() is not (> 0 and var through))
                        return LoopbackJsonResult.Fail(422, "Invalid cancellation watermark.");
                    inline.Completions.Cancel(client, through);
                    return Reply(new { ok = true });
                }
                var request = body.Deserialize<InlineRequest>(Json);
                if (request is null || !TaskInlineCompletions.Valid(request))
                    return LoopbackJsonResult.Fail(422, "Invalid completion request.");
                var reply = await inline.Completions.RunAsync(request, token => inline.GenerateAsync(request, token), ct).ConfigureAwait(false);
                return Reply(new { owner.Binding, request.ClientId, request.Sequence, request.RequestId, request.Document.DocumentId,
                    request.Document.Version, request.Document.ContentSha256, request.Document.Position,
                    reply.State, reply.InsertText, reply.Starting, reply.Route, reply.ReportedModel, reply.UsedFallback, reply.Reason, reply.CostBasis });
            }
            if (version == EditorVersion && operation is "context.open" or "context.stage" or "context.invalidate")
            {
                if (body["binding"]?.Deserialize<TaskControlBinding>(Json) != owner.Binding)
                    return LoopbackJsonResult.Fail(409, "This task owner changed.");
                if (operation == "context.open")
                {
                    await owner.ReadTitleAsync(ct).ConfigureAwait(false);
                    return Reply(owner.EditorSelections.Open());
                }
                if (body["contextClientId"]?.GetValue<string>() is not { } client || body["stageSequence"]?.GetValue<int>() is not > 0)
                    return LoopbackJsonResult.Fail(422, "Include the selection client and generation.");
                var sequence = body["stageSequence"]!.GetValue<int>();
                if (operation == "context.invalidate")
                {
                    owner.EditorSelections.Invalidate(client, sequence);
                    return Reply(new { ok = true });
                }
                owner.EditorSelections.Begin(client, sequence);
                await owner.ReadTitleAsync(ct).ConfigureAwait(false);
                if (!IdeCompanionServer.TryReadContext(body["document"] as JsonObject, owner.Binding.Checkout, out var document))
                    return LoopbackJsonResult.Fail(422, "Choose a valid selection inside the task checkout.");
                return Reply(owner.EditorSelections.Stage(client, sequence, document!));
            }
            if (version == EditorVersion && operation == "editorEdit.result")
            {
                if (body["binding"]?.Deserialize<TaskControlBinding>(Json) != owner.Binding)
                    return LoopbackJsonResult.Fail(409, "This task owner changed.");
                if (body["runId"]?.GetValue<string>() is not { } run || !Guid.TryParseExact(run, "N", out _)
                    || body["editorContext"]?.Deserialize<TaskEditorContextRef>(Json) is not { } selection)
                    return LoopbackJsonResult.Fail(422, "Include the exact proposal and selection.");
                return Reply(await owner.ReadEditorEditAsync(run, selection, ct).ConfigureAwait(false));
            }
            if (operation == "status")
            {
                if (body["profileId"]?.GetValue<string>() != owner.Binding.ProfileId
                    || body["taskId"]?.GetValue<string>() != owner.Binding.TaskId
                    || body["checkout"]?.GetValue<string>() != owner.Binding.Checkout)
                    return LoopbackJsonResult.Fail(409, "The task or checkout changed. Attach again.");
                var cursor = body["cursor"]?.GetValue<int>() ?? 0;
                if (cursor < 0) return LoopbackJsonResult.Fail(422, "Choose a valid transcript position.");
                var status = await owner.ReadAsync(cursor, ct).ConfigureAwait(false);
                if (version == Version)
                    return Reply(new { status.Binding, status.Revision, status.RunId, status.LastRunId, status.State, status.Hold,
                        status.Starting, status.Reported, status.FallbackState, status.Fallback, status.LocalInferenceOnly, status.PlanMode,
                        status.PermissionMode, status.NextCursor, status.HasMore, status.Entries, status.Receipts });
                return Reply(status);
            }
            if (!body.ContainsKey("expectedRunId") || !body.ContainsKey("expectedRevision") || !body.ContainsKey("expectedLastRunId"))
                return LoopbackJsonResult.Fail(422, "Include the observed run and control revision.");
            if (operation == "route.setStarting" && body["value"] is JsonObject target && !target.ContainsKey("model"))
                return LoopbackJsonResult.Fail(422, "Provide the model or choose the lane default explicitly.");
            var command = body.Deserialize<TaskControlCommand>(Json);
            if (!Valid(command)) return LoopbackJsonResult.Fail(422, "Invalid task control request.");
            return Reply(await owner.ApplyAsync(command!, ct).ConfigureAwait(false));
        }
        catch (InlineLeaseExpiredException ex) { return new(409, new JsonObject { ["code"] = "completionLeaseExpired", ["error"] = ex.Message }); }
        catch (TaskControlConflictException ex) { return LoopbackJsonResult.Fail(409, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException && ex is not ObjectDisposedException)
        { return LoopbackJsonResult.Fail(422, "The request is invalid or the task cannot accept it."); }
    }

    private static LoopbackJsonResult Reply<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        return bytes.Length <= 256 * 1024 ? LoopbackJsonResult.Ok(JsonNode.Parse(bytes)!.AsObject())
            : LoopbackJsonResult.Fail(413, "The task response exceeds the control protocol limit.");
    }

    public static bool Valid(TaskControlCommand? c)
    {
        if (c is not { Binding: not null, ExpectedRevision: >= 0, Version: Version or EditorVersion }
            || c.OperationId == Guid.Empty || BinaryPrimitives.ReadInt64BigEndian(c.OperationId.ToByteArray(bigEndian: true)) != c.ExpectedRevision)
            return false;
        if (c.Version == Version && (c.Value is not null || c.EditorContext is not null || c.ExpectedSettingsStamp is not null)) return false;
        if (c.Version == EditorVersion && c.ExpectedSettingsStamp is not { Length: 64 }) return false;
        var active = Guid.TryParseExact(c.ExpectedRunId, "N", out _);
        var v = c.Value;
        if (c.Version == EditorVersion && c.Operation == "editorEdit.request")
            return c.ExpectedRunId is null && c.EditorContext is not null && c.Text is { Length: <= 2000 } && !string.IsNullOrWhiteSpace(c.Text) && v is null;
        if (c.Version == EditorVersion && c.Operation == "editorEdit.cancel") return active && v is null && c.Text is null && c.EditorContext is null;
        if (c.Operation == "send") return c.ExpectedRunId is null && c.Text is { Length: <= MaxPromptChars } && !string.IsNullOrWhiteSpace(c.Text) && v is null;
        if (c.Text is not null || c.EditorContext is not null) return false;
        if (c.Operation == "stop") return active && v is null;
        if (c.Version != EditorVersion || v is null) return false;
        return c.Operation switch
        {
            "budget.account" => !active && v.BudgetRoot is { Length: > 0 and <= 160 } && v.BudgetRevision >= 0 && v.ChargeId is { } charge && charge != Guid.Empty
                && v == new TaskControlValue(BudgetRoot: v.BudgetRoot, BudgetRevision: v.BudgetRevision, ChargeId: charge),
            "budget.set" => !active && v.BudgetRoot is { Length: > 0 and <= 160 } && v.BudgetRevision >= 0
                && v.Enabled.HasValue && (v.Enabled == true ? v.LimitUsd >= 0 : v.LimitUsd is null)
                && v == new TaskControlValue(Enabled: v.Enabled, BudgetRoot: v.BudgetRoot, BudgetRevision: v.BudgetRevision, LimitUsd: v.LimitUsd),
            "plan.set" => !active && v.Enabled.HasValue && v == new TaskControlValue(Enabled: v.Enabled),
            "plan.approve" => !active && v.ProposalId is { Length: 32 } && v == new TaskControlValue(ProposalId: v.ProposalId),
            "permission.respond" => active && v.InputId is { Length: 32 } && v.Choice is "deny" or "once" or "task" && v == new TaskControlValue(InputId: v.InputId, Choice: v.Choice),
            "question.answer" => active && v.InputId is { Length: 32 } && (v.Text?.Length ?? 0) <= 4096 && (v.Selected?.Length ?? 0) <= 16
                && (v.Selected?.All(x => x is { Length: > 0 and <= 512 }) ?? true) && v == new TaskControlValue(InputId: v.InputId, Text: v.Text, Selected: v.Selected),
            "route.setStarting" or "route.switchActive" => (c.Operation != "route.switchActive" || active && v.Model is not null)
                && v.Lane is { Length: > 0 and <= 256 } && v.Provider is { Length: > 0 and <= 256 } && (v.Model is null or { Length: > 0 and <= 512 })
                && v == new TaskControlValue(Lane: v.Lane, Provider: v.Provider, Model: v.Model),
            _ => false,
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _endpoint, null) is not { } endpoint) return;
        _discovery.Withdraw(DiscoveryKey(owner.Binding.ProfileId, owner.Binding.TaskId), Environment.ProcessId);
        await endpoint.DisposeAsync().ConfigureAwait(false);
    }
}
