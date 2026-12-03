using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.Hosting.Mcp;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Native;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.Missions;
using SwarmCore.Secrets;

namespace SwarmCode.Hosting.Tests;

public class McpBridgeToolsTests : TempDirTest
{
    [Fact]
    public void Locator_adds_overrides_when_the_bridge_is_found()
    {
        // The launch is injected: whether a console executable sits beside the test host depends on the machine.
        var overrides = new Dictionary<string, string?>();
        var launch = new SwarmCore.Coding.McpServerLaunch { Command = "bridge-host", Arguments = ["--profile", "p", McpBridgeLocator.McpServerFlag] };
        McpBridgeLocator.AddOverrides(overrides, Paths, launch);

        Assert.Equal("bridge-host", overrides["Coding:NativeAgents:McpServer:Command"]);
        Assert.Equal("--profile", overrides["Coding:NativeAgents:McpServer:Arguments:0"]);
        Assert.Equal("p", overrides["Coding:NativeAgents:McpServer:Arguments:1"]);
        Assert.Equal(McpBridgeLocator.McpServerFlag, overrides["Coding:NativeAgents:McpServer:Arguments:2"]);
        // The bridge opens this host's vault even without SWARMCODE_HOME in the process environment.
        Assert.Equal(Paths.RootDirectory, overrides["Coding:NativeAgents:McpServer:Environment:SWARMCODE_HOME"]);
        Assert.False(overrides.ContainsKey("Coding:NativeAgents:McpServerUnavailableReason"));
        Assert.Equal(5, overrides.Count);
    }

    [Fact]
    public void Without_a_bridge_the_host_tells_native_lanes_that_credentials_are_unavailable()
    {
        // An incomplete bundle or missing console must expose the unavailable capability.
        var overrides = new Dictionary<string, string?>();
        McpBridgeLocator.AddOverrides(overrides, Paths, launch: null);
        Assert.False(overrides.ContainsKey("Coding:NativeAgents:McpServer:Command"));

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(overrides).Build();
        var options = new SwarmCore.Coding.CodingOptions();
        configuration.GetSection("Coding").Bind(options);
        Assert.Equal(McpBridgeLocator.BridgeUnavailableReason, options.NativeAgents.McpServerUnavailableReason);
        Assert.Contains("credentials", McpBridgeLocator.BridgeUnavailableReason, StringComparison.OrdinalIgnoreCase);

        // A found bridge clears nothing and adds no reason.
        var found = new Dictionary<string, string?>();
        McpBridgeLocator.AddOverrides(found, Paths, new SwarmCore.Coding.McpServerLaunch { Command = "swarmcode", Arguments = [McpBridgeLocator.McpServerFlag] });
        Assert.Equal("swarmcode", found["Coding:NativeAgents:McpServer:Command"]);
        Assert.False(found.ContainsKey("Coding:NativeAgents:McpServerUnavailableReason"));
    }
}

public class LaneSeederTests
{
    private sealed class VeniceKeys : ILlmApiKeyProvider
    {
        public Task<string?> GetApiKeyAsync(string providerName) => Task.FromResult<string?>(providerName == "Venice" ? "fixture-key" : null);
        public Task SetApiKeyAsync(string providerName, string apiKey) => Task.CompletedTask;
        public Task<bool> HasApiKeyAsync(string providerName) => Task.FromResult(providerName == "Venice");
    }

    [Fact]
    public void VeniceKeySeedsItsOwnProviderLane()
    {
        var options = new CodingLaneOptions();
        new DefaultLaneSeeder(new VeniceKeys(), new LlmProvidersOptions(), _ => false).PostConfigure(null, options);
        Assert.Equal(2, options.Lanes.Count);
        var lane = options.Lanes[0];
        Assert.Equal("venice", lane.Name);
        Assert.Equal("Venice", lane.Provider);
        Assert.Equal("zai-org-glm-5-2", lane.Model);
        Assert.False(lane.PreferOnDecline);
        Assert.False(lane.ReducedRefusal);
        // The decline fallback comes after the ordinary Venice lane: tried first only once another model declines.
        var fallback = options.Lanes[1];
        Assert.Equal(DefaultLaneSeeder.DeclineFallbackLaneName, fallback.Name);
        Assert.Equal("Venice", fallback.Provider);
        Assert.Equal("venice-uncensored-1-2", fallback.Model);
        Assert.True(fallback.PreferOnDecline);
        Assert.True(fallback.ReducedRefusal);
        Assert.True(fallback.Priority > lane.Priority);
    }

    [Fact]
    public void VeniceDeclineFallbackLaneIsOptional()
    {
        var options = new CodingLaneOptions();
        var providers = new LlmProvidersOptions();
        providers.Venice.DeclineFallbackModel = "";
        new DefaultLaneSeeder(new VeniceKeys(), providers, _ => false).PostConfigure(null, options);
        Assert.Single(options.Lanes);
        // The same model configured as the default lane is not seeded twice.
        options = new CodingLaneOptions();
        providers = new LlmProvidersOptions();
        providers.Venice.DefaultModel = "venice-uncensored-1-2";
        new DefaultLaneSeeder(new VeniceKeys(), providers, _ => false).PostConfigure(null, options);
        Assert.Single(options.Lanes);
    }

