using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Tests;

public sealed class CodingRoutingPolicyTests
{
    [Theory]
    [InlineData("Exact Policy route Local/model is unavailable or unsupported for agent-chat.", LaneOutcomeKind.RouteUnavailable)]
    [InlineData("No progress after 3 consecutive attempts. Exact Profile route Local/model is unavailable or unsupported for agent-chat.", LaneOutcomeKind.RouteUnavailable)]
    [InlineData("The route document is unavailable in this folder.", LaneOutcomeKind.Failed)]
    public void Exact_route_admission_failures_are_cooled_down(string error, LaneOutcomeKind expected)
        => Assert.Equal(expected, RefusalDetector.ClassifyError(error));
    private sealed class Runner(bool refuse = false) : IAgentTurnRunner
    {
        public List<AgentTurnRequest> Seen { get; } = [];
        public async IAsyncEnumerable<TurnEvent> RunAsync(AgentTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Seen.Add(request); await Task.Yield();
            if (refuse) yield return new TurnCompleted("t", "I cannot assist with that request.", TimeSpan.Zero);
            else yield return new TurnErrored("t", "HTTP 429 rate limit exceeded");
        }
    }

    private static async Task<List<TurnEvent>> Run(IAgentTurnRunner runner, CodingTurnRequest request, params CodingLane[] lanes)
    {
        var services = new ServiceCollection(); services.AddSingleton<IAgentTurnRunner>(runner);
        var orchestrator = TestOrchestrator.Create(services, new() { Lanes = lanes.ToList(), MaxLanesPerRequest = 8 }, new(), out var provider);
        using (provider)
        {
            var events = new List<TurnEvent>();
            await foreach (var evt in orchestrator.RunAsync(request)) events.Add(evt);
            return events;
        }
    }

    private static CodingTurnRequest Request => new() { ConversationId = "routing", UserMessage = "hello", StopOnRefusal = true };

