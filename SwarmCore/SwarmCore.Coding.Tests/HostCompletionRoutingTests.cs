using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Tests;

public sealed class HostCompletionRoutingTests
{
    private sealed class Barrier : IHostToolCompletionBarrier
    {
        public bool IsBarrier(string tool) => true;
        public Task<HostToolCompletionDecision> WaitAsync(string id, CancellationToken ct) => throw new InvalidOperationException("No actual tools in this routing check.");
    }
    private sealed class Runner : IAgentTurnRunner
    {
        public List<AgentTurnRequest> Seen = [];
        public async IAsyncEnumerable<TurnEvent> RunAsync(AgentTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        { Seen.Add(request); yield return new TurnCompleted(request.ConversationId, "The saved result was verified by the host contract.", TimeSpan.Zero); await Task.CompletedTask; }
    }
    private sealed class RequiredCheck : ICodingAcceptanceVerifier
    {
        public int Calls;
        public Task<CodingAcceptanceResult> VerifyAsync(CodingAcceptanceContext context, CancellationToken ct = default)
            => Task.FromResult(++Calls == 1 ? new CodingAcceptanceResult(CodingAcceptanceStatus.Failed, "Required check failed", [])
                : new(CodingAcceptanceStatus.Passed, "Required check passed", []));
    }
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task BoundCompletionRetainsFailedRequiredChecksWithoutStartingAnotherRepairModel(bool bound, int expectedCalls)
    {
        var runner = new Runner(); var verifier = new RequiredCheck(); var services = new ServiceCollection();
        services.AddSingleton(new AgentConversationExecutionGate()); services.AddSingleton<IAgentTurnRunner>(runner);
        services.AddSingleton<ICodingAcceptanceVerifier>(verifier);
        var harness = TestOrchestrator.Create(services,
            new() { Lanes = [new("subscription", "CodexCli", "codex-cli:chosen")] },
            new() { Acceptance = new() { MaxRepairAttempts = 1 } }, out var provider);
        using (provider)
        {
            var barrier = bound ? new Barrier() : null;
            var request = new CodingTurnRequest { ConversationId = "host-completion-routing", UserMessage = "Save the exact result",
                CommunicationScope = AgentCommunicationScope.UserRequested("fixture"), HostCompletionBarrier = barrier,
                AllowHandOff = false, DisableRouteFallback = true };
            if (bound) Assert.False(CodingLaneRequestFactory.AllowsNativeScope(request));
            var events = new List<TurnEvent>(); await foreach (var item in harness.RunAsync(request)) events.Add(item);
            Assert.Equal(expectedCalls, runner.Seen.Count); Assert.Equal(expectedCalls, verifier.Calls);
            Assert.All(runner.Seen, item => { Assert.Same(barrier, item.HostCompletionBarrier); Assert.Equal("CodexCli", item.ProviderOverride); });
            Assert.Equal(bound ? CodingAcceptanceStatus.Failed : CodingAcceptanceStatus.Passed,
                events.OfType<CodingAcceptanceEvaluated>().Last().Result.Status);
        }
    }
}
