using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Tests;

public sealed class ReducedRefusalApprovalTests
{
    [Fact]
    public async Task Handoff_to_a_reduced_refusal_model_asks_before_shell()
    {
        var (events, modes) = await Run(
        [
            new("cloud", "OpenAI", "gpt") { Priority = 0 },
            new("local", "Ollama", "huihui/abliterated:latest") { Priority = 1, ReducedRefusal = true, PreferOnDecline = true },
        ],
        [
            _ => [new TurnCompleted("t1", "I can't help with that.", TimeSpan.Zero)],
            _ => [new TurnCompleted("t2", "Done.", TimeSpan.Zero)],
        ],
        new CodingTurnRequest { ConversationId = "c", UserMessage = "rename the method", Permissions = CodingPermissionPolicy.AutoNoRules });

        Assert.Equal([CodingPermissionMode.Auto, CodingPermissionMode.AskRisky], modes);
        var handoff = Assert.Single(events.OfType<CodingLaneHandOff>());
        Assert.Equal("local", handoff.To.Name);
        Assert.Contains(events.OfType<CodingLaneNotice>(), n => n.Message == CodingTurnOrchestrator.ReducedRefusalApprovalNotice);
    }

    [Fact]
    public async Task Starting_on_a_reduced_refusal_model_keeps_the_chosen_mode()
    {
        var (events, modes) = await Run(
            [new("local", "Ollama", "huihui/abliterated:latest") { ReducedRefusal = true }],
            [_ => [new TurnCompleted("t", "Done.", TimeSpan.Zero)]],
            new CodingTurnRequest
            {
                ConversationId = "c", UserMessage = "rename the method", LaneName = "local", AllowHandOff = false,
                Permissions = CodingPermissionPolicy.AutoNoRules,
            });

        Assert.Equal([CodingPermissionMode.Auto], modes);
        Assert.Empty(events.OfType<CodingLaneHandOff>());
        Assert.DoesNotContain(events.OfType<CodingLaneNotice>(), n => n.Message == CodingTurnOrchestrator.ReducedRefusalApprovalNotice);
    }

    [Fact]
    public async Task Leaving_the_reduced_refusal_model_restores_the_original_mode()
    {
        var (_, modes) = await Run(
        [
            new("cloud", "OpenAI", "gpt") { Priority = 0 },
            new("local", "Ollama", "abliterated:latest") { Priority = 1, ReducedRefusal = true, PreferOnDecline = true },
            new("other", "OpenRouter", "plain") { Priority = 2 },
        ],
        [
            _ => [new TurnCompleted("t1", "I can't help with that.", TimeSpan.Zero)],
            _ => [new TurnCompleted("t2", "I can't help with that either.", TimeSpan.Zero)],
            _ => [new TurnCompleted("t3", "Done.", TimeSpan.Zero)],
        ],
        new CodingTurnRequest { ConversationId = "c", UserMessage = "rename the method", Permissions = CodingPermissionPolicy.From(CodingPermissionMode.Auto, null) });

        Assert.Equal([CodingPermissionMode.Auto, CodingPermissionMode.AskRisky, CodingPermissionMode.Auto], modes);
    }

    [Fact]
    public async Task A_turn_with_no_policy_still_asks_after_the_fallback_and_clears_afterwards()
    {
        var permissions = new ActiveCodingPermissions();
        var (events, modes) = await Run(
        [
            new("cloud", "OpenAI", "gpt") { Priority = 0 },
            new("local", "Ollama", "uncensored:latest") { Priority = 1, ReducedRefusal = true },
        ],
        [
            _ => [new TurnCompleted("t1", "I can't help with that.", TimeSpan.Zero)],
            _ => [new TurnCompleted("t2", "Done.", TimeSpan.Zero)],
        ],
        new CodingTurnRequest { ConversationId = "c", UserMessage = "rename the method" },
        permissions);

        Assert.Equal([null, CodingPermissionMode.AskRisky], modes);
        Assert.Contains(events.OfType<CodingLaneNotice>(), n => n.Lane == "local");
        Assert.Null(permissions.Get("c"));
    }

    [Fact]
    public async Task Native_reduced_refusal_lanes_are_skipped_so_shell_approval_can_be_enforced()
    {
        var (events, modes) = await Run(
        [
            new("cloud", "OpenAI", "gpt") { Priority = 0 },
            new("open-native", "VeniceNative", "uncensored") { Priority = 1, ReducedRefusal = true, PreferOnDecline = true },
            new("local", "Ollama", "abliterated:latest") { Priority = 2, ReducedRefusal = true, PreferOnDecline = true },
        ],
        [
            _ => [new TurnCompleted("t1", "I can't help with that.", TimeSpan.Zero)],
            _ => [new TurnCompleted("t2", "Done.", TimeSpan.Zero)],
        ],
        new CodingTurnRequest
        {
            ConversationId = "c", UserMessage = "rename the method", Permissions = CodingPermissionPolicy.AutoNoRules,
            CommunicationScope = AgentCommunicationScope.UserRequested("test"),
        });

        var skipped = Assert.Single(events.OfType<CodingLaneSkipped>());
        Assert.Equal("open-native", skipped.Lane.Name);
        Assert.Equal(CodingTurnOrchestrator.ReducedRefusalNativeLaneBlock, skipped.Reason);
        Assert.Equal("local", Assert.Single(events.OfType<CodingLaneHandOff>()).To.Name);
        Assert.Equal([CodingPermissionMode.Auto, CodingPermissionMode.AskRisky], modes);
    }

    private static async Task<(List<TurnEvent> Events, List<CodingPermissionMode?> Modes)> Run(
        CodingLane[] lanes, IEnumerable<Func<AgentTurnRequest, IEnumerable<TurnEvent>>> script, CodingTurnRequest request,
        ActiveCodingPermissions? permissions = null)
    {
        permissions ??= new ActiveCodingPermissions();
        var modes = new List<CodingPermissionMode?>();
        var services = new ServiceCollection();
        services.AddSingleton(permissions);
        services.AddSingleton<IAgentTurnRunner>(new RecordingRunner(permissions, modes, script));
        var orchestrator = TestOrchestrator.Create(services, new CodingLaneOptions { Lanes = [.. lanes] }, new CodingOptions());
        var events = new List<TurnEvent>();
        await foreach (var evt in orchestrator.RunAsync(request)) events.Add(evt);
        return (events, modes);
    }

    private sealed class RecordingRunner(ActiveCodingPermissions permissions, List<CodingPermissionMode?> modes,
        IEnumerable<Func<AgentTurnRequest, IEnumerable<TurnEvent>>> script) : IAgentTurnRunner
    {
        private readonly Queue<Func<AgentTurnRequest, IEnumerable<TurnEvent>>> _script = new(script);

        public async IAsyncEnumerable<TurnEvent> RunAsync(AgentTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            modes.Add(permissions.Get(request.ConversationId)?.Mode);
            var step = _script.Count > 0 ? _script.Dequeue() : _ => [new TurnCompleted("t", "ok", TimeSpan.Zero)];
            foreach (var evt in step(request)) { await Task.Yield(); yield return evt; }
        }
    }
}