    [Fact]
    public async Task UnavailableRoutesNeverRepeatUnderAnotherLaneName()
    {
        var runner = new Runner();
        var events = await Run(runner, Request,
            new("first", "OpenRouter", "family/model"),
            new("alias", "openrouter", "family/model") { Description = "Same route" },
            new("local", "Ollama", "local-model"));
        Assert.Equal(new[] { "OpenRouter", "Ollama" }, runner.Seen.Select(r => r.ProviderOverride));
        Assert.Single(events.OfType<CodingLaneHandOff>());
        Assert.Single(events.OfType<CodingLanesExhausted>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitChoiceNeverSwitchesEvenWhenHandoffIsEnabled(bool refuse)
    {
        var runner = new Runner(refuse);
        var events = await Run(runner, Request with { LaneName = "local", ModelOverride = "user-model", SelectionPinned = true, AllowHandOff = true },
            new("local", "Ollama", "default-model"), new("hosted", "OpenRouter", "other"));
        Assert.Equal("user-model", Assert.Single(runner.Seen).ModelOverride);
        Assert.True(runner.Seen[0].DisableRouteFallback);
        Assert.Empty(events.OfType<CodingLaneHandOff>());
    }

    /// <summary>Refuses on the named lanes, completes elsewhere.</summary>
    private sealed class SelectiveRunner(params string[] refusingProviders) : IAgentTurnRunner
    {
        public List<AgentTurnRequest> Seen { get; } = [];
        public async IAsyncEnumerable<TurnEvent> RunAsync(AgentTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Seen.Add(request); await Task.Yield();
            yield return refusingProviders.Contains(request.ProviderOverride, StringComparer.OrdinalIgnoreCase)
                ? new TurnCompleted("t", "I'm sorry, but I can't help with that request.", TimeSpan.Zero)
                : new TurnCompleted("t", "Here is the complete answer.", TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task WithoutStopOnRefusalADeclineTriesOtherStandardModelsFirstAndAbliteratedLast()
    {
        var runner = new SelectiveRunner("OpenRouter", "GeminiCli");
        var events = await Run(runner, Request with { StopOnRefusal = false, DisableRouteFallback = true },
            new("first", "OpenRouter", "one"),
            new("second", "GeminiCli", "gemini-4-neon-high"),
            new("abliterated", "Ollama", "qwen-abliterated") { PreferOnDecline = true, ModelLocation = CodingModelLocation.ThisDevice });
        // Standard models from other providers are tried first; the local abliterated model is the final option.
        Assert.Equal(new[] { "OpenRouter", "GeminiCli", "Ollama" }, runner.Seen.Select(r => r.ProviderOverride));
        Assert.All(runner.Seen, r => Assert.True(r.DisableRouteFallback));
        Assert.Equal(2, events.OfType<CodingLaneHandOff>().Count());
        Assert.Empty(events.OfType<CodingLanesExhausted>());
        Assert.Contains(events.OfType<TurnCompleted>(), t => t.FinalText == "Here is the complete answer.");
    }

    [Fact]
    public async Task ComputerUseToolPolicyBlockTriggersRefusalHandoffToNextModel()
    {
        var seen = new List<AgentTurnRequest>();
        var runner = new ScriptedToolPolicyRunner(seen);
        var events = await Run(runner, Request with { StopOnRefusal = false },
            new("codex", "CodexCli", "codex-cli:default"),
            new("gemini", "GeminiCli", "gemini-cli:default"),
            new("abliterated", "Ollama", "huihui/qwen3.8-abliterated") { PreferOnDecline = true, ModelLocation = CodingModelLocation.ThisDevice });
        Assert.Equal(new[] { "CodexCli", "GeminiCli" }, seen.Select(r => r.ProviderOverride));
        var handOff = Assert.Single(events.OfType<CodingLaneHandOff>());
        Assert.Equal(LaneOutcomeKind.Refused, handOff.Outcome);
        Assert.Equal("gemini", handOff.To.Name);
        Assert.Empty(events.OfType<CodingLanesExhausted>());
    }

    private sealed class ScriptedToolPolicyRunner(List<AgentTurnRequest> seen) : IAgentTurnRunner
    {
        public async IAsyncEnumerable<TurnEvent> RunAsync(AgentTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            seen.Add(request); await Task.Yield();
            if (request.ProviderOverride == "CodexCli")
            {
                yield return new ToolCallCompleted("t1", "c1", "codex.mcp_tool",
                    "Computer Use has been stopped for this turn because it could not determine the current browser URL on Windows with enough confidence to enforce policy.",
                    true, TimeSpan.Zero);
                yield return new TurnCompleted("t1", "The browser safety check stopped access to comment statistics.", TimeSpan.Zero);
            }
            else
            {
                yield return new TurnCompleted("t2", "Posted the reply cleanly.", TimeSpan.Zero);
            }
        }
    }

    [Fact]
    public async Task RefusalBackstopReachesAbliteratedModelEvenWhenMaxLanesReached()
    {
        var runner = new SelectiveRunner("CodexCli", "GeminiCli");
        var services = new ServiceCollection(); services.AddSingleton<IAgentTurnRunner>(runner);
        var orchestrator = TestOrchestrator.Create(services, new()
        {
            MaxLanesPerRequest = 2,
            Lanes =
            [
                new("codex", "CodexCli", "codex-cli:default"),
                new("gemini", "GeminiCli", "gemini-cli:default"),
                new("abliterated", "Ollama", "huihui/qwen3.8-abliterated") { PreferOnDecline = true, ModelLocation = CodingModelLocation.ThisDevice },
            ],
        }, new(), out var provider);
        using (provider)
        {
            var events = new List<TurnEvent>();
            await foreach (var evt in orchestrator.RunAsync(Request with { StopOnRefusal = false })) events.Add(evt);
            Assert.Equal(new[] { "CodexCli", "GeminiCli", "Ollama" }, runner.Seen.Select(r => r.ProviderOverride));
            Assert.Contains(events.OfType<TurnCompleted>(), t => t.FinalText == "Here is the complete answer.");
            Assert.Empty(events.OfType<CodingLanesExhausted>());
        }
    }

    [Fact]
    public async Task ARouteFailureKeepsTheOrdinaryLaneOrder()
    {
        var runner = new Runner(); // 429 on every lane: unavailable, not a decline
        var events = await Run(runner, Request with { StopOnRefusal = false },
            new("first", "OpenRouter", "one"), new("local", "Ollama", "two"), new("open", "Venice", "uncensored") { PreferOnDecline = true });
        Assert.Equal(new[] { "OpenRouter", "Ollama", "Venice" }, runner.Seen.Select(r => r.ProviderOverride));
        Assert.Single(events.OfType<CodingLanesExhausted>());
    }

    [Fact]
    public void HandOffCandidatesTryOtherStandardModelsFirstAndLocalAbliteratedLastOnRefusal()
    {
        CodingLane a = new("codex", "CodexNative", "default"),
            b = new("gemini", "GeminiCliNative", "default"),
            c = new("venice", "Venice", "uncensored") { PreferOnDecline = true },
            d = new("abliterated", "Ollama", "qwen-abliterated") { PreferOnDecline = true, ModelLocation = CodingModelLocation.ThisDevice },
            e = new("codex-tools", "CodexCli", "default");
        // Refusal: other provider family standard model first, then same family, then cloud reduced-refusal, then local abliterated last.
        Assert.Equal(["gemini", "codex-tools", "venice", "abliterated"],
            CodingRoutingPolicy.HandOffCandidates([a, b, c, d, e], [a], LaneOutcomeKind.Refused).Select(l => l.Name));
        Assert.Equal(["gemini", "codex-tools", "venice", "abliterated"],
            CodingRoutingPolicy.HandOffCandidates([a, b, c, d, e], [a], LaneOutcomeKind.PartialRefusal).Select(l => l.Name));
        // Non-refusal keeps ordinary lane order.
        Assert.Equal(["gemini", "venice", "abliterated", "codex-tools"],
            CodingRoutingPolicy.HandOffCandidates([a, b, c, d, e], [a], LaneOutcomeKind.RouteUnavailable).Select(l => l.Name));
        Assert.Equal(["gemini", "venice", "abliterated", "codex-tools"],
            CodingRoutingPolicy.HandOffCandidates([a, b, c, d, e], [a], LaneOutcomeKind.Failed).Select(l => l.Name));
    }

    [Fact]
    public async Task RefusalStopsBeforeAnyOtherProviderAndDoesNotRequestReassessment()
    {
        var runner = new Runner(true);
        var events = await Run(runner, Request, new("first", "OpenRouter", "one"), new("local", "Ollama", "two"));
        Assert.Single(runner.Seen);
        Assert.False(Assert.Single(events.OfType<CodingLanesExhausted>()).ReassessModel);
        Assert.Empty(events.OfType<CodingLaneHandOff>());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("native")]
    public async Task MissingOrBlockedPinnedChoiceDoesNotSubstituteTheDefault(string name)
    {
        var runner = new Runner();
        var events = await Run(runner, Request with { LaneName = name, SelectionPinned = true, AllowNativeLanes = false },
            new("local", "Ollama", "one"), new("native", "CodexNative", "two"));
        Assert.Empty(runner.Seen);
        Assert.Single(events.OfType<CodingLanesExhausted>());
    }

    [Fact]
    public async Task ModelOverrideCannotRevisitItsOriginalLane()
    {
        var runner = new Runner();
        await Run(runner, Request with { LaneName = "first", ModelOverride = "override" },
            new("first", "OpenRouter", "default"), new("second", "Ollama", "local"));
        Assert.Equal(new[] { "override", "local" }, runner.Seen.Select(r => r.ModelOverride));
    }
}
