using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Continual;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Tests;

public sealed class CodingGoalAuditCheckpointTests
{
    [Fact]
    public async Task Auditor_outage_advances_only_audit_counter_and_reuses_exact_checkpoint_without_second_execution()
    {
        var store = new InMemoryContinualObjectiveStore();
        var business = new Business();
        var auditor = new TransientAuditor();
        var goals = new CodingGoalOrchestrator(business, new CodingStore(store), auditor, options: new()
        {
            VerificationRetryDelay = TimeSpan.FromMilliseconds(1), BaseRetryDelay = TimeSpan.FromMilliseconds(1),
            MaximumRetryDelay = TimeSpan.FromMilliseconds(2), PollInterval = TimeSpan.FromMilliseconds(1),
        });
        var request = new CodingTurnRequest { ConversationId = "same-checkpoint", UserMessage = "Build and verify the requested result",
            CommunicationScope = AgentCommunicationScope.UserRequested("fixture") };
        var started = await goals.StartAsync(request);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var _ in goals.RunAsync(request, started.Id, deadline.Token)) { }
        var final = (await store.GetAsync(started.Id))!;
        Assert.Equal(ContinualObjectiveStatus.Completed, final.Status);
        Assert.Equal(2, final.AttemptCount);
        Assert.Equal(1, business.Calls);
        Assert.Equal(2, auditor.Calls);
        Assert.All(final.Receipts, receipt => Assert.Equal(1, receipt.Attempt));
        Assert.Equal(1, final.VerificationCandidate!.ExecutionAttempt);
        Assert.True(ContinualVerificationCandidatePolicy.Matches(final, final.LastOutput!));
        Assert.Equal([1, 1], auditor.AuditedAttempts);
    }

    private sealed class Business : ICodingTurnOrchestrator
    {
        public int Calls;
        public IReadOnlyList<CodingLane> Lanes => [];
        public CodingLane? ResolveLane(string? name) => null;
        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Calls++; ct.ThrowIfCancellationRequested();
            yield return new ToolCallStarted(request.ConversationId,"write","fixture.write",new JsonObject()) { SideEffect = ToolSideEffect.WritesLocal };
            yield return new ToolCallCompleted(request.ConversationId,"write","fixture.write","Saved exactly once",false,TimeSpan.Zero) { SideEffect = ToolSideEffect.WritesLocal };
            yield return new ToolCallStarted(request.ConversationId,"read","fixture.read",new JsonObject()) { SideEffect = ToolSideEffect.ReadOnly };
            yield return new ToolCallCompleted(request.ConversationId,"read","fixture.read","Complete current result body and verification proof",false,TimeSpan.Zero) { SideEffect = ToolSideEffect.ReadOnly };
            await Task.CompletedTask;
            yield return new TurnCompleted(request.ConversationId,"The requested result is present and verified by readback.",TimeSpan.Zero);
        }
    }
    private sealed class TransientAuditor : IContinualObjectiveAcceptanceService
    {
        public int Calls;
        public List<int> AuditedAttempts { get; } = [];
        public Task<ContinualAcceptanceVerdict> EvaluateAsync(ContinualAcceptanceRequest request, CancellationToken ct = default)
        {
            Calls++; AuditedAttempts.Add(request.Receipts.Single(r=>r.ToolCallId=="read").Attempt);
            return Task.FromResult(Calls == 1 ? new ContinualAcceptanceVerdict(ContinualAcceptanceOutcome.VerificationUnavailable,
                "Auditor temporarily unavailable; retain the exact result.") { EvaluationUnavailable=true } : ContinualAcceptanceVerdict.Delivered);
        }
    }
    private sealed class CodingStore(InMemoryContinualObjectiveStore inner) : ICodingGoalStore
    {
        public bool SupportsRetainedVerificationCandidates => true;
        public Task<bool> SaveVerificationCandidateAsync(Guid id,string lease,string output,DateTimeOffset at,CancellationToken ct=default)=>inner.SaveVerificationCandidateAsync(id,lease,output,at,ct);
        public Task<ContinualObjectiveSnapshot> CreateOrJoinAsync(ContinualObjectiveStart start,DateTimeOffset now,CancellationToken ct=default)=>inner.CreateOrJoinAsync(start,now,ct);
        public Task<ContinualObjectiveSnapshot?> GetAsync(Guid id,CancellationToken ct=default)=>inner.GetAsync(id,ct);
        public Task<ContinualObjectiveSnapshot?> GetLatestForConversationAsync(string partition,string conversation,CancellationToken ct=default)=>inner.GetLatestForConversationAsync(partition,conversation,ct);
        public Task<IReadOnlyList<ContinualObjectiveSnapshot>> GetDueAsync(DateTimeOffset now,int take,CancellationToken ct=default)=>inner.GetDueAsync(now,take,ct);
        public Task<ContinualObjectiveLease?> TryClaimAsync(Guid id,long version,string owner,DateTimeOffset now,DateTimeOffset until,CancellationToken ct=default)=>inner.TryClaimAsync(id,version,owner,now,until,ct);
        public Task<bool> HeartbeatAsync(Guid id,string lease,DateTimeOffset now,DateTimeOffset until,CancellationToken ct=default)=>inner.HeartbeatAsync(id,lease,now,until,ct);
        public Task<bool> UpsertReceiptAsync(Guid id,string lease,ContinualToolReceipt receipt,CancellationToken ct=default)=>inner.UpsertReceiptAsync(id,lease,receipt,ct);
        public Task<bool> RecordProgressAsync(Guid id,string lease,long sequence,string? tool,string status,DateTimeOffset at,CancellationToken ct=default)=>inner.RecordProgressAsync(id,lease,sequence,tool,status,at,ct);
        public Task<bool> ApplyTransitionAsync(Guid id,string lease,ContinualObjectiveTransition transition,CancellationToken ct=default)=>inner.ApplyTransitionAsync(id,lease,transition,ct);
        public Task<bool> TryStopAsync(Guid id,long version,string reason,DateTimeOffset now,CancellationToken ct=default)=>inner.TryStopAsync(id,version,reason,now,ct);
        public Task<bool> ControlAsync(Guid id,long version,CodingGoalControl control,DateTimeOffset now,CancellationToken ct=default)=>throw new InvalidOperationException("The checkpoint test must never manufacture a user control.");
        public Task<bool> UpdateAsync(Guid id,long version,string objective,DateTimeOffset now,CancellationToken ct=default,IReadOnlyList<SwarmCore.Coding.Files.CodingAttachment>? attachments=null)=>throw new InvalidOperationException();
        public Task<bool> HoldAsync(Guid id,long version,string reason,DateTimeOffset now,CancellationToken ct=default)=>throw new InvalidOperationException();
        public Task<bool> ReconcileAsync(Guid id,string lease,string evidence,DateTimeOffset now,CancellationToken ct=default)=>throw new InvalidOperationException();
        public Task DeleteConversationAsync(string conversation,CancellationToken ct=default)=>throw new InvalidOperationException();
    }
}
