using System.Threading.Channels;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.App.Components.Shared;
using SwarmCode.Hosting;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Routing;

namespace SwarmCode.App.Tests;

public sealed class DecisionSelectionSettingsPanelTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Revisiting_a_route_keeps_the_latest_models_and_warning()
    {
        await using var fixture = await OpenWorkspaceAsync();
        await using var context = new BunitContext();
        var panel = await RenderWithRowAsync(context, fixture);

        var first = await StartChangeAsync(context, panel, "native");
        var alternate = await StartChangeAsync(context, panel, "alternate");
        Assert.Equal(["alternate-configured"], ModelOptions(panel));
        var latest = await StartChangeAsync(context, panel, "native");
        Assert.Equal(["fixture"], ModelOptions(panel));

        latest.Lookup.Result.SetResult(new(["fixture", "latest-model"], "Fixture catalog")
        {
            UnavailableReason = "Latest catalog needs a refresh.",
        });
        await latest.Change.WaitAsync(Deadline);
        first.Lookup.Result.SetResult(new(["fixture", "stale-model"], "Fixture catalog")
        {
            UnavailableReason = "First catalog was unavailable.",
        });
        alternate.Lookup.Result.SetException(new InvalidOperationException("Fixture lookup failed."));
        await Task.WhenAll(first.Change, alternate.Change).WaitAsync(Deadline);

        Assert.Equal(["fixture", "latest-model"], ModelOptions(panel));
        Assert.Contains("Latest catalog needs a refresh.", Assert.Single(panel.FindAll("[role=status]")).TextContent);
        Assert.DoesNotContain("First catalog was unavailable.", panel.Markup);
        Assert.DoesNotContain("Could not load the catalog", panel.Markup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_lookup_preserves_save_feedback_after_the_row_is_replaced_or_removed(bool removeBeforeSave)
    {
        await using var fixture = await OpenWorkspaceAsync();
        await using var context = new BunitContext();
        var panel = await RenderWithRowAsync(context, fixture);
        var pending = await StartChangeAsync(context, panel, "native");

        if (removeBeforeSave) await ClickAsync(panel, "Remove");
        await ClickAsync(panel, "Save automatic selection");
        Assert.Contains("Saved.", Assert.Single(panel.FindAll("[role=status]")).TextContent);

        pending.Lookup.Result.SetResult(new(["fixture", "late-model"], "Fixture catalog")
        {
            UnavailableReason = "Late catalog was unavailable.",
        });
        await pending.Change.WaitAsync(Deadline);

        Assert.Contains("Saved.", Assert.Single(panel.FindAll("[role=status]")).TextContent);
        Assert.DoesNotContain("Late catalog was unavailable.", panel.Markup);
        Assert.Empty(ModelOptions(panel));
        Assert.Equal(removeBeforeSave ? 0 : 1, panel.FindAll("select[aria-label='Execution route']").Count);
    }

    private static Task<RuntimeSettingsLifecycleTests.Fixture> OpenWorkspaceAsync()
        => RuntimeSettingsLifecycleTests.Fixture.OpenAsync(services =>
            services.AddSingleton<ICodingTurnOrchestrator>(new TestRoutes()));

    private static async Task<IRenderedComponent<BlockingCatalogPanel>> RenderWithRowAsync(
        BunitContext context, RuntimeSettingsLifecycleTests.Fixture fixture)
    {
        context.Services.AddSingleton(fixture.State);
        var panel = context.Render<BlockingCatalogPanel>();
        await ClickAsync(panel, "Add model choice");
        return panel;
    }

    private static Task ClickAsync(IRenderedComponent<BlockingCatalogPanel> panel, string label)
        => panel.InvokeAsync(() => panel.FindAll("button").Single(button => button.TextContent.Trim() == label).ClickAsync());

    private static string?[] ModelOptions(IRenderedComponent<BlockingCatalogPanel> panel)
        => panel.FindAll("datalist option").Select(option => option.GetAttribute("value")).ToArray();

    private static async Task<(Task Change, PendingLookup Lookup)> StartChangeAsync(
        BunitContext context, IRenderedComponent<BlockingCatalogPanel> panel, string route)
    {
        var change = await context.Renderer.Dispatcher.InvokeAsync<Task>(() => panel.Find("select[aria-label='Execution route']")
            .ChangeAsync(new ChangeEventArgs { Value = route }));
        var lookup = await panel.Instance.Lookups.Reader.ReadAsync().AsTask().WaitAsync(Deadline);
        Assert.Equal(route, lookup.Route);
        return (change, lookup);
    }

    public sealed class BlockingCatalogPanel : DecisionSelectionSettingsPanel
    {
        public Channel<PendingLookup> Lookups { get; } = Channel.CreateUnbounded<PendingLookup>();

        protected override Task<LlmModelCatalog> ReadCatalogAsync(WorkspaceHost host, CodingLane lane)
        {
            var lookup = new PendingLookup(lane.Name);
            Assert.True(Lookups.Writer.TryWrite(lookup));
            return lookup.Result.Task.WaitAsync(Deadline);
        }
    }

    public sealed record PendingLookup(string Route)
    {
        public TaskCompletionSource<LlmModelCatalog> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class TestRoutes : ICodingTurnOrchestrator
    {
        public IReadOnlyList<CodingLane> Lanes { get; } =
        [new("native", "CodexNative", "fixture"), new("alternate", "Ollama", "alternate-configured")];

        public CodingLane? ResolveLane(string? name) => Lanes.FirstOrDefault(lane => lane.Name == name) ?? Lanes[0];

        public IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, CancellationToken ct = default)
            => throw new InvalidOperationException("The catalog panel test does not run a turn.");
    }
}
