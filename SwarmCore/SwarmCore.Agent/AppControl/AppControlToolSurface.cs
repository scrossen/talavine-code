using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Interactions;
using SwarmCore.Agent.Runtime;

namespace SwarmCore.Agent.AppControl;

/// <summary>What a host supplies to expose its catalog to an agent the person connected on this computer.</summary>
public sealed class AppControlOptions
{
    /// <summary>Short app id, also the MCP server name a client mounts it under (for example "talavine").</summary>
    public required string App { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>Stable identity of the profile/workspace whose data the tools act on.</summary>
    public required Guid ProfileId { get; init; }

    /// <summary>Identity of this connection; receipts and the turn conversation key carry it.</summary>
    public required Guid GrantId { get; init; }

    /// <summary>Authority name recorded on every turn context and receipt.</summary>
    public string Authority { get; init; } = AppControlApproval.DefaultAuthority;

    /// <summary>Host exclusions beyond the shared rule (code/command execution is never offered).</summary>
    public Func<ToolDescriptor, bool> IsOffered { get; init; } = static _ => true;

    /// <summary>Re-checked before and during each call (connection still enabled, profile still open).</summary>
    public Func<CancellationToken, Task> ValidateAuthority { get; init; } = static _ => Task.CompletedTask;

    /// <summary>Appends the planned/applied/failed receipt to the host's action ledger.</summary>
    public Func<RemoteProfileOperationReceipt, CancellationToken, Task> RecordReceipt { get; init; } = static (_, _) => Task.CompletedTask;

    /// <summary>
    /// Optional: runs the host's own assistant on a request in plain words and returns its answer. This is how
    /// an outside agent asks "why did X happen" or hands over multi-step work the host's assistant knows how to do.
    /// </summary>
    public Func<string, string?, CancellationToken, Task<string>>? Ask { get; init; }

    /// <summary>
    /// Optional durable owner approvals for actions that send or delete. With it, such a call becomes one pending
    /// approval card (an <see cref="InteractionRequestKind.Approval"/> interaction keyed by the operation id) that the
    /// owner answers in the host; the agent retries with the same operation id. Without it, those calls are refused as before.
    /// </summary>
    public IInteractionRequestService? Approvals { get; init; }

    /// <summary>Optional: told once per new approval card, so the host can mirror it (a phone push, a task list).</summary>
    public Func<AppControlApprovalPending, CancellationToken, Task>? OnApprovalPending { get; init; }

    /// <summary>Optional standing authority the owner granted earlier (a send scope); consulted before a card is raised.</summary>
    public IConnectedAgentStandingAuthorizer? StandingAuthorizer { get; init; }

    /// <summary>Extra guidance appended to the server instructions.</summary>
    public string? Instructions { get; init; }
}

/// <summary>
/// The shared "drive this app by prompt" surface: find the app's tools, call one through the same guards,
/// durable scheduler and receipts as the app's own assistant (<see cref="RemoteProfileToolRunner"/>), and
/// optionally ask the app's assistant. SDK-neutral: <see cref="Tools"/> feeds <see cref="LoopbackMcpServer"/>,
/// and a host with its own MCP endpoint can call <see cref="FindAsync"/>/<see cref="CallAsync"/> directly.
/// </summary>
public sealed class AppControlToolSurface(Func<IReadOnlyList<ToolDescriptor>> tools, RemoteProfileToolRunner runner, AppControlOptions options,
    Func<string, IReadOnlyList<ToolDescriptor>>? search = null)
{
    /// <summary>Over a host's capability catalog (Talavine): the catalog's own search ranks results first.</summary>
    public AppControlToolSurface(ICapabilityCatalog catalog, RemoteProfileToolRunner runner, AppControlOptions options)
        : this(catalog.All, runner, options, query => catalog.Search(query, null, 60)) { }

    public const int PageSize = 25;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    public AppControlOptions Options => options;

    public IReadOnlyList<ToolDescriptor> Available()
        => tools()
            .Where(t => RemoteProfileToolPolicy.IsAvailable(t, RemoteToolReach.LocalAppControl) && options.IsOffered(t))
            .OrderBy(t => t.ToolId, StringComparer.Ordinal)
            .ToList();

    /// <summary>Tools matching <paramref name="query"/> (all when blank), best first, a page at a time.</summary>
    public string Find(string? query, int skip = 0)
    {
        var available = Available();
        IReadOnlyList<ToolDescriptor> matches;
        if (string.IsNullOrWhiteSpace(query))
        {
            matches = available;
        }
        else
        {
            var offered = available.ToDictionary(t => t.ToolId, StringComparer.Ordinal);
            var ranked = (search?.Invoke(query) ?? []).Where(t => offered.ContainsKey(t.ToolId)).ToList();
            var terms = query.Split([' ', ',', '.', '/', '-', '_'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(t => t.Length > 2).ToArray();
            var lexical = available
                .Select(t => (Tool: t, Score: Score(t, terms)))
                .Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score)
                .Select(x => x.Tool);
            matches = (search is null ? lexical : ranked.Concat(lexical)).DistinctBy(t => t.ToolId).ToList();
        }
        skip = Math.Max(0, skip);
        var page = matches.Skip(skip).Take(PageSize).Select(Describe).ToList();
        return JsonSerializer.Serialize(new
        {
            app = options.DisplayName,
            tools = page,
            total = matches.Count,
            nextSkip = skip + PageSize < matches.Count ? (int?)(skip + PageSize) : null,
            how = "Call one with call_tool using its exact id and an input object that matches inputSchema. "
                + "Describe the person's actual request in 'request'. Reuse operation_id only to retry the same action"
                + (options.Approvals is null ? "." : " or to check on an action that is waiting for the person's approval."),
        }, Json);
    }

    public object Describe(ToolDescriptor tool) => new
    {
        id = tool.ToolId,
        description = tool.Description,
        costClass = tool.Cost.ToString(),
        sideEffect = tool.SideEffect.ToString(),
        readOnly = tool.SideEffect == ToolSideEffect.ReadOnly && tool.ResolveSideEffect is null,
        needsApproval = tool.SideEffect is ToolSideEffect.ExternalSend or ToolSideEffect.Destructive,
        inputSchema = tool.InputSchema,
    };

    /// <summary>Runs one tool for the person through the host's own guards and records a receipt.</summary>
    public async Task<string> CallAsync(string toolId, JsonObject input, string request, Guid? operationId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(toolId)) throw new ArgumentException("tool is required.");
        if (string.IsNullOrWhiteSpace(request))
            throw new ArgumentException("request is required: say in plain words what the person asked for.");
        var descriptor = tools().FirstOrDefault(t => string.Equals(t.ToolId, toolId, StringComparison.Ordinal));
        if (descriptor is null || !RemoteProfileToolPolicy.IsAvailable(descriptor, RemoteToolReach.LocalAppControl) || !options.IsOffered(descriptor))
            throw new InvalidOperationException($"{options.DisplayName} has no available tool '{toolId}'. Use find_tools to list what exists.");
        // A connected agent acts as the person for reading and local changes. Sending to someone or deleting
        // keeps the person's own approval: a durable card in the app when the host offers one, otherwise a refusal.
        if (descriptor.SideEffect is ToolSideEffect.ExternalSend or ToolSideEffect.Destructive)
        {
            if (options.Approvals is null)
                throw new InvalidOperationException(
                    $"{toolId} sends or deletes, so {options.DisplayName} asks the person to approve it there. Tell the person what is ready to "
                    + $"approve, or prepare it without sending (a draft) if {options.DisplayName} offers that.");
            return JsonSerializer.Serialize(await GuardedCallAsync(descriptor, input, request.Trim(), operationId ?? Guid.NewGuid(), ct).ConfigureAwait(false), Json);
        }
        var readOnly = descriptor.SideEffect == ToolSideEffect.ReadOnly && descriptor.ResolveSideEffect is null;
        var invocation = new RemoteProfileInvocation(options.ProfileId, options.GrantId, operationId ?? Guid.NewGuid(), request.Trim(), readOnly)
        {
            Reach = RemoteToolReach.LocalAppControl,
            Authority = options.Authority,
        };
        return JsonSerializer.Serialize(await RunAsync(descriptor, input, invocation, ct).ConfigureAwait(false), Json);
    }

    /// <summary>
    /// A send or deletion: run under standing authority when the owner granted one; otherwise one durable approval
    /// card per operation id. The same operation id retried returns the card's current state, runs once when approved
    /// with the identical input, and never runs a changed input under an old approval.
    /// </summary>
    private async Task<object> GuardedCallAsync(ToolDescriptor descriptor, JsonObject input, string request, Guid operationId, CancellationToken ct)
    {
        var approvals = options.Approvals!;
        // The person approves input the tool will accept: a shape error is answered now, not after their approval.
        try { RemoteProfileToolPolicy.ReadInput(descriptor, input, RemoteToolReach.LocalAppControl); }
        catch (JsonException ex) { throw new ArgumentException($"The input does not match {descriptor.ToolId}'s inputSchema: {ex.Message}"); }
        var digest = AppControlApprovalDigest.Build(descriptor, input, request, options.DisplayName);
        var callerRequestId = AppControlApproval.CallerRequestId(operationId);
        var existing = await approvals.GetByCallerIdAsync(callerRequestId, ct).ConfigureAwait(false);

        string? standingReason = null;
        if (existing is null && options.StandingAuthorizer is { } standing)
        {
            // A retry of an operation that already ran under a scope replays its stored result under the same
            // authority, even after the scope's budget ran out or it was revoked; it is never asked again as a card.
            var decision = await standing.FindAppliedAsync(operationId, ct).ConfigureAwait(false)
                           ?? await standing.AuthorizeAsync(descriptor, input, options.GrantId, ct).ConfigureAwait(false);
            if (decision is { Allowed: true })
            {
                var invocation = new RemoteProfileInvocation(options.ProfileId, options.GrantId, operationId, request, ReadOnly: false)
                {
                    Reach = RemoteToolReach.LocalAppControl,
                    Authority = decision.Authority,
                    AllowedSourceAccountIds = decision.AccountId is { } account ? new HashSet<Guid> { account } : null,
                };
                var standingRun = await RunAsync(descriptor, input, invocation, ct).ConfigureAwait(false);
                if (standingRun is RunResult { IsError: false, WasDispatched: true })
                    await standing.RecordUseAsync(decision, operationId, ct).ConfigureAwait(false);
                return standingRun is RunResult applied ? applied with { Authority = decision.Authority, Note = decision.Reason } : standingRun;
            }
            standingReason = decision?.Reason;
        }

        if (existing is null)
        {
            var choices = AppControlApprovalChoice.For(offersStandingScope: digest.Envelope is not null);
            var create = new InteractionRequestCreate
            {
                PartitionKey = approvals.PartitionKey,
                CallerRequestId = callerRequestId,
                Kind = InteractionRequestKind.Approval,
                IsBlocking = false,
                Title = digest.Title,
                Prompt = standingReason is null ? digest.Prompt : WithStandingNote(digest.Prompt, standingReason),
                ThreadId = "app-control:" + options.GrantId.ToString("N"),
                TurnId = operationId,
                AgentId = options.App,
                OwnerKind = AppControlApproval.OwnerKind,
                OwnerId = options.GrantId.ToString("D"),
                Choices = choices,
            };
            existing = await approvals.CreateAsync(create, ct).ConfigureAwait(false);
            if (options.OnApprovalPending is { } mirror)
            {
                try { await mirror(new AppControlApprovalPending(existing.InteractionId, operationId, options.GrantId, digest, choices), ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* the card itself is durable; a mirror is best effort */ }
            }
            return Pending(descriptor, operationId, existing.InteractionId);
        }

        if (!string.Equals(existing.OwnerKind, AppControlApproval.OwnerKind, StringComparison.Ordinal)
            || !string.Equals(existing.OwnerId, options.GrantId.ToString("D"), StringComparison.Ordinal)
            || !string.Equals(existing.Title.Split(" to ", 2)[0], descriptor.ToolId, StringComparison.Ordinal))
            return new GuardedResult(AppControlApproval.RefusedState, operationId, descriptor.ToolId, existing.InteractionId, IsError: true,
                Instructions: "This operation_id already belongs to a different action or connection. Use a NEW operation_id for this action.");
        var recordedHash = AppControlApprovalDigest.ReadInputHash(existing.Prompt);
        if (!string.Equals(recordedHash, digest.InputHash, StringComparison.Ordinal))
            return new GuardedResult(AppControlApproval.RefusedState, operationId, descriptor.ToolId, existing.InteractionId, IsError: true,
                Instructions: "This operation_id already names a different input or request, and an approval covers only the exact input and request the person saw. "
                              + "Call again with a NEW operation_id for the changed action; the person is asked afresh.");
        if (existing.State == InteractionRequestState.Pending)
            return Pending(descriptor, operationId, existing.InteractionId);
        if (!AppControlApproval.IsApproved(existing))
            return new GuardedResult(AppControlApproval.DeclinedState, operationId, descriptor.ToolId, existing.InteractionId, IsError: true,
                Instructions: $"The person declined this action in {options.DisplayName}. Do not resend it under a new operation_id; tell the person it was declined and ask what they want instead.");

        var authority = AppControlApproval.OwnerApprovalAuthority(existing.InteractionId);
        var approved = new RemoteProfileInvocation(options.ProfileId, options.GrantId, operationId, request, ReadOnly: false)
        {
            Reach = RemoteToolReach.LocalAppControl,
            Authority = authority,
            OwnerApproved = true,
            AllowedSourceAccountIds = digest.Envelope is { } envelope ? new HashSet<Guid> { envelope.AccountId } : null,
        };
        // The durable scheduler keys the run by this operation id: a second retry after the run replays the stored
        // result instead of sending again, so one approval is used at most once.
        var approvedRun = await RunAsync(descriptor, input, approved, ct).ConfigureAwait(false);
        return approvedRun is RunResult ran
            ? ran with { Authority = authority, InteractionId = existing.InteractionId, Note = "Approved by the person; this approval is now used." }
            : approvedRun;
    }

    /// <summary>Puts the standing-scope reason just above the hash trailer, without touching request or body text.</summary>
    private static string WithStandingNote(string prompt, string reason)
    {
        var cut = prompt.LastIndexOf(AppControlApprovalDigest.HashLabel, StringComparison.Ordinal);
        return cut < 0 ? prompt : prompt[..cut] + "Standing scope: " + reason.ReplaceLineEndings(" ") + "\n" + prompt[cut..];
    }

    private GuardedResult Pending(ToolDescriptor descriptor, Guid operationId, string interactionId) => new(
        AppControlApproval.ApprovalPendingState, operationId, descriptor.ToolId, interactionId, IsError: false,
        Instructions: $"{options.DisplayName} is asking the person to approve this {descriptor.ToolId}. Nothing was sent or deleted. Tell the person it is waiting "
                      + $"for their approval in {options.DisplayName}, then call call_tool again later with the SAME tool, input, request and operation_id to run it once approved. "
                      + "Do not call with a new operation_id for the same action.");

    private async Task<object> RunAsync(ToolDescriptor descriptor, JsonObject input, RemoteProfileInvocation invocation, CancellationToken ct)
    {
        object result;
        try
        {
            var request = invocation.UserRequest;
            var recorded = (JsonObject)input.DeepClone();
            result = await runner.RunAsync(descriptor, input, invocation, options.ValidateAuthority,
                (receipt, token) => options.RecordReceipt(receipt with { Request = request, Input = recorded }, token), ct).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"The input does not match {descriptor.ToolId}'s inputSchema: {ex.Message}");
        }
        catch (InvalidDataException)
        {
            // The durable scheduler already holds this operation under a different request, authority or account:
            // a replay would be of a different action, so it is refused rather than re-run.
            return new GuardedResult(AppControlApproval.RefusedState, invocation.OperationId, descriptor.ToolId, null, IsError: true,
                Instructions: "This operation_id was already used for a different request or authority. Use a NEW operation_id for this action.");
        }
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result, Json));
        var root = doc.RootElement;
        return new RunResult(
            root.TryGetProperty("state", out var state) ? state.GetString() : null,
            invocation.OperationId, descriptor.ToolId,
            root.TryGetProperty("result", out var content) ? content.Clone() : null,
            root.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True,
            root.TryGetProperty("wasDispatched", out var dispatched) && dispatched.ValueKind == JsonValueKind.True,
            root.TryGetProperty("instructions", out var instructions) ? instructions.GetString() : null);
    }

    /// <summary>What <see cref="RemoteProfileToolRunner"/> returned, in the shape connected agents already read.</summary>
    private sealed record RunResult(string? State, Guid OperationId, string Tool, JsonElement? Result, bool IsError, bool WasDispatched, string? Instructions)
    {
        public string? Authority { get; init; }
        public string? InteractionId { get; init; }
        public string? Note { get; init; }
    }

    /// <summary>A guarded action that did not run (yet): waiting, declined, or refused for a changed input.</summary>
    private sealed record GuardedResult(string State, Guid OperationId, string Tool, string? InteractionId, bool IsError, string Instructions)
    {
        public bool WasDispatched => false;
    }

    /// <summary>The MCP tools a loopback server offers for this app.</summary>
    public IReadOnlyList<LoopbackMcpTool> Tools()
    {
        var name = options.DisplayName;
        var approvalContract = options.Approvals is null
            ? $"Tools that send or delete are not run from here: {name} asks the person to approve them in the app, so prepare a draft or tell the person what is ready. "
            : $"A tool that sends or deletes is not run at once: the result has state \"{AppControlApproval.ApprovalPendingState}\" with the operation_id and an interaction_id, "
              + $"and {name} asks the person to approve it. Tell the person it is waiting in {name}, then call call_tool again later with the SAME tool, input and operation_id: "
              + $"an approved action runs exactly once and returns its result; a declined one returns state \"{AppControlApproval.DeclinedState}\"; one still waiting returns "
              + $"\"{AppControlApproval.ApprovalPendingState}\" again. The same operation_id with a changed input or request is refused (state \"{AppControlApproval.RefusedState}\"): "
              + "repeat the identical JSON values and request words (only key order may differ). Never resend a declined or pending action under a new operation_id. ";
        var tools = new List<LoopbackMcpTool>
        {
            new("find_tools",
                $"Find what you can do in {name}. Returns tool ids, what each does, whether it changes data or needs the person's approval, and the input schema to call it with. "
                + "Search with plain words (\"create contact\", \"dark mode\", \"inbox rule\", \"why was this email archived\"); leave query empty to list everything a page at a time.",
                Schema(("query", "string", "Words describing what you want to do or learn.", false), ("skip", "integer", "Paging offset from nextSkip.", false)),
                ReadOnly: true,
                async (args, ct) =>
                {
                    await options.ValidateAuthority(ct).ConfigureAwait(false);
                    return new(Find(args["query"]?.GetValue<string>(), args["skip"] is JsonValue s && s.TryGetValue<int>(out var n) ? n : 0));
                }),
            new("call_tool",
                $"Run one {name} tool on the person's behalf, through {name}'s own checks, and record it in {name}'s activity log. "
                + "Use an id from find_tools and an input that matches its inputSchema. " + approvalContract,
                Schema(("tool", "string", "Exact tool id from find_tools.", true),
                       ("input", "object", "Tool input matching the tool's inputSchema.", true),
                       ("request", "string", "The person's request in their words; it is recorded with the action.", true),
                       ("operation_id", "string", options.Approvals is null
                           ? "Optional UUID. Reuse it only to retry this same action after an uncertain result."
                           : "Optional UUID. Reuse it only to retry this same action after an uncertain result, or to run a send/deletion the person has since approved (the pending result returns the id to reuse).", false)),
                ReadOnly: false,
                async (args, ct) =>
                {
                    var input = AppControlInput.ParseObject(args["input"]);
                    Guid? operation = args["operation_id"]?.GetValue<string>() is { } op && Guid.TryParse(op, out var g) ? g : null;
                    var text2 = await CallAsync(args["tool"]?.GetValue<string>() ?? "", input, args["request"]?.GetValue<string>() ?? "", operation, ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(text2);
                    var isError = doc.RootElement.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True;
                    return new(text2, isError);
                }),
        };
        if (options.Ask is { } ask)
            tools.Add(new("ask",
                $"Ask {name}'s own assistant in plain words. Use it for questions about why {name} did something, what its records show, "
                + $"or multi-step work its assistant knows how to do. The conversation appears in {name}'s history."
                + (options.Approvals is null ? "" : " A step that needs the person's approval is not taken: the answer lists it under needs_approval_in_talavine with an interaction_id, "
                    + "the person approves it in the app, and you repeat the same ask with the same conversation_id to run it once."),
                Schema(("request", "string", "What the person wants, in their words.", true),
                       ("conversation_id", "string", "Optional: continue an earlier ask conversation returned by this tool.", false)),
                ReadOnly: false,
                async (args, ct) =>
                {
                    await options.ValidateAuthority(ct).ConfigureAwait(false);
                    var request = args["request"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(request)) throw new ArgumentException("request is required.");
                    return new(await ask(request, args["conversation_id"]?.GetValue<string>(), ct).ConfigureAwait(false));
                }));
        return tools;
    }

    public string ServerInstructions()
        => $"This server controls {options.DisplayName} on this computer for the person who connected it. "
           + "Call find_tools first, then call_tool with an exact id and schema-shaped input. "
           + (options.Ask is null ? "" : "Use ask for why-questions and multi-step requests. ")
           + "Every action runs through the app's own checks and appears in its activity log. "
           + (options.Approvals is null ? "" : "Sends and deletions wait for the person's approval in the app; keep the operation_id and retry the same call once they have answered. ")
           + (options.Instructions ?? "");

    // Id words count most, then the tool's declared keywords (what the host says it is for), then its description.
    private static int Score(ToolDescriptor tool, string[] terms)
    {
        var id = tool.ToolId.ToLowerInvariant();
        var keywords = tool.Keywords.SelectMany(k => k.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToHashSet();
        var description = tool.Description.ToLowerInvariant();
        return terms.Select(t => t.ToLowerInvariant())
            .Sum(t => (id.Contains(t) ? 5 : 0) + (keywords.Contains(t) ? 3 : 0) + (description.Contains(t) ? 1 : 0));
    }

    private static JsonObject Schema(params (string Name, string Type, string Description, bool Required)[] properties)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var (n, t, d, r) in properties)
        {
            props[n] = new JsonObject { ["type"] = t, ["description"] = d };
            if (r) required.Add(n);
        }
        return new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = required };
    }
}
