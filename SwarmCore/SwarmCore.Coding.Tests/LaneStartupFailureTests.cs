using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Tests;

public sealed class LaneStartupFailureTests
{
    [Theory]
    [InlineData("factory")]
    [InlineData("enumerator")]
    [InlineData("stream")]
    public async Task Provider_faults_continue_on_the_next_route(string failure)
    {
        var runner = new FaultingRunner(failure);
        var services = new ServiceCollection();
        services.AddSingleton<IAgentTurnRunner>(runner);
        var orchestrator = TestOrchestrator.Create(services, new()
        {
            Lanes = [new("chosen", "fixture", "first"), new("backup", "fixture", "second")],
        }, new(), out var provider);
        using (provider)
        {
            var events = new List<TurnEvent>();
            await foreach (var evt in orchestrator.RunAsync(new()
            {
                ConversationId = Guid.NewGuid().ToString("N"), UserMessage = "Finish the task",
                LaneName = "chosen", AllowHandOff = true,
            })) events.Add(evt);
            Assert.Equal(new[] { "first", "second" }, runner.Seen.Select(r => r.ModelOverride));
            Assert.True(runner.Seen[1].IsContinuation);
            Assert.Contains("Finish the task", runner.Seen[1].UserMessage);
            Assert.Single(events.OfType<CodingLaneHandOff>());
            Assert.Equal("Done", Assert.Single(events.OfType<TurnCompleted>()).FinalText);
            Assert.Empty(events.OfType<CodingLanesExhausted>());
        }
    }

    private sealed class FaultingRunner(string failure) : IAgentTurnRunner
    {
        public List<AgentTurnRequest> Seen { get; } = [];
        public IAsyncEnumerable<TurnEvent> RunAsync(AgentTurnRequest request, CancellationToken ct = default)
        {
            Seen.Add(request);
            if (request.ModelOverride == "first")
            {
                if (failure == "factory") throw new InvalidOperationException("Provider startup failed");
                if (failure == "enumerator") return new BrokenEnumerable();
            }
            return Stream(request, ct);
        }
        private static async IAsyncEnumerable<TurnEvent> Stream(AgentTurnRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            if (request.ModelOverride == "first") throw new IOException("Provider stream failed");
            yield return new TurnCompleted("done", "Done", TimeSpan.Zero);
        }
    }

    private sealed class BrokenEnumerable : IAsyncEnumerable<TurnEvent>
    {
        public IAsyncEnumerator<TurnEvent> GetAsyncEnumerator(CancellationToken ct = default)
            => throw new InvalidOperationException("Provider enumerator failed");
    }
}
