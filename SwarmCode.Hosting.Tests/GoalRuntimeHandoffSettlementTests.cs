using System.Reflection;
using SwarmCode.Hosting.Goals;
using SwarmCore.Agent.Continual;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Routing;

namespace SwarmCode.Hosting.Tests;

public sealed class GoalRuntimeHandoffSettlementTests : TempDirTest
{
    [Theory]
    [InlineData(null, null, "none", true)]
    [InlineData(null, null, "expired", true)]
    [InlineData(null, "owner", "none", false)]
    [InlineData(null, null, "live", false)]
    [InlineData(null, "owner", "live", false)]
    [InlineData(null, "owner", "expired", false)]
    [InlineData("token", null, "none", false)]
    public async Task Only_a_fully_settled_lease_can_transfer_to_the_runtime_host(
        string? token, string? owner, string expiry, bool shouldYield)
    {
        var inner = new NoExecution();
        var store = new FileCodingGoalStore(Paths);
        var request = SwarmCodeTurnPolicy.Apply(new()
        {
            ConversationId = "settlement-fixture", UserMessage = "Inspect the retained synthetic result",
        }, CodingPermissionPolicy.AutoNoRules, "test");
        var initial = await new CodingGoalOrchestrator(inner, store, new NoAcceptance()).StartAsync(request);
        var now = DateTimeOffset.UtcNow;
        var proxy = DispatchProxy.Create<ICodingGoalStore, SettlementReadback>();
        var readback = (SettlementReadback)(object)proxy;
        readback.Goal = initial with
        {
            Status = ContinualObjectiveStatus.RetryScheduled,
            NextAttemptAtUtc = now.AddHours(2),
            LeaseToken = token, LeaseOwner = owner,
            LeaseExpiresAtUtc = expiry == "live" ? now.AddHours(1) : expiry == "expired" ? now.AddHours(-1) : null,
        };
        var handoff = new AcceptHandoff();
        var orchestrator = new CodingGoalOrchestrator(inner, proxy, new NoAcceptance(),
            options: new() { PollInterval = TimeSpan.FromMilliseconds(1) }, runtimeHandoff: handoff);
        var events = new List<TurnEvent>();
        await foreach (var evt in orchestrator.RunAsync(request, initial.Id)) events.Add(evt);

        Assert.Equal(shouldYield ? 1 : 0, handoff.Calls);
        Assert.Equal(shouldYield ? 1 : 0, events.OfType<CodingGoalRuntimeYielded>().Count());
        // The rejected readback ends normally at its next paused observation, without a
        // claim, engine execution, cancellation, or a synthesized persistence/control write.
        Assert.Equal(shouldYield ? 3 : 4, readback.Reads);
        var saved = (await store.GetAsync(initial.Id))!;
        Assert.Equal(initial.Version, saved.Version);
        Assert.Equal(0, saved.AttemptCount);
        Assert.Empty(saved.Receipts);
    }

    public class SettlementReadback : DispatchProxy
    {
        public ContinualObjectiveSnapshot Goal { get; set; } = null!;
        public int Reads;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(ICodingGoalStore.GetAsync))
                throw new InvalidOperationException("The settlement boundary must not claim or write: " + method?.Name);
            var read = Interlocked.Increment(ref Reads);
            // The initial reads admit the stream and restore its route before the pre-claim boundary.
            // A later observation ends the rejected stream normally rather than cancelling it.
            return Task.FromResult<ContinualObjectiveSnapshot?>(read <= 3 ? Goal
                : Goal with { Status = ContinualObjectiveStatus.Paused });
        }
    }

    private sealed class AcceptHandoff : ICodingGoalRuntimeHandoff
    {
        public int Calls;
        public bool TryYield(CodingTurnRequest request, ContinualObjectiveSnapshot settledGoal)
        { Calls++; return true; }
    }
    private sealed class NoAcceptance : IContinualObjectiveAcceptanceService
    {
        public Task<ContinualAcceptanceVerdict> EvaluateAsync(ContinualAcceptanceRequest request, CancellationToken ct = default)
            => throw new InvalidOperationException("No attempt may reach acceptance.");
    }
    private sealed class NoExecution : ICodingTurnOrchestrator
    {
        public IReadOnlyList<CodingLane> Lanes => [];
        public CodingLane? ResolveLane(string? name) => null;
        public IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, CancellationToken ct = default)
            => throw new InvalidOperationException("No attempt may execute.");
    }
}
