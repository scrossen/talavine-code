using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Continual;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Goals;

internal sealed class CodingGoalHostCompletionVerifier(ICodingGoalStore store, ICodingGoalRequestPolicy? policy,
    IGoalMailbox? mailbox, IReadOnlyList<ICodingGoalHostCompletionContract> contracts,
    CodingTurnRequest original, TimeProvider time, bool enabled)
{
    private const string ObservationTool = "host.completion-contract";
    private bool _bound;
    public bool IsBound => _bound;
    public string? DeniedReason { get; private set; }
    public async Task<CodingGoalHostCompletionBarrier?> BindAsync(ContinualObjectiveSnapshot goal, CancellationToken ct)
    {
        DeniedReason = null;
        if (!enabled || goal.Mission is not null) return null;
        var applicable = new List<string>();
        foreach (var contract in contracts)
            if (await contract.AppliesAsync(goal, ct).ConfigureAwait(false)) applicable.Add(contract.TriggerToolId);
        _bound = applicable.Count > 0;
        return !_bound ? null : new(applicable);
    }

    public async Task<HostToolCompletionDecision> CheckAsync(Guid id, string lease, ContinualToolReceipt observed, CancellationToken ct)
    {
        try
        {
            var current = await store.GetAsync(id, ct).ConfigureAwait(false);
            if (current is null || !Live(current, lease)) return Held();
            foreach (var contract in contracts.Where(item => item.TriggerToolId == observed.ToolName))
            {
                var evidence = await VerifyAsync(current, observed, contract, ct).ConfigureAwait(false);
                if (evidence is not null)
                {
                    // A durable host observation binds retained audit/restart to this contract. It is
                    // never sufficient proof by itself: acceptance always re-runs the owning contract.
                    var after = await store.GetAsync(id, ct).ConfigureAwait(false);
                    if (after is null || !Live(after, lease)) return Held();
                    var reference = JsonSerializer.Serialize(new { evidence.ContractId, evidence.EvidenceHash,
                        TriggerAttempt = observed.Attempt, TriggerCallId = observed.ToolCallId });
                    var callId = "host-completion-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reference)));
                    if (!await store.UpsertReceiptAsync(id, lease, new(id, after.AttemptCount, after.LastEventSequence + 1,
                        callId, ObservationTool, ContinualToolReceiptState.Completed, ContinualSideEffectClass.ReadOnly,
                        reference, evidence.Summary, false, time.GetUtcNow(), time.GetUtcNow())
                        { WasDispatched = false, RecoveryJson = "{\"kind\":\"host-completion-contract.v1\"}" }, ct).ConfigureAwait(false)) return Held();
                    return new(true, evidence.Summary);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* A failed proof never permits further producer dispatch or claims completion. */ }
        return Held();
    }

    public async Task<ContinualAcceptanceVerdict?> AcceptAsync(ContinualAcceptanceRequest request, CancellationToken ct)
    {
        if (!enabled || request.Objective is not { Mission: null } snapshot) return null;
        var applicable = new List<ICodingGoalHostCompletionContract>();
        foreach (var contract in contracts)
            if (await contract.AppliesAsync(snapshot, ct).ConfigureAwait(false)) applicable.Add(contract);
        if (applicable.Count == 0) return _bound || snapshot.Receipts.Any(item => item.ToolName == ObservationTool
            && item.State == ContinualToolReceiptState.Completed && !item.IsError) ? Unavailable() : null;
        try
        {
            var current = await store.GetAsync(snapshot.Id, ct).ConfigureAwait(false);
            if (current is null || snapshot.LeaseToken is not { } lease || !Live(current, lease)
                || current.VerificationCandidate?.Provenance != "execution-checkpoint"
                || !ContinualVerificationCandidatePolicy.Matches(current, request.FinalOutput)) return Unavailable();
            foreach (var contract in applicable)
            {
                foreach (var trigger in current.Receipts.Where(item => item.ToolName == contract.TriggerToolId).Reverse())
                {
                    var evidence = await VerifyAsync(current, trigger, contract, ct).ConfigureAwait(false);
                    if (evidence is not null && request.FinalOutput == evidence.Summary)
                        return new(ContinualAcceptanceOutcome.Delivered, evidence.Summary)
                        { HostCompletionReceiptsSha256 = ContinualVerificationCandidatePolicy.ReceiptHash(current) };
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        return Unavailable();
    }

    private async Task<CodingGoalHostCompletionEvidence?> VerifyAsync(ContinualObjectiveSnapshot current,
        ContinualToolReceipt observed, ICodingGoalHostCompletionContract contract, CancellationToken ct)
    {
        if (!enabled || current.Mission is not null || current.LeaseToken is not { } lease || !Live(current, lease)
            || current.VerificationCandidate is { Provenance: not "execution-checkpoint" }
            || current.Receipts.Any(item => ContinualReceiptResolutionPolicy.NeedsInspection(item, current.Receipts))) return null;
        var canonical = current.Receipts.SingleOrDefault(item => item.Attempt == observed.Attempt && item.ToolCallId == observed.ToolCallId);
        if (canonical is not { State: ContinualToolReceiptState.Completed, IsError: false, WasDispatched: true,
                SideEffect: ContinualSideEffectClass.ReadOnly } || canonical.ObjectiveId != current.Id
            || canonical.ToolName != contract.TriggerToolId || !await contract.AppliesAsync(current, ct).ConfigureAwait(false)) return null;
        var inspection = original with { GoalId = current.Id, GoalMessageLeaseToken = lease,
            AuthenticatedOriginalUserMessage = current.ObjectiveText, ReadOnlyInspection = true, PlanMode = true,
            ReviewOnly = true, AllowNativeLanes = false };
        if (policy is not null) inspection = await policy.PrepareAsync(inspection, ct).ConfigureAwait(false);
        if (inspection.CommunicationScope?.UserInitiated != true || original.HostToolsWithheld || inspection.HostToolsWithheld
            || UserToolUseRestriction.WithholdsAuthenticatedOriginal(current.ObjectiveText)) return null;
        var root = CodingGoalPayload.Read(current).RepositoryRoot;
        if (root is not null && (inspection.Workspace?.RepositoryRoot is not { } actual
            || !string.Equals(Path.GetFullPath(root), Path.GetFullPath(actual), OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))) return null;
        if (mailbox is IGoalWorkerAuthority authority
            && await authority.ToolsWithheldAsync(current.Id, current.ConversationId, lease, ct).ConfigureAwait(false)) return null;
        var baseline = Baseline(current);
        var proof = await contract.VerifyCompletionAsync(current, canonical, ct).ConfigureAwait(false);
        if (policy is not null) inspection = await policy.PrepareAsync(inspection, ct).ConfigureAwait(false);
        if (inspection.CommunicationScope?.UserInitiated != true || original.HostToolsWithheld || inspection.HostToolsWithheld
            || mailbox is IGoalWorkerAuthority afterAuthority
                && await afterAuthority.ToolsWithheldAsync(current.Id, current.ConversationId, lease, ct).ConfigureAwait(false)) return null;
        var after = await store.GetAsync(current.Id, ct).ConfigureAwait(false);
        if (proof is null || after is null || !Live(after, lease) || Baseline(after) != baseline
            || after.Receipts.Any(item => ContinualReceiptResolutionPolicy.NeedsInspection(item, after.Receipts))
            || proof.ContractId.Length is < 1 or > 200 || proof.EvidenceHash.Length != 64
            || proof.EvidenceHash.Any(character => !Uri.IsHexDigit(character)) || proof.Summary.Length is < 1 or > 2000) return null;
        return proof;
    }

    private bool Live(ContinualObjectiveSnapshot goal, string lease) => goal.Status == ContinualObjectiveStatus.InProgress
        && goal.LeaseToken == lease && goal.LeaseExpiresAtUtc > time.GetUtcNow()
        && goal.ConversationId == original.ConversationId && goal.ExecutorKey == CodingGoalOrchestrator.ExecutorKey;
    private static string Baseline(ContinualObjectiveSnapshot goal) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { goal.Id, goal.ConversationId, goal.ObjectiveText, goal.Authority, goal.ExecutorKey,
            goal.ExecutorPayloadJson, goal.Provider, goal.Model, goal.LeaseToken, goal.Receipts }))));
    private HostToolCompletionDecision Held()
    {
        DeniedReason = "The host could not verify the saved completion contract. Inspect its current work; no later tool was dispatched.";
        return new(false, DeniedReason);
    }
    private static ContinualAcceptanceVerdict Unavailable() => new(ContinualAcceptanceOutcome.VerificationUnavailable,
        "The current host completion proof is unavailable or changed. Retain the saved result; no action was repeated.") { EvaluationUnavailable = true };
}
