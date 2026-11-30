using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Projects;

/// <summary>A single semantic assertion, verified against the current browser on every invocation.</summary>
public sealed class TaskPreviewCheckProcedure(IAgentProcedureStore store)
{
    private const string ToolId = "preview.assertVisible";
    private const string Verifier = "running-preview-assertion-v1";
    private sealed record Call(TaskPreviewCheckDefinition Definition, string PathHash, TaskPreviewCheckOverrides Overrides);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ToolDescriptor Descriptor = ToolDescriptor.Create<Call, TaskPreviewCheckObservation>(ToolId,
        "task-preview", "Check a visible accessible element on the current task preview.", ToolCostClass.Cheap,
        ToolSideEffect.ReadOnly, (_, _) => throw new NotSupportedException()) with { ImplementationFingerprint = Verifier };
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Owner(TaskPreviewBinding binding) => "preview-checks-" + Hash(JsonSerializer.Serialize(binding));
    private static AgentProcedureKey Key(TaskPreviewRun run, Guid id) => id == Guid.Empty
        ? throw new ArgumentException("Choose a check first.") : new(run.Binding.ProfileId, Owner(run.Binding), id.ToString("N"));
    private static string Binding(TaskPreviewRun run, Call call) =>
        Hash(JsonSerializer.Serialize(new { Verifier, run.Binding, call.Definition, call.PathHash }, Json));
    private static JsonObject Object<T>(T value) => JsonSerializer.SerializeToNode(value, Json)!.AsObject();
    private static InvalidOperationException Changed() => new("This saved check changed. Refresh the list and try again.");
    private static void Validate(TaskPreviewCheckDefinition d)
    {
        static bool Valid(string? value, int limit) => !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);
        if (!Valid(d.Title, 100) || !Enum.IsDefined(d.Viewport) || !Valid(d.Role, 48) || !d.Role.All(char.IsAsciiLetter)
            || !Valid(d.Name, 200) || d.ExactText is { } text && (text.Length > 500 || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))))
            throw new ArgumentException("Enter a title, accessibility role and exact name within the check limits.");
    }

    private static Call Stored(AgentProcedureRevision revision)
    {
        if (revision.Verification?.VerifierId != Verifier || revision.Steps is not [{ ToolId: ToolId } step]
            || step.Bindings is not [{ TargetPointer: "/overrides", Source: AgentProcedureValueSource.Input, SourcePointer: "/overrides", StepIndex: null }])
            throw new InvalidDataException("The saved check uses a different assertion contract.");
        var definition = step.Arguments["definition"]?.Deserialize<TaskPreviewCheckDefinition>(Json)
            ?? throw new InvalidDataException("The saved check is missing its assertion.");
        Validate(definition);
        var path = (string?)step.Arguments["pathHash"];
        if (path is not { Length: 64 } || !path.All(Uri.IsHexDigit)) throw new InvalidDataException("The saved check is missing its page.");
        return new(definition, path, new());
    }

    public async Task<IReadOnlyList<TaskPreviewSavedCheck>> ListAsync(TaskPreviewRun run, CancellationToken ct)
    {
        var rows = await store.ListAsync(run.Binding.ProfileId, Owner(run.Binding), ct).ConfigureAwait(false);
        return rows.Select(h => new TaskPreviewSavedCheck(Guid.ParseExact(h.Key.TaskId, "N"), h.Version, h.ActiveRevisionId,
            h.Revisions.Where(r => r.Verification?.VerifierId == Verifier).Select(r => new TaskPreviewCheckRevision(r.Id,
                Stored(r).Definition, r.Verification!.VerifiedAt, r.Verification.EvidenceHash, r.Verification.PreconditionsFingerprint)).ToArray())).ToArray();
    }

    private sealed class Planner : IAgentProcedurePlanner
    {
        public Task<AgentProcedureCandidate?> CreateCandidateAsync(AgentProcedureContext context, AgentProcedureRunEvidence evidence, CancellationToken ct)
        {
            var args = evidence.Receipts.Single().Arguments.DeepClone().AsObject();
            args["overrides"] = null;
            return Task.FromResult<AgentProcedureCandidate?>(new([new(ToolId, args,
                [new("/overrides", AgentProcedureValueSource.Input, "/overrides")])]));
        }
    }

    public Task<TaskPreviewCheckReceipt> ExecuteAsync(TaskPreviewRun run, Guid id, long version,
        TaskPreviewCheckDefinition? newDefinition, TaskPreviewCheckOverrides? inputs, string launchPlanHash,
        Func<TaskPreviewCheckDefinition, CancellationToken, Task<TaskPreviewCheckObservation>> observe,
        Func<TaskPreviewCheckObservation, CancellationToken, Task> validateObservation, CancellationToken ct)
        => ExecuteAsync(run, id, version, newDefinition, inputs, launchPlanHash, observe, validateObservation, ct,
            (root, token) => CodingTestEvidenceSource.ReadCaptureAsync(root, token));

    internal async Task<TaskPreviewCheckReceipt> ExecuteAsync(TaskPreviewRun run, Guid id, long version,
        TaskPreviewCheckDefinition? newDefinition, TaskPreviewCheckOverrides? inputs, string launchPlanHash,
        Func<TaskPreviewCheckDefinition, CancellationToken, Task<TaskPreviewCheckObservation>> observe,
        Func<TaskPreviewCheckObservation, CancellationToken, Task> validateObservation, CancellationToken ct,
        Func<string, CancellationToken, Task<CodingTestSourceRead>> captureSource)
    {
        var key = Key(run, id);
        var history = await store.GetAsync(key, ct).ConfigureAwait(false);
        if ((history?.Version ?? 0) != version) throw Changed();
        var active = history?.Revisions.SingleOrDefault(r => r.Id == history.ActiveRevisionId);
        if (newDefinition is null && active is null) throw Changed();
        var existing = active is null ? null : Stored(active);
        var definition = newDefinition ?? existing!.Definition;
        Validate(definition);
        var parameters = inputs ?? new();
        var assertion = definition with { Name = parameters.Name ?? definition.Name, Viewport = parameters.Viewport ?? definition.Viewport,
            ExactText = parameters.ExactText ?? definition.ExactText };
        Validate(assertion);
        var initial = await captureSource(run.Binding.WorkingRoot, ct).ConfigureAwait(false);
        var before = initial.Snapshot;
        // A newly authored check learns its page from the live observation. An existing check first
        // materializes its verified step against this invocation's explicitly supplied parameters.
        var observation = newDefinition is null ? null : await observe(assertion, ct).ConfigureAwait(false);
        var call = new Call(definition, observation?.PathHash ?? existing!.PathHash, parameters);
        var arguments = Object(call);
        AgentProcedureVerification? verification = null;
        var context = new AgentProcedureContext
        {
            Key = key, Store = store, Inputs = new() { ["overrides"] = Object(parameters) }, Planner = new Planner(),
            BindingFingerprint = Binding(run, call),
            AllowTool = (tool, args) => tool.ToolId == ToolId && JsonNode.DeepEquals(args, arguments),
            AllowLiteral = (tool, path, _) => tool == ToolId && (path.StartsWith("/definition/", StringComparison.Ordinal) || path == "/pathHash"),
            VerifyAsync = (trace, _) => Task.FromResult(trace.Receipts is [{ HostCompletionVerified: true, IsError: false }] ? verification : null),
            FormatResult = _ => "Preview assertion passed."
        };
        var runtime = await AgentProcedureRuntime.StartAsync(context, [Descriptor], ct).ConfigureAwait(false);
        if (runtime.StopReason is not null) throw new InvalidOperationException(runtime.StopReason);
        if (newDefinition is null && !runtime.IsReplaying) throw Changed();
        if (runtime.IsReplaying && (await runtime.NextAsync(ct).ConfigureAwait(false) is not { } next
            || next.ToolId != ToolId || !JsonNode.DeepEquals(next.Arguments, arguments))) throw Changed();
        observation ??= await observe(assertion, ct).ConfigureAwait(false);
        var final = await captureSource(run.Binding.WorkingRoot, ct).ConfigureAwait(false);
        var after = final.Snapshot;
        await validateObservation(observation, ct).ConfigureAwait(false);
        var source = initial.ObservedChange || final.ObservedChange || before != after ? TaskPreviewCheckSource.Changed :
            before is null ? TaskPreviewCheckSource.Unavailable : TaskPreviewCheckSource.Stable;
        var digest = Hash(JsonSerializer.Serialize(new { Verifier, key, run, launchPlanHash, call, observation, source, before, after }, Json));
        var message = source == TaskPreviewCheckSource.Changed ? "The checkout changed during the check. Run it again."
            : call.PathHash != observation.PathHash ? "The preview is on a different page." : observation.Message;
        var passed = observation.Matched && call.PathHash == observation.PathHash && source != TaskPreviewCheckSource.Changed;
        var result = new TaskPreviewCheckReceipt(id, newDefinition is null ? active?.Id : null, run, passed, message,
            observation, source, before, after, launchPlanHash, digest);
        if ((await store.GetAsync(key, ct).ConfigureAwait(false))?.Version != history?.Version) throw Changed();
        if (!passed) return result;
        verification = new(Verifier, digest, observation.ObservedAt) { PreconditionsFingerprint = before?.ContentSha256 };
        await runtime.RecordAsync(new(ToolId, arguments, null, false, true, false, HostCompletionVerified: true), ct).ConfigureAwait(false);
        if (await runtime.TryCompleteAsync(ct).ConfigureAwait(false) is null) throw Changed();
        await validateObservation(observation, ct).ConfigureAwait(false);
        if (context.ExportPendingCandidate() is { } candidate)
        {
            if (candidate.ExpectedVersion != version || !await context.AcceptAsync(ct).ConfigureAwait(false)) throw Changed();
            return result with { RevisionId = candidate.TargetRevisionId };
        }
        if (active is null || (await store.GetAsync(key, ct).ConfigureAwait(false))?.Version != version) throw Changed();
        return result with { RevisionId = active.Id };
    }

    public async Task RollbackAsync(TaskPreviewRun run, Guid id, long version, Guid revisionId, CancellationToken ct)
    {
        var key = Key(run, id);
        var history = await store.GetAsync(key, ct).ConfigureAwait(false);
        var target = history?.Revisions.SingleOrDefault(r => r.Id == revisionId);
        if (target is null || history!.Version != version || !await AgentProcedureRuntime.RollbackAsync(store, key, version,
            revisionId, Binding(run, Stored(target)), AgentProcedureRuntime.FingerprintTools([Descriptor]), ct).ConfigureAwait(false)) throw Changed();
    }
}
