using System.Text.Json.Nodes;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCore.Coding.Projects;

public interface ITaskCheckoutPreparation
{
    Task<CheckoutPreparationState> GetPreparationAsync(TaskCommandBinding binding, string relativeDirectory, CancellationToken ct = default);
    Task<CheckoutPreparationActivity?> GetPreparationActivityAsync(TaskCommandBinding binding, CancellationToken ct = default);
    Task<Guid> StartPreparationAsync(TaskCommandBinding binding, string relativeDirectory, long expectedVersion, CancellationToken ct = default);
    Task StopPreparationAsync(TaskCommandBinding binding, Guid runId, CancellationToken ct = default);
    Task InspectPreparationAsync(TaskCommandBinding binding, string relativeDirectory, long expectedVersion, CancellationToken ct = default);
    Task RollbackPreparationAsync(TaskCommandBinding binding, string relativeDirectory, long expectedVersion, Guid revisionId, CancellationToken ct = default);
}

public sealed record CheckoutPreparationRevision(Guid Id, DateTimeOffset VerifiedAt, bool Compatible)
{
    public Guid? TestRunId { get; init; }
    public AgentProcedurePlannerRoute? StartingRoute { get; init; }
    public AgentProcedurePlannerRoute? ActualRoute { get; init; }
}
public sealed record CheckoutPreparationState(long Version, Guid? ActiveRevisionId, IReadOnlyList<CheckoutPreparationRevision> Revisions, bool NeedsInspection)
{
    public CheckoutPreparationActivity? Activity { get; init; }
    public Guid? InspectionId { get; init; }
    public CheckoutPreparationPendingCommand? PendingCommand { get; init; }
}
public sealed record CheckoutPreparationPendingCommand(Guid InvocationId, string Label, string? CommandRunId);
public sealed record CheckoutPreparationActivity(Guid RunId, string RelativeDirectory, string Phase, int Step, int TotalSteps,
    string? Message = null, CheckoutPreparationResult? Result = null);
public sealed record CheckoutPreparationResult(bool Replayed, Guid RevisionId, IReadOnlyList<string> CommandIds,
    CodingTestEvidence Evidence, string? StartingLane, string? ActualLane)
{
    public AgentProcedurePlannerRoute? StartingRoute { get; init; }
    public AgentProcedurePlannerRoute? ActualRoute { get; init; }
}
public sealed record CheckoutPreparationPlan(IReadOnlyList<string> Commands, string? StartingLane, string? ActualLane)
{
    public AgentProcedurePlannerRoute? StartingRoute { get; init; }
    public AgentProcedurePlannerRoute? ActualRoute { get; init; }
}
public sealed record CheckoutPreparationChoice(string Id, string Project, ProjectCommandPurpose Purpose, ProjectCommandExpectedEvidence Evidence);

/// <summary>The writer checks final evidence after acquiring its normal owner and version fence, immediately before replacement.</summary>
public interface ICheckoutPreparationCommitStore : IAgentProcedureStore
{
    Task<bool> CompareExchangeCheckedAsync(AgentProcedureKey key, long version, AgentProcedureHistory replacement,
        Func<CancellationToken, Task<bool>> check, CancellationToken ct);
}

/// <summary>Every run obtains new host authority and command definitions. Only durable selectors and argument bindings are saved.</summary>
public sealed class CheckoutPreparation(IAgentProcedureStore store, AgentProcedureKey key)
{
    private const string Contract = "checkout-preparation-report-v1";
    private const string StepTool = "project.reviewedCommand";
    private sealed record Step(string Command, string Checkout);
    private static readonly ToolDescriptor Descriptor = ToolDescriptor.Create<Step, bool>(StepTool, "coding", "Run a reviewed project command.",
        ToolCostClass.Cheap, ToolSideEffect.Exec, (_, _) => throw new NotSupportedException()) with { ImplementationFingerprint = Contract };
    private static readonly string ToolFingerprint = AgentProcedureRuntime.FingerprintTools([Descriptor]);
    private static bool Held(AgentProcedureHistory? history) => history?.ActiveRevisionId is null &&
        history?.Revisions.LastOrDefault()?.FailureCode is "outcome_uncertain" or "effect_checkpoint_required";