    private sealed class NoKeys : ILlmApiKeyProvider
    {
        public Task<string?> GetApiKeyAsync(string providerName) => Task.FromResult<string?>(providerName == "OpenAI" ? "sk-test" : null);
        public Task SetApiKeyAsync(string providerName, string apiKey) => Task.CompletedTask;
        public Task<bool> HasApiKeyAsync(string providerName) => Task.FromResult(providerName == "OpenAI");
    }

    private static List<CodingLane> Seed(Func<string, bool> installed)
    {
        var options = new CodingLaneOptions();
        new DefaultLaneSeeder(new NoKeys(), new LlmProvidersOptions(), installed).PostConfigure(null, options);
        return options.Lanes.OrderBy(l => l.Priority).ToList();
    }

    [Fact]
    public void Both_clis_installed_seed_native_lanes_first_and_tool_fallbacks_last()
    {
        var lanes = Seed(_ => true);
        Assert.Equal(["claude", "codex", "gemini-cli", "grok-build", "openai", "claude-tools", "codex-tools", "gemini-tools", "grok-tools"], lanes.Select(l => l.Name));
        Assert.Equal(ClaudeCodeNativeLaneRunner.ProviderId, lanes[0].Provider);
        Assert.Equal(CodexNativeLaneRunner.ProviderId, lanes[1].Provider);
        Assert.Equal(GeminiCliNativeLaneRunner.ProviderId, lanes[2].Provider);
        Assert.Equal(GrokBuildNativeLaneRunner.ProviderId, lanes[3].Provider);
        Assert.True(lanes[0].IsNative && lanes[1].IsNative && lanes[2].IsNative && lanes[3].IsNative);
        Assert.Equal(SubscriptionCliCatalog.ClaudeCodeProvider, lanes[5].Provider);
        Assert.Equal(SubscriptionCliCatalog.CodexCliProvider, lanes[6].Provider);
        Assert.Equal(SubscriptionCliCatalog.GeminiCliProvider, lanes[7].Provider);
        Assert.Equal(SubscriptionCliCatalog.GrokCliProvider, lanes[8].Provider);
        Assert.False(lanes[5].IsNative);
        Assert.False(lanes[7].IsNative);
        Assert.False(lanes[8].IsNative);
    }

    [Fact]
    public void Missing_clis_are_not_seeded()
    {
        var lanes = Seed(provider => provider == SubscriptionCliCatalog.CodexCliProvider);
        Assert.Equal(["codex", "openai", "codex-tools"], lanes.Select(l => l.Name));
        Assert.Equal(["openai"], Seed(_ => false).Select(l => l.Name));
    }

    [Fact]
    public void Configured_lanes_are_left_alone()
    {
        var options = new CodingLaneOptions { Lanes = [new("mine", "OpenRouter", "x")] };
        new DefaultLaneSeeder(new NoKeys(), new LlmProvidersOptions(), _ => true).PostConfigure(null, options);
        Assert.Single(options.Lanes);
    }

    private sealed class MultiKeys(params string[] providers) : ILlmApiKeyProvider
    {
        private readonly HashSet<string> _providers = new(providers, StringComparer.OrdinalIgnoreCase);
        public Task<string?> GetApiKeyAsync(string providerName) => Task.FromResult<string?>(_providers.Contains(providerName) ? "sk-test" : null);
        public Task SetApiKeyAsync(string providerName, string apiKey) => Task.CompletedTask;
        public Task<bool> HasApiKeyAsync(string providerName) => Task.FromResult(_providers.Contains(providerName));
    }

    [Fact]
    public void Provider_picker_shows_top_level_providers_and_hides_tool_and_decline_fallback_lanes()
    {
        var options = new CodingLaneOptions();
        new DefaultLaneSeeder(
            new MultiKeys("OpenAI", "Gemini", "OpenRouter", "Venice"),
            new LlmProvidersOptions(),
            _ => true).PostConfigure(null, options);

        var picker = CodingLaneSelections.ForPicker(options.Lanes.OrderBy(l => l.Priority).ToArray());

        Assert.Equal(
            ["Claude", "ChatGPT", "Gemini", "Grok", "OpenAI", "Gemini API", "OpenRouter", "Venice"],
            picker.Select(l => l.SelectionLabel).ToArray());
        Assert.Equal(
            ["claude", "codex", "gemini-cli", "grok-build", "openai", "gemini", "openrouter", "venice"],
            picker.Select(l => l.Name).ToArray());

        // Without CLI installed, the BYOK Gemini lane keeps the clean top-level "Gemini" label.
        var apiOnly = new CodingLaneOptions();
        new DefaultLaneSeeder(
            new MultiKeys("Gemini", "Venice"),
            new LlmProvidersOptions(),
            _ => false).PostConfigure(null, apiOnly);
        Assert.Equal(
            ["Gemini", "Venice"],
            CodingLaneSelections.ForPicker(apiOnly.Lanes.OrderBy(l => l.Priority).ToArray()).Select(l => l.SelectionLabel).ToArray());
    }
}
