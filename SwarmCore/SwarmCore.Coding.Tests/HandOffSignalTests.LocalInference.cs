using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCore.Coding.Tests;

public sealed partial class HandOffSignalTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restricted_turn_runs_only_an_inventory_bound_route_then_holds_on_outage(bool pinned)
    {
        var candidates = OllamaCodingLanes.Merge(
            [new("cloud", "cloud-api", "remote"), new("native", "ExampleNative", "cli"),
             new("proxy", "compatible", "proxy") { ModelLocation = CodingModelLocation.ThisDevice }],
            "http://192.168.2.10:11434",
            [new("opaque", "opaque-digest", 10, ["tools"], true),
             new OllamaInstalledModel("verified", "fixture-digest", 100, ["completion", "tools"], true) { HasInstalledWeights = true }],
            [], false);
        var h = Build([_ =>
        {
            Assert.True(LocalInferenceTaskScope.Required); // after the lane-selected yield, with no host ambient scope
            return [new TurnErrored("t", "HTTP 503 Service Unavailable")];
        }], opts => opts.Lanes = candidates.ToList());
        var events = await Collect(h.Orchestrator, Request("cloud") with
            { LocalInferenceOnly = true, SelectionPinned = pinned, UserMessage = "private-fixture-marker" });
        var stop = Assert.Single(events.OfType<CodingLanesExhausted>());
        if (pinned) { Assert.Empty(h.Seen); Assert.True(stop.HeldForInferenceDestination); }
        else
        {
            var attempt = Assert.Single(h.Seen);
            Assert.Equal("verified", attempt.ModelOverride);
            Assert.True(attempt.DisableRouteFallback);
            Assert.Equal("fixture-digest", attempt.LocalInferenceRoute?.ArtifactDigest);
            Assert.Equal("private-fixture-marker", attempt.UserMessage);
        }
    }
}