    private sealed class CurrentSourceStore(IAgentProcedureStore inner, TaskCommandBinding binding, Func<CodingTestSourceSnapshot?> source,
        bool inspecting = false) : IAgentProcedureStore
    {
        public Task<AgentProcedureHistory?> GetAsync(AgentProcedureKey key, CancellationToken ct = default) => inner.GetAsync(key, ct);
        public Task<IReadOnlyList<AgentProcedureHistory>> ListAsync(string profileId, string agentId, CancellationToken ct = default)
            => inner.ListAsync(profileId, agentId, ct);
        public Task<bool> CompareExchangeAsync(AgentProcedureKey key, long version, AgentProcedureHistory replacement, CancellationToken ct = default)
        {
            if (!inspecting && replacement.ActiveRevisionId is null) return inner.CompareExchangeAsync(key, version, replacement, ct);
            if (inner is not ICheckoutPreparationCommitStore writer) throw new InvalidOperationException("The host cannot verify source at preparation commit.");
            var expected = source() ?? throw new InvalidOperationException("The preparation has no verified source.");
            return writer.CompareExchangeCheckedAsync(key, version, replacement, async token =>
                expected == await CodingTestEvidenceSource.TryCaptureAsync(binding.WorkingDirectory, token).ConfigureAwait(false), ct);
        }
    }

    public async Task<CheckoutPreparationState> ReadAsync(string compatibility, CancellationToken ct)
    {
        var history = await store.GetAsync(key, ct).ConfigureAwait(false);
        var marker = Held(history) ? history!.Revisions[^1] : null;
        return new(history?.Version ?? 0, history?.ActiveRevisionId, history?.Revisions
            .Where(r => r.Steps.Count > 0 && r.Verification?.VerifierId == Contract)
            .Select(r => new CheckoutPreparationRevision(r.Id, r.Verification!.VerifiedAt,
                r.BindingFingerprint == compatibility && r.ToolFingerprint == ToolFingerprint)
            { TestRunId = r.Verification.EvidenceId, StartingRoute = r.Verification.StartingRoute, ActualRoute = r.Verification.ActualRoute }).ToArray() ?? [], Held(history))
            { InspectionId = marker?.EffectInspection is { VerifierId: Contract } proof && proof.SafetyFingerprint == marker.InspectionId?.ToString("N")
                ? marker.InspectionId : null, PendingCommand = marker?.InspectionId is { } id ?
                new(id, marker.InspectionLabel ?? "Reviewed project command", null) : null };
    }

    public async Task InspectAsync(TaskCommandBinding binding, long version, string compatibility, CancellationToken ct)
    {
        var history = await store.GetAsync(key, ct).ConfigureAwait(false);
        if (history?.Version != version || !Held(history)) throw new InvalidOperationException("The preparation changed. Refresh before inspecting.");
        var marker = history.Revisions[^1];
        if (marker.BindingFingerprint != compatibility || marker.ToolFingerprint != ToolFingerprint ||
            marker.InspectionId is not { } id || marker.EffectInspection is not { VerifierId: Contract } proof
            || proof.SafetyFingerprint != id.ToString("N") || proof.PreconditionsFingerprint is null)
            throw new InvalidOperationException("No verified completion receipt is available for this command. Inspect its effects before continuing.");
        var source = await CodingTestEvidenceSource.TryCaptureAsync(binding.WorkingDirectory, ct).ConfigureAwait(false);
        if (source?.ContentSha256 != proof.PreconditionsFingerprint || !await AgentProcedureRuntime.ResolveUncertaintyAsync(
            new CurrentSourceStore(store, binding, () => source, inspecting: true), key, version, proof, ct).ConfigureAwait(false))
            throw new InvalidOperationException("The completed report and current checkout could not be reconciled.");
    }

    public async Task RollbackAsync(long version, Guid revision, string compatibility, CancellationToken ct)
    {
        if (!await AgentProcedureRuntime.RollbackAsync(store, key, version, revision, compatibility, ToolFingerprint, ct).ConfigureAwait(false))
            throw new InvalidOperationException("This revision is no longer compatible with the current checkout.");
    }

