using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwarmCode.App.Components.Shared;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Tests;
using SwarmCore.Coding.Routing;
using SwarmCore.Secrets;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class ModelSourcesPanelTests
{
    private static readonly SwarmCore.LlmRouting.Configuration.ConfiguredModelSource Source = new()
    {
        Name = "fixture-source", Model = "fixture-model", Kind = "Compatible",
        Endpoint = "http://127.0.0.1:1/v1", RequiresApiKey = false
    };

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Mounted_source_feedback_follows_delayed_activation_for_save_and_remove(bool removed, bool fails)
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var state = fixture.State;
        var previous = state.Workspace;
        var store = new ModelSourcesStore(state.Paths);
        await store.SaveAsync(store.Read() with { Sources = [Source] });
        fixture.HoldStartup = true;
        fixture.Fail = fails;
        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(state);
        var panel = renderer.Render<ModelSourcesPanel>();
        panel.WaitForAssertion(() => Assert.Contains(Source.Name, panel.Markup));
        if (!removed) await ClickAsync(panel, "Edit");
        try
        {
            await ClickAsync(panel, removed ? "Remove source" : "Save model source");
            await fixture.StartupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(state.RuntimeSettingsReloadMessage, panel.Find("[role=status]").TextContent);
            Assert.Same(previous, state.Workspace);
        }
        finally { fixture.StartupRelease.TrySetResult(); }
        await fixture.ReloadTask.WaitAsync(TimeSpan.FromSeconds(10));

        var status = fails ? (removed ? "Source removed, but the workspace could not reload." : "Source saved, but the workspace could not reload.")
            : removed ? "Source removed from the active runtime. Its saved key remains in Credentials."
                : "Model source saved. Select it in a session or as the default below.";
        panel.WaitForAssertion(() => Assert.Equal(status, panel.Find("[role=status]").TextContent));
        Assert.Equal(fails, state.RuntimeSettingsReloadPending);
        if (fails) Assert.Same(previous, state.Workspace);
        else
        {
            Assert.NotSame(previous, state.Workspace);
            var lanes = state.Workspace!.Services.GetRequiredService<IOptions<CodingLaneOptions>>().Value.Lanes;
            Assert.Equal(!removed, lanes.Any(lane => lane.Provider == Source.Provider && lane.Model == Source.Model));
        }
        Assert.Equal(!removed, store.Read().Sources.Any(source => source.Id == Source.Id));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_activation_leaves_newer_feedback_and_unmounted_panel_alone(bool dispose)
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var state = fixture.State;
        var store = new ModelSourcesStore(state.Paths);
        await store.SaveAsync(store.Read() with { Sources = [Source] });
        fixture.HoldStartup = true;
        await using var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(state);
        var panel = renderer.Render<ModelSourcesPanel>();
        panel.WaitForAssertion(() => Assert.Contains(Source.Name, panel.Markup));
        try
        {
            await ClickAsync(panel, "Edit");
            await ClickAsync(panel, "Save model source");
            await fixture.StartupEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(state.RuntimeSettingsReloadMessage, panel.Find("[role=status]").TextContent);
            if (dispose) await renderer.DisposeComponentsAsync();
            else
            {
                await ClickAsync(panel, "Set up Qwen Token Plan");
                await ClickAsync(panel, "Save source key");
                Assert.Equal("Enter a key to save.", panel.Find("[role=status]").TextContent);
            }
        }
        finally { fixture.StartupRelease.TrySetResult(); }
        await fixture.AppliedAsync();
        if (dispose)
        {
            var handlers = (Delegate?)typeof(AppState).GetField("SetupChanged",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(state);
            Assert.DoesNotContain(handlers?.GetInvocationList() ?? [], handler => handler.Target is ModelSourcesPanel);
        }
        else
        {
            await panel.InvokeAsync(() => Task.CompletedTask);
            Assert.Equal("Enter a key to save.", panel.Find("[role=status]").TextContent);
            Assert.Equal("qwen-token-plan", panel.Find("#sc-source-name").GetAttribute("value"));
            Assert.Equal("fixture-source", Assert.Single(store.Read().Sources).Name);
        }
    }

    [Fact]
    public async Task Custom_endpoint_entry_opens_an_unsaved_draft()
    {
        await using var scratch = TestTempDirectory.Create("code-custom-model-source");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton(state);

        var panel = context.Render<ModelSourcesPanel>(p => p.Add(x => x.StartWithCustomEndpoint, true));

        Assert.Contains("service's API base URL", panel.Find("section.sc-card").TextContent);
        Assert.True(string.IsNullOrEmpty(panel.Find("#sc-source-endpoint").GetAttribute("value")));
        Assert.Empty(new ModelSourcesStore(paths).Read().Sources);
    }

    [Fact]
    public async Task Qwen_preset_populates_the_exact_connection_and_capabilities()
    {
        await using var scratch = TestTempDirectory.Create("code-model-source-preset");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton(state);
        var panel = context.Render<ModelSourcesPanel>();

        await ClickAsync(panel, "Set up Qwen Token Plan");

        Assert.Equal("https://token-plan.maas.qwencloudapi.com/compatible-mode/v1", panel.Find("#sc-source-endpoint").GetAttribute("value"));
        Assert.Contains("qwen4-max-preview", panel.Markup);
        Assert.Equal(3, panel.FindAll("input[type=checkbox]:checked").Count);
        Assert.Contains("limited preview", panel.Markup);
    }

    [Fact]
    public async Task Late_initial_key_read_preserves_the_preset_and_its_own_key_status()
    {
        await using var scratch = TestTempDirectory.Create("code-model-source-held-read");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var keys = new HeldKeyStore();
        // Use a separate host so the reader must unwrap the data key instead of using the writer's cache.
        await using (var writer = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, keys))
            await writer.ApiKeys.SetApiKeyAsync("OpenRouter", "synthetic-configured-key");
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, keys);
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton(state);
        var panel = context.Render<ModelSourcesPanel>();
        int renderedBeforeRelease;
        try
        {
            await keys.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await ClickAsync(panel, "Set up Qwen Token Plan");
            Assert.Contains("limited preview", panel.Find("[role=status]").TextContent);
            Assert.Contains("No saved key detected", panel.Find("section").TextContent);
            renderedBeforeRelease = panel.RenderCount;
        }
        finally { keys.Release.TrySetResult(); }

        panel.WaitForState(() => panel.RenderCount > renderedBeforeRelease);
        Assert.Contains("limited preview", panel.Find("[role=status]").TextContent);
        Assert.Contains("No saved key detected", panel.Find("section").TextContent);
        Assert.Equal("qwen-token-plan", panel.Find("#sc-source-name").GetAttribute("value"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("synthetic-replacement-input")]
    public async Task Reload_during_key_save_keeps_success_and_only_clears_the_original_input(string? newerInput)
    {
        await using var scratch = TestTempDirectory.Create("code-model-source-held-save");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var keys = new HeldKeyStore(holdWrite: true);
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, keys);
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton(state);
        var panel = context.Render<ModelSourcesPanel>(p => p.Add(x => x.StartWithCustomEndpoint, true));
        await panel.InvokeAsync(() => panel.Find("#sc-source-endpoint").ChangeAsync(new ChangeEventArgs { Value = "https://example.test/v1" }));
        await TypeKeyAsync(panel, "synthetic-original-input");
        var save = ClickAsync(panel, "Save source key");
        try
        {
            await keys.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await ClickAsync(panel, "Reload");
            Assert.Contains("No saved key detected", panel.Find("section").TextContent);
            if (newerInput is not null)
                await TypeKeyAsync(panel, newerInput);
        }
        finally
        {
            keys.Release.TrySetResult();
            await save;
        }

        Assert.Contains("Key available", panel.Find("section").TextContent);
        Assert.Equal(newerInput ?? "", panel.Find("input[type=password]").GetAttribute("value") ?? "");
        var entry = Assert.Single(await state.Vault.ListAsync());
        Assert.Equal("synthetic-original-input", await state.Vault.GetValueAsync(entry.Name));
    }

    [Theory]
    [InlineData("Save source key", false)]
    [InlineData("Save model source", false)]
    [InlineData("Save model source", true)]
    public async Task Pending_save_excludes_both_writers_and_preserves_current_input(string firstAction, bool changeDraft)
    {
        await using var scratch = TestTempDirectory.Create("code-model-source-competing-saves");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var keys = new HeldKeyStore(holdWrite: true);
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, keys);
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton(state);
        var panel = context.Render<ModelSourcesPanel>();
        var store = new ModelSourcesStore(paths);
        await ClickAsync(panel, "Set up Qwen Token Plan");
        await TypeKeyAsync(panel, "synthetic-first");
        var save = ClickAsync(panel, firstAction);
        try
        {
            await keys.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (changeDraft) await ClickAsync(panel, "New source");
            await TypeKeyAsync(panel, "synthetic-next");
            foreach (var action in new[] { "Save source key", "Save model source" })
            {
                // An already delivered callback can outlive the render that disabled its button.
                await panel.InvokeAsync(() =>
                {
                    var button = panel.FindAll("button").Single(b => b.TextContent == action);
                    Assert.True(button.HasAttribute("disabled"));
                    return button.TriggerEventAsync("onclick", new MouseEventArgs());
                }).WaitAsync(TimeSpan.FromSeconds(3));
            }
            Assert.Empty(store.Read().Sources);
            await ClickAsync(panel, "Reload");
        }
        finally { keys.Release.TrySetResult(); await save; }

        var entry = Assert.Single(await state.Vault.ListAsync());
        Assert.Equal("synthetic-first", await state.Vault.GetValueAsync(entry.Name));
        Assert.Equal("synthetic-next", panel.Find("input[type=password]").GetAttribute("value"));
        Assert.Contains(changeDraft ? "No saved key detected" : "Key available", panel.Find("section").TextContent);
        if (firstAction == "Save model source") Assert.Equal("qwen-token-plan", Assert.Single(store.Read().Sources).Name);
        else Assert.Empty(store.Read().Sources);
        Assert.False(panel.FindAll("button").Single(b => b.TextContent == "Save source key").HasAttribute("disabled"));
        if (!changeDraft)
        {
            await ClickAsync(panel, "Save source key");
            Assert.Equal("synthetic-next", await state.Vault.GetValueAsync(entry.Name));
        }
    }

    private static Task ClickAsync(IRenderedComponent<ModelSourcesPanel> panel, string label) =>
        panel.InvokeAsync(() => panel.FindAll("button").Single(b => b.TextContent == label).ClickAsync(new MouseEventArgs()));

    private static Task TypeKeyAsync(IRenderedComponent<ModelSourcesPanel> panel, string value) =>
        panel.InvokeAsync(() => panel.Find("input[type=password]").InputAsync(new ChangeEventArgs { Value = value }));

    private sealed class HeldKeyStore(bool holdWrite = false) : IOsKeyStore
    {
        private readonly EncryptedTestKeyStore _inner = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsAvailable => _inner.IsAvailable;
        public string ProviderId => _inner.ProviderId;
        public byte[] WrapKey(byte[] key)
        {
            if (holdWrite) Hold();
            return _inner.WrapKey(key);
        }
        public byte[] UnwrapKey(byte[] key)
        {
            if (!holdWrite) Hold();
            return _inner.UnwrapKey(key);
        }
        private void Hold()
        {
            Entered.TrySetResult();
            Release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }
    }
}
