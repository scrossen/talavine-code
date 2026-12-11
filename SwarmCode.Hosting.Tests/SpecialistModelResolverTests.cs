using Microsoft.Extensions.Options;
using SwarmCode.Hosting.Llm;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools;
using Xunit;

namespace SwarmCode.Hosting.Tests;

public sealed class SpecialistModelResolverTests
{
    private sealed class FakeCapabilities(params (string Provider, string Model)[] visionModels) : ILlmCapabilitiesService
    {
        public bool SupportsVision(string provider, string model) =>
            visionModels.Any(v =>
                string.Equals(v.Provider, provider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(v.Model, model, StringComparison.OrdinalIgnoreCase));

        public IEnumerable<string> GetVisionCapableModels(string provider) =>
            visionModels.Where(v => string.Equals(v.Provider, provider, StringComparison.OrdinalIgnoreCase)).Select(v => v.Model);

        public IEnumerable<string> GetVisionCapableProviders() =>
            visionModels.Select(v => v.Provider).Distinct(StringComparer.OrdinalIgnoreCase);

        public Task RefreshCapabilitiesAsync() => Task.CompletedTask;

        public LlmModelCapability? GetModelCapability(string provider, string model) => new()
        {
            Provider = provider,
            Model = model,
            SupportsVision = SupportsVision(provider, model),
            SupportsFunctionCalling = true,
            SupportsStreaming = true,
            SupportsEmbeddings = false,
        };
    }

    private static SpecialistModelQuery QueryFor(string provider, string model, bool localOnly = false) => new()
    {
        ActiveProvider = provider,
        ActiveModel = model,
        LocalInferenceOnly = localOnly,
    };

    [Fact]
    public async Task ExcludesActiveTurnModelAndSurfacesDistinctVisionAndLocalSpecialists()
    {
        var lanes = new CodingLaneOptions
        {
            Lanes =
            [
                new CodingLane("primary", "Anthropic", "claude-sonnet") { Priority = 1 },
                new CodingLane("native", "ClaudeCodeNative", "native-default") { Priority = 2 },
                new CodingLane("reduced", "OpenRouter", "abliterated-vl") { Priority = 3, ReducedRefusal = true },
                new CodingLane("vision-lane", "OpenRouter", "qwen-vl") { Priority = 4 },
                new CodingLane("local-lane", "Ollama", "qwen3:8b") { Priority = 5, ModelLocation = CodingModelLocation.ThisDevice },
            ],
        };
        var laneSource = new OptionsCodingLaneSource(Options.Create(lanes));
        var capabilities = new FakeCapabilities(
            ("Anthropic", "claude-sonnet"),
            ("OpenRouter", "abliterated-vl"),
            ("OpenRouter", "qwen-vl"));
        var resolver = new SwarmCodeSpecialistModelResolver(laneSource, capabilities);

        // Excludes active turn model & ReducedRefusal lane, so OpenRouter/qwen-vl provides vision and Ollama provides fast_extract.
        var available = await resolver.GetAvailableAsync(QueryFor("Anthropic", "claude-sonnet"));
        Assert.Equal(2, available.Count);
        Assert.Contains(available, s => s.Capability == SpecialistCapabilities.Vision && s.Model == "qwen-vl" && !s.IsLocal);
        Assert.Contains(available, s => s.Capability == SpecialistCapabilities.FastExtract && s.Model == "qwen3:8b" && s.IsLocal);

        // Under LocalInferenceOnly, cloud vision is excluded while local fast_extract stays available.
        var localOnly = await resolver.GetAvailableAsync(QueryFor("Anthropic", "claude-sonnet", localOnly: true));
        var only = Assert.Single(localOnly);
        Assert.Equal(SpecialistCapabilities.FastExtract, only.Capability);
        Assert.Equal("qwen3:8b", only.Model);

        // If only the active turn's own model exists, resolver returns empty.
        var singleSource = new OptionsCodingLaneSource(Options.Create(new CodingLaneOptions
        {
            Lanes = [new CodingLane("primary", "Anthropic", "claude-sonnet") { Priority = 1 }],
        }));
        var singleResolver = new SwarmCodeSpecialistModelResolver(singleSource, capabilities);
        Assert.Empty(await singleResolver.GetAvailableAsync(QueryFor("Anthropic", "claude-sonnet")));
    }
}