    public async Task<CheckoutPreparationResult> RunAsync(TaskCommandBinding binding, long version, string compatibility,
        IReadOnlyList<TaskProjectCommandRevision> commands, Func<IReadOnlyList<CheckoutPreparationChoice>, CancellationToken, Task<CheckoutPreparationPlan>> plan,
        Func<TaskProjectCommandRevision, Guid, CancellationToken, Task<BackgroundShellInfo>> run,
        Func<CancellationToken, Task> validate, Action<string, int, int> progress, CancellationToken ct,
        bool useOnlyCommand = true)
    {
        var history = await store.GetAsync(key, ct).ConfigureAwait(false);
        if ((history?.Version ?? 0) != version) throw new InvalidOperationException("The saved preparation changed. Refresh and try again.");
        var choices = commands.Where(Eligible).ToDictionary(c => c.Candidate.Id, StringComparer.Ordinal);
        foreach (var candidate in choices.Values)
        {
            candidate.RequireRunnable();
            if (CheckoutPreparationIdentity.Key(key.ProfileId, binding, candidate.Candidate.RelativeDirectory) != key)
                throw new InvalidOperationException("The saved preparation belongs to a different task or project folder.");
        }
        if (!choices.Values.Any(c => c.Candidate.Purpose == ProjectCommandPurpose.Test))
            throw new InvalidOperationException("Review and save a local test command with a TRX or JUnit report first.");
        var checkout = binding.DirectoryIdentity;
        CodingTestEvidence? proof = null;
        AgentProcedurePlannerRoute? startingRoute = null, actualRoute = null;
        var context = new AgentProcedureContext
        {
            Key = key, Store = new CurrentSourceStore(store, binding, () => proof?.Source), ExpectedHistoryVersion = version,
            BindingFingerprint = compatibility, Inputs = new() { ["checkout"] = checkout },
            AllowTool = (tool, args) => tool.ToolId == StepTool && args.Count == 2 &&
                (string?)args["checkout"] == checkout && (string?)args["command"] is { } id && choices.ContainsKey(id),
            AllowLiteral = (_, pointer, _) => pointer == "/command",
            VerifyAsync = (trace, _) => Task.FromResult(proof is null || trace.Receipts.Any(r => !r.HostCompletionVerified || r.IsError)
                ? null : new AgentProcedureVerification(Contract, CheckoutPreparationIdentity.Hash(new { proof.RunId, proof.RawReportSha256,
                    proof.Source, proof.Command, proof.Counts, proof.FinishedUtc }), proof.FinishedUtc)
                    { PreconditionsFingerprint = proof.Source!.ContentSha256, EvidenceId = proof.RunId, StartingRoute = startingRoute, ActualRoute = actualRoute }),
            FormatResult = _ => "Checkout preparation passed."
        };
        var runtime = await AgentProcedureRuntime.StartAsync(context, [Descriptor], ct).ConfigureAwait(false);
        if (runtime.StopReason is not null) throw new InvalidOperationException(runtime.StopReason);
        var replay = runtime.IsReplaying;
        var active = history?.Revisions.SingleOrDefault(r => r.Id == history.ActiveRevisionId);
        CheckoutPreparationPlan proposal;
        if (replay)
            proposal = new(active!.Steps.Select(s => (string?)s.Arguments["command"] ?? "").ToArray(), null, null);
        else if (useOnlyCommand && choices.Count == 1)
            proposal = new([choices.Keys.Single()], null, null);
        else
        {
            progress("planning", 0, 0);
            await validate(ct).ConfigureAwait(false);
            proposal = await plan(choices.Values.Select(c => new CheckoutPreparationChoice(c.Candidate.Id, c.Candidate.SourcePath,
                c.Candidate.Purpose, c.Definition.ExpectedEvidence)).ToArray(), ct).ConfigureAwait(false);
        }
        var ids = proposal.Commands?.ToArray();
        startingRoute = SafeRoute(proposal.StartingRoute);
        actualRoute = SafeRoute(proposal.ActualRoute);
        if (ids is not { Length: >= 1 and <= 6 } || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length
            || ids.Any(id => id is null || !choices.ContainsKey(id)) || choices[ids[^1]].Candidate.Purpose != ProjectCommandPurpose.Test)
            throw new InvalidOperationException("Choose up to six distinct reviewed build or test commands, ending with a test report.");

        for (var index = 0; index < ids.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var id = ids[index];
            var args = new JsonObject { ["command"] = id, ["checkout"] = checkout };
            if (replay && (await runtime.NextAsync(ct).ConfigureAwait(false) is not { } next || next.ToolId != StepTool || !JsonNode.DeepEquals(next.Arguments, args)))
                throw new InvalidOperationException("The saved preparation no longer matches this checkout.");
            var reviewed = choices[id];
            await validate(ct).ConfigureAwait(false);
            progress("running", index + 1, ids.Length);
            var invocation = Guid.NewGuid();
            var invocationId = invocation.ToString("N");
            var label = SwarmCore.Abstractions.Security.CredentialPatterns.Scrub(
                reviewed.Candidate.Purpose + " (" + reviewed.Candidate.SourcePath + ")", "[redacted]");
            if (label.Length > 160 || label.Any(char.IsControl)) label = reviewed.Candidate.Purpose.ToString();
            await runtime.BeforeDispatchAsync(invocationId, ct, invocation, label).ConfigureAwait(false);
            var ended = await run(reviewed, invocation, ct).ConfigureAwait(false);
            var exact = ended.Kind == BackgroundShellKind.ProjectCommand && ended.Owner == binding.TaskId &&
                ended.Status == BackgroundShellStatus.Exited && ended.EndedUtc.HasValue && ended.ProjectInvocation == invocation &&
                string.Equals(ended.WorkingDirectory, reviewed.RequireCurrentDirectory(binding),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            if (!exact) throw new InvalidOperationException("The command outcome needs inspection before this preparation can run again.");
            proof = reviewed.Candidate.Purpose == ProjectCommandPurpose.Test ? ended.TestEvidence : null;
            var passed = ended.ExitCode == 0 && (reviewed.Candidate.Purpose != ProjectCommandPurpose.Test ||
                ValidReport(proof, reviewed, invocation, ended.WorkingDirectory));
            await runtime.RecordAsync(new(StepTool, args, null, !passed, true, true, HostCompletionVerified: passed,
                OutcomeUncertain: !passed, InvocationId: invocationId)
            {
                EffectInspection = passed && proof is not null ? new(Contract, CheckoutPreparationIdentity.Hash(new { id, invocation,
                    ended.ExitCode, proof.RawReportSha256, proof.Command, proof.Source, proof.Counts }), proof.FinishedUtc)
                    { SafetyFingerprint = invocationId, PreconditionsFingerprint = proof.Source?.ContentSha256 } : null
            }, ct).ConfigureAwait(false);
            if (!passed)
            {
                throw new InvalidOperationException("The command did not produce the required evidence. Inspect its effects before running it again.");
            }
        }
        progress("checking", ids.Length, ids.Length);
        await validate(ct).ConfigureAwait(false);
        var now = await CodingTestEvidenceSource.TryCaptureAsync(binding.WorkingDirectory, ct, commandDirectory: proof!.Command!.WorkingDirectory).ConfigureAwait(false);
        if (now is null || proof.Source != now || await runtime.TryCompleteAsync(ct).ConfigureAwait(false) is null)
            throw new InvalidOperationException("The checkout changed or its completed test evidence could not be verified.");
        await validate(ct).ConfigureAwait(false);
        var revision = context.ExportPendingCandidate()?.TargetRevisionId;
        if (!await context.AcceptAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("The saved preparation changed during verification.");
        return new(replay, revision ?? throw new InvalidDataException("The verified revision is unavailable."), ids, proof,
            proposal.StartingLane, proposal.ActualLane) { StartingRoute = startingRoute, ActualRoute = actualRoute };
    }

    public static bool Eligible(TaskProjectCommandRevision c)
    {
        if (c.Revision < 1 || c.RequiresSave || c.Candidate.Purpose is not (ProjectCommandPurpose.Build or ProjectCommandPurpose.Test)
            || c.Candidate.Purpose == ProjectCommandPurpose.Test && c.Definition.ExpectedEvidence == ProjectCommandExpectedEvidence.ProcessExit
            || c.Candidate.Purpose == ProjectCommandPurpose.Build && c.Definition.ExpectedEvidence != ProjectCommandExpectedEvidence.ProcessExit) return false;
        // An already-reviewed build/test can be reused, but setup itself never adds a restore or an install.
        var executable = Path.GetFileName(c.Definition.Executable);
        if (Path.HasExtension(executable) && !(OperatingSystem.IsWindows() && Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))) return false;
        var name = Path.GetFileNameWithoutExtension(executable).ToLowerInvariant();
        var args = c.Definition.Arguments;
        var build = c.Candidate.Purpose == ProjectCommandPurpose.Build;
        if (name == "dotnet")
        {
            if (args.Count < 2 || args[0] != (build ? "build" : "test") || !args.Contains("--no-restore", StringComparer.Ordinal)) return false;
            for (var i = 1; i < args.Count; i++)
            {
                if (args[i] is "--no-restore" or "--no-build" or "--nologo" || LocalFile(args[i], ".csproj")) continue;
                if (args[i] == "--logger" && ++i < args.Count && args[i] == "trx;LogFileName=" + CodingAcceptanceCommand.ReportPathPlaceholder) continue;
                return false;
            }
            return true;
        }
        if (name is "python" or "python3")
            return build ? args.SequenceEqual(["-m", "build", "--no-isolation"]) :
                args.SequenceEqual(["-m", "pytest", "--junitxml=" + CodingAcceptanceCommand.ReportPathPlaceholder]);
        if (name != "node") return false;
        static bool Script(string value) => LocalFile(value, ".js", ".cjs", ".mjs");
        if (build) return args.Count == 1 && Script(args[0]);
        return args.Contains("--test", StringComparer.Ordinal) && args.Contains("--test-reporter=junit", StringComparer.Ordinal)
            && args.Contains("--test-reporter-destination=" + CodingAcceptanceCommand.ReportPathPlaceholder, StringComparer.Ordinal)
            && args.All(a => a is "--test" or "--test-reporter=junit" || a == "--test-reporter-destination=" + CodingAcceptanceCommand.ReportPathPlaceholder || Script(a));
    }

    private static bool LocalFile(string value, params string[] extensions) =>
        value.Length is > 0 and < 500 && !value.StartsWith('-') && !Path.IsPathRooted(value) && !value.Contains(':')
        && !value.Split('/', '\\').Any(part => part is ".." or ".git" or "")
        && extensions.Contains(Path.GetExtension(value), StringComparer.OrdinalIgnoreCase);

    private static AgentProcedurePlannerRoute? SafeRoute(AgentProcedurePlannerRoute? route) => route is not null &&
        new[] { route.Lane, route.Provider, route.Model }.All(s => !string.IsNullOrWhiteSpace(s) && s.Length <= 160 && !s.Any(char.IsControl)
            && SwarmCore.Abstractions.Security.CredentialPatterns.Scrub(s, "[redacted]") == s) ? route : null;

    private static bool ValidReport(CodingTestEvidence? report, TaskProjectCommandRevision reviewed, Guid invocation, string cwd)
        => report is { Status: CodingTestRunStatus.Passed, Counts: { Executed: > 0, Passed: > 0, Failed: 0, Errors: 0 },
            Source: not null, Command: not null, RawReportSha256.Length: 64 } && report.RawReportSha256.All(Uri.IsHexDigit)
            && report.RunId == invocation && report.ReportKind == reviewed.Definition.Check(reviewed.Candidate.DisplayName).ReportKind
            && report.Source == report.SourceAfter && report.Command.WorkingDirectory == cwd && report.Command.Executable == reviewed.Definition.Executable
            && report.Command.Arguments.SequenceEqual(reviewed.Definition.Arguments, StringComparer.Ordinal);
}
