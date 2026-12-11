using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Continual;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Routing;
using Xunit;

namespace SwarmCore.Coding.Tests;

public sealed class GoalVerificationLoopTests
{
    private static ContinualObjectiveSnapshot BaseSnapshot(params ContinualToolReceipt[] receipts) => new()
    {
        Id = Guid.NewGuid(),
        PartitionKey = CodingGoalOrchestrator.Partition,
        Surface = "coding-goal",
        IdempotencyKey = Guid.NewGuid().ToString("N"),
        ConversationId = "goal-loop-test",
        ExecutorKey = CodingGoalOrchestrator.ExecutorKey,
        ObjectiveText = "Fix the bug in Foo.cs",
        ObjectiveSummary = "Fix the bug in Foo.cs",
        Authority = ContinualObjectiveAuthority.UserRequested("test"),
        Receipts = receipts,
    };

    private static ContinualToolReceipt Receipt(Guid goalId, int attempt, int seq, string toolName, ContinualSideEffectClass sideEffect,
        ContinualReceiptResolution? resolution = null)
        => new(goalId, attempt, seq, $"call-{attempt}-{seq}", toolName, ContinualToolReceiptState.Completed,
            sideEffect, "{}", "ok", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
        {
            HostResolution = resolution,
        };

    [Fact]
    public void Assess_DoesNotTriggerUnderNudgeThreshold_AndTriggersAtFourAndSix()
    {
        var id = Guid.NewGuid();
        var three = BaseSnapshot(
            Receipt(id, 1, 1, "grep", ContinualSideEffectClass.ReadOnly),
            Receipt(id, 2, 2, "fs.read_file", ContinualSideEffectClass.ReadOnly),
            Receipt(id, 3, 3, "git.status", ContinualSideEffectClass.ReadOnly));

        var a3 = GoalVerificationLoopPolicy.Assess(three);
        Assert.False(a3.IsLooping);
        Assert.False(a3.ShouldParkForAttention);
        Assert.Equal(3, a3.ConsecutiveNonMutatingAttempts);

        var four = three with
        {
            Receipts = [.. three.Receipts, Receipt(id, 4, 4, "git.diff", ContinualSideEffectClass.ReadOnly), Receipt(id, 4, 5, "shell.exec", ContinualSideEffectClass.Exec)]
        };
        var a4 = GoalVerificationLoopPolicy.Assess(four);
        Assert.True(a4.IsLooping);
        Assert.False(a4.ShouldParkForAttention);
        Assert.Equal(4, a4.ConsecutiveNonMutatingAttempts);
        Assert.Equal(5, a4.NonMutatingToolCallsInStreak);
        Assert.Contains("Verification loop guard", a4.ContinuationGuidance);

        var six = four with
        {
            Receipts = [.. four.Receipts, Receipt(id, 5, 6, "grep", ContinualSideEffectClass.ReadOnly), Receipt(id, 6, 7, "fs.read_file", ContinualSideEffectClass.ReadOnly)]
        };
        var a6 = GoalVerificationLoopPolicy.Assess(six);
        Assert.True(a6.IsLooping);
        Assert.True(a6.ShouldParkForAttention);
        Assert.Equal(6, a6.ConsecutiveNonMutatingAttempts);
        Assert.Contains("6 consecutive non-mutating verification attempts", a6.AttentionReason);
    }

    [Fact]
    public void Assess_ResetsStreakOnMutatingReceiptOrHostResolutionProof()
    {
        var id = Guid.NewGuid();
        var mutated = BaseSnapshot(
            Receipt(id, 1, 1, "grep", ContinualSideEffectClass.ReadOnly),
            Receipt(id, 2, 2, "code.edit_file", ContinualSideEffectClass.WritesLocal),
            Receipt(id, 3, 3, "git.diff", ContinualSideEffectClass.ReadOnly),
            Receipt(id, 4, 4, "git.status", ContinualSideEffectClass.ReadOnly));

        var afterMut = GoalVerificationLoopPolicy.Assess(mutated);
        Assert.False(afterMut.IsLooping);
        Assert.Equal(2, afterMut.ConsecutiveNonMutatingAttempts);

        // Host recovery proof observed in attempt 3 stops streak counting at attempt 3.
        var resolution = new ContinualReceiptResolution(
            id, 1, "call-1-1", "fp", ContinualReceiptResolutionOutcome.KnownOutcome, "inspector", "verified",
            [new ContinualReceiptObservationBinding(3, "call-3-3", "obs-fp")],
            DateTimeOffset.UtcNow);
        var resolved = BaseSnapshot(
            Receipt(id, 1, 1, "shell.exec", ContinualSideEffectClass.Exec, resolution),
            Receipt(id, 2, 2, "grep", ContinualSideEffectClass.ReadOnly),
            Receipt(id, 3, 3, "fs.read_file", ContinualSideEffectClass.ReadOnly),
            Receipt(id, 4, 4, "git.status", ContinualSideEffectClass.ReadOnly));

        var afterProof = GoalVerificationLoopPolicy.Assess(resolved);
        Assert.False(afterProof.IsLooping);
        Assert.Equal(1, afterProof.ConsecutiveNonMutatingAttempts);
    }

    [Fact]
    public void Assess_ResetsStreakOnExecWithObservedWorkspaceChangeAndAfterUserResume()
    {
        var id = Guid.NewGuid();
        var shellEdited = Receipt(id, 2, 2, "shell.exec", ContinualSideEffectClass.Exec) with
        {
            WorkspaceChangeObserved = true,
        };
        var withShellChange = BaseSnapshot(
            Receipt(id, 1, 1, "grep", ContinualSideEffectClass.ReadOnly),
            shellEdited,
            Receipt(id, 3, 3, "git.status", ContinualSideEffectClass.ReadOnly));

        var assessed = GoalVerificationLoopPolicy.Assess(withShellChange);
        Assert.False(assessed.IsLooping);
        Assert.Equal(1, assessed.ConsecutiveNonMutatingAttempts);

        // After 6 read-only attempts, resuming clears the prior streak at RepairObservationAfterAttempt.
        var resumePayload = System.Text.Json.JsonSerializer.Serialize(new CodingGoalPayload([], null)
        {
            LastUserControl = new CodingGoalUserControl(id, CodingGoalControl.Resume, DateTimeOffset.UtcNow, 2,
                ContinualObjectiveStatus.AttentionRequired, ContinualObjectiveStatus.RetryScheduled),
            RepairObservationAfterAttempt = 6,
        });
        var resumed = BaseSnapshot(
            Receipt(id, 1, 1, "grep", ContinualSideEffectClass.ReadOnly),
            Receipt(id, 2, 2, "grep", ContinualSideEffectClass.ReadOnly),
            Receipt(id, 3, 3, "grep", ContinualSideEffectClass.ReadOnly),
            Receipt(id, 4, 4, "grep", ContinualSideEffectClass.ReadOnly),
            Receipt(id, 5, 5, "grep", ContinualSideEffectClass.ReadOnly),
            Receipt(id, 6, 6, "grep", ContinualSideEffectClass.ReadOnly),
            Receipt(id, 7, 7, "git.status", ContinualSideEffectClass.ReadOnly)) with
        {
            ExecutorPayloadJson = resumePayload,
        };

        var afterResume = GoalVerificationLoopPolicy.Assess(resumed);
        Assert.False(afterResume.IsLooping);
        Assert.False(afterResume.ShouldParkForAttention);
        Assert.Equal(1, afterResume.ConsecutiveNonMutatingAttempts);
    }

    [Fact]
    public async Task Orchestrator_InjectsLoopGuidanceAtFourAttempts_AndParksAtSixWithoutChangingObjectiveText()
    {
        var store = new InMemoryContinualObjectiveStore();
        var inner = new ReadOnlyLoopOrchestrator();
        var acceptance = new AlwaysRetryAcceptance();
        var goals = new CodingGoalOrchestrator(inner, new CodingStore(store), acceptance, options: new()
        {
            VerificationRetryDelay = TimeSpan.FromMilliseconds(1),
            BaseRetryDelay = TimeSpan.FromMilliseconds(1),
            MaximumRetryDelay = TimeSpan.FromMilliseconds(2),
            PollInterval = TimeSpan.FromMilliseconds(1),
        });

        var request = new CodingTurnRequest
        {
            ConversationId = "goal-loop-e2e",
            UserMessage = "Update Foo.cs and verify it",
            CommunicationScope = AgentCommunicationScope.UserRequested("test"),
        };

        var started = await goals.StartAsync(request);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var _ in goals.RunAsync(request, started.Id, deadline.Token)) { }

        var final = (await store.GetAsync(started.Id))!;
        Assert.Equal(ContinualObjectiveStatus.WaitingForInput, final.Status);
        Assert.Equal("Update Foo.cs and verify it", final.ObjectiveText);
        Assert.Equal(6, inner.Prompts.Count);

        // Attempts 1..4 do not have the loop guard; attempts 5 and 6 have the nudge.
        Assert.DoesNotContain("Verification loop guard", inner.Prompts[3]);
        Assert.Contains("Verification loop guard", inner.Prompts[4]);
        Assert.Contains("6 consecutive non-mutating verification attempts", final.LastFailure);
    }

