using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class EcosystemBridgesUiTests
{
    [Fact]
    public void Settings_and_peers_expose_one_click_talavine_crm_and_swarmspan_bridges()
    {
        var root = SourceTree.Root;
        var settings = File.ReadAllText(Path.Combine(root, "SwarmCode.App", "Components", "Pages", "Settings.razor"));
        var peers = File.ReadAllText(Path.Combine(root, "SwarmCode.App", "Components", "Pages", "Peers.razor"));

        Assert.Contains("data-testid=\"ecosystem-bridges-card\"", settings, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"connect-running-talavine\"", settings, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"connect-crm-oauth\"", settings, StringComparison.Ordinal);
        Assert.Contains("connectedApps.ConnectAsync(\"talavine\"", settings, StringComparison.Ordinal);
        Assert.Contains("connectedApps.ConnectOAuthAsync(endpoint, \"crm\", \"\")", settings, StringComparison.Ordinal);
        Assert.Contains("SwarmProductFamily.ProbeLocalEcosystem", settings, StringComparison.Ordinal);
        Assert.Contains("SwarmProductFamily.TogetherUrl", settings, StringComparison.Ordinal);
        Assert.Contains("href=\"/peers\"", settings, StringComparison.Ordinal);

        Assert.Contains("data-testid=\"peers-swarmspan-status\"", peers, StringComparison.Ordinal);
        Assert.Contains("SwarmProductFamily.ProbeLocalEcosystem().SwarmSpan", peers, StringComparison.Ordinal);
    }
}
