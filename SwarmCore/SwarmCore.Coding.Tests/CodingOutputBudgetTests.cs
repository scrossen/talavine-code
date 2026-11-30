using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.ToolUseEngine;

namespace SwarmCore.Coding.Tests;

public class CodingOutputBudgetTests
{
    private static int? Ceiling(AgentProfileSnapshot snapshot)
        => JsonSerializer.SerializeToNode(snapshot)?["MaxOutputTokens"]?.GetValue<int>();

    [Fact]
    public async Task OutputCap_ConfigBindingReachesResolverAndSnapshotsEachTurn()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Coding:MaxOutputTokens"] = "512" }).Build();
        var options = new CodingOptions();
        config.GetSection("Coding").Bind(options);
        var resolver = new CodingProfileResolver(new InMemoryCapabilityCatalog(), Options.Create(options));

        var first = await resolver.ResolveAsync("first");
        Assert.Equal(512, Ceiling(first.Snapshot));
        config["Coding:MaxOutputTokens"] = "64";
        config.GetSection("Coding").Bind(options);
        var second = await resolver.ResolveAsync("second");

        Assert.Equal(64, Ceiling(second.Snapshot));
        Assert.Equal(512, Ceiling(first.Snapshot));
    }

    [Fact]
    public async Task OutputCap_OmittedConfigurationKeepsLegacyNull()
    {
        var result = await new CodingProfileResolver(new InMemoryCapabilityCatalog(),
            Options.Create(new CodingOptions())).ResolveAsync("legacy");
        Assert.Null(Ceiling(result.Snapshot));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task OutputCap_InvalidConfigurationRejectedByResolver(string ceiling)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Coding:MaxOutputTokens"] = ceiling }).Build();
        var options = new CodingOptions();
        config.GetSection("Coding").Bind(options);
        var resolver = new CodingProfileResolver(new InMemoryCapabilityCatalog(), Options.Create(options));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => resolver.ResolveAsync("invalid"));
    }
}