    private sealed class ReadOnlyLoopOrchestrator : ICodingTurnOrchestrator
    {
        public List<string> Prompts { get; } = [];
        public IReadOnlyList<CodingLane> Lanes => [];
        public CodingLane? ResolveLane(string? name) => null;

        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Prompts.Add(request.UserMessage);
            var callId = "read-" + Prompts.Count;
            yield return new ToolCallStarted(request.ConversationId, callId, "fs.read_file", new JsonObject { ["attempt"] = Prompts.Count })
            { SideEffect = ToolSideEffect.ReadOnly };
            yield return new ToolCallCompleted(request.ConversationId, callId, "fs.read_file", $"checked #{Prompts.Count}", false, TimeSpan.Zero)
            { SideEffect = ToolSideEffect.ReadOnly };
            await Task.CompletedTask;
            yield return new TurnCompleted(request.ConversationId, $"Still checking #{Prompts.Count}", TimeSpan.Zero);
        }
    }

    private sealed class AlwaysRetryAcceptance : IContinualObjectiveAcceptanceService
    {
        public Task<ContinualAcceptanceVerdict> EvaluateAsync(ContinualAcceptanceRequest request, CancellationToken ct = default)
            => Task.FromResult(new ContinualAcceptanceVerdict(ContinualAcceptanceOutcome.Retry, "No edit made yet."));
    }

    private sealed class CodingStore(InMemoryContinualObjectiveStore inner) : ICodingGoalStore
    {
        public bool SupportsRetainedVerificationCandidates => true;
        public Task<bool> SaveVerificationCandidateAsync(Guid id, string lease, string output, DateTimeOffset at, CancellationToken ct = default) => inner.SaveVerificationCandidateAsync(id, lease, output, at, ct);
        public Task<ContinualObjectiveSnapshot> CreateOrJoinAsync(ContinualObjectiveStart start, DateTimeOffset now, CancellationToken ct = default) => inner.CreateOrJoinAsync(start, now, ct);
        public Task<ContinualObjectiveSnapshot?> GetAsync(Guid id, CancellationToken ct = default) => inner.GetAsync(id, ct);
        public Task<ContinualObjectiveSnapshot?> GetLatestForConversationAsync(string partition, string conversation, CancellationToken ct = default) => inner.GetLatestForConversationAsync(partition, conversation, ct);
        public Task<IReadOnlyList<ContinualObjectiveSnapshot>> GetDueAsync(DateTimeOffset now, int take, CancellationToken ct = default) => inner.GetDueAsync(now, take, ct);
        public Task<ContinualObjectiveLease?> TryClaimAsync(Guid id, long version, string owner, DateTimeOffset now, DateTimeOffset until, CancellationToken ct = default) => inner.TryClaimAsync(id, version, owner, now, until, ct);
        public Task<bool> HeartbeatAsync(Guid id, string lease, DateTimeOffset now, DateTimeOffset until, CancellationToken ct = default) => inner.HeartbeatAsync(id, lease, now, until, ct);
        public Task<bool> UpsertReceiptAsync(Guid id, string lease, ContinualToolReceipt receipt, CancellationToken ct = default) => inner.UpsertReceiptAsync(id, lease, receipt, ct);
        public Task<bool> RecordProgressAsync(Guid id, string lease, long sequence, string? tool, string status, DateTimeOffset at, CancellationToken ct = default) => inner.RecordProgressAsync(id, lease, sequence, tool, status, at, ct);
        public Task<bool> ApplyTransitionAsync(Guid id, string lease, ContinualObjectiveTransition transition, CancellationToken ct = default) => inner.ApplyTransitionAsync(id, lease, transition, ct);
        public Task<bool> TryStopAsync(Guid id, long version, string reason, DateTimeOffset now, CancellationToken ct = default) => inner.TryStopAsync(id, version, reason, now, ct);
        public Task<bool> ControlAsync(Guid id, long version, CodingGoalControl control, DateTimeOffset now, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> UpdateAsync(Guid id, long version, string objective, DateTimeOffset now, CancellationToken ct = default, IReadOnlyList<SwarmCore.Coding.Files.CodingAttachment>? attachments = null) => throw new NotSupportedException();
        public Task<bool> HoldAsync(Guid id, long version, string reason, DateTimeOffset now, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> ReconcileAsync(Guid id, string lease, string evidence, DateTimeOffset now, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteConversationAsync(string conversation, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
