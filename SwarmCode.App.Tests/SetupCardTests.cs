using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Services;
using SwarmCode.App.Tests.Components;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Tests;
using SwarmCore.Coding.Routing;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class SetupCardTests
{
    [Fact]
    public async Task Empty_setup_offers_three_connection_paths_and_direct_custom_endpoint()
    {
        await using var scratch = TestTempDirectory.Create("code-setup-card");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await using var context = new BunitContext();
        context.Services.AddSingleton(state);
        SetupStatus? reported = null;

        var card = context.Render<SetupCard>(p => p.Add(x => x.Initial, new SetupStatus([], [], [], 0)).Add(x => x.StatusChanged, (SetupStatus s) => reported = s));
        Assert.False(reported!.HasStartingConfiguration);
        Assert.Equal("Connect an AI model", card.Find("h2").TextContent);
        Assert.Equal(["Use a subscription CLI", "Use an API provider", "Run models on this computer"],
            card.FindAll(".sc-setup__label").Select(label => label.TextContent));
        Assert.Contains(card.FindAll("button"), b => b.TextContent == "Check again");
        Assert.Equal(SetupStatus.ApiKeyProviders.Count, card.FindAll("select option").Count);
        Assert.True(card.FindAll("button").Single(b => b.TextContent == "Save").HasAttribute("disabled")); // nothing typed yet
        Assert.Contains(card.FindAll("a"), a => a.GetAttribute("href") == "/settings?open=local-models");
        Assert.Contains(card.FindAll("a"), a => a.GetAttribute("href") == "/settings?open=providers&source=custom");
    }

    [Fact]
    public async Task Starting_content_precedes_optional_fallback_and_artifact_details()
    {
        await using var scratch = TestTempDirectory.Create("code-configured-setup-card");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await using var context = new BunitContext();
        context.Services.AddSingleton(state);
        var status = new SetupStatus(["Codex"], ["OpenAI"], [], 0)
        {
            StartingProvider = "Work",
            StartingModel = "starting-model",
            Fallback = new(CodingRefusalFallbackState.Configured, "The installed artifact advertises tools.",
                new CodingLane("fallback", "Ollama", "fallback-model"), "artifact-id", "Publisher tags for this installed artifact."),
        };

        var card = context.Render<SetupCard>(p => p.Add(x => x.Initial, status)
            .Add(x => x.ConfiguredContent, (RenderFragment)(builder => builder.AddMarkupContent(0, "<button>Ask</button>"))));

        Assert.Equal(["Ask", "Abliterated fallback · Found in last check · fallback-model"],
            card.FindAll("button, h2").Select(element => element.TextContent));
        Assert.Equal("Starting model · Work / starting-model", card.Find("section p").TextContent);
        Assert.Equal("artifact-id", card.Find("details code").TextContent);
        Assert.Contains("API keys configured · OpenAI. Provider access is unverified.", card.Find("details").TextContent);
        Assert.Contains("Classification · Publisher tags for this installed artifact.", card.Find("details").TextContent);
        Assert.Contains("No tool-call test is recorded here for this artifact.", card.Find("details").TextContent);
        Assert.Contains(card.FindAll("a"), a => a.GetAttribute("href") == "/settings?open=fallback");
    }

    [Fact]
    public async Task Successful_check_again_clears_previous_connection_check_feedback()
    {
        await using var scratch = TestTempDirectory.Create("code-setup-refresh");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await using var context = new BunitContext();
        context.Services.AddSingleton(state);
        await File.WriteAllTextAsync(paths.UserConfigPath, "{invalid");
        var card = context.Render<SetupCard>(p => p.Add(x => x.Initial, new SetupStatus([], [], [], 0)));

        await card.FindAll("button").Single(b => b.TextContent == "Check again").ClickAsync();
        Assert.Contains("Could not check saved connections.", card.Find("[role=status]").TextContent);

        File.Delete(paths.UserConfigPath);
        state.UserSettings.WriteLanes(new() { Lanes = [new("fixture", "OpenAI", "model")] });
        await card.FindAll("button").Single(b => b.TextContent == "Check again").ClickAsync();

        Assert.Contains("Abliterated fallback", card.Find("h2").TextContent);
        Assert.Empty(card.FindAll("[role=status]"));
    }

    [Fact]
    public async Task Setup_status_read_cannot_replace_a_pending_lane_write_baseline()
    {
        await using var scratch = TestTempDirectory.Create("code-setup-baseline");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        state.UserSettings.WriteLanes(new() { DefaultLane = "original" });
        var draft = state.UserSettings.ReadLanes();
        new UserSettingsFile(paths).WriteLanes(new() { DefaultLane = "newer-choice" });

        await state.ReadSetupStatusAsync();

        draft.DefaultLane = "older-draft";
        Assert.Throws<InvalidOperationException>(() => state.UserSettings.WriteLanes(draft));
        Assert.Equal("newer-choice", new UserSettingsFile(paths).ReadLanes().DefaultLane);
    }

    [Fact]
    public async Task Mounted_card_replaces_unchecked_fallback_when_queued_settings_activate()
    {
        using var http = new InventoryHttp();
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync(services =>
            services.AddSingleton<IHttpClientFactory>(http));
        var state = fixture.State;
        var original = state.Workspace!;
        var endpoint = original.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SwarmCore.LlmRouting.Configuration.OllamaProviderOptions>>().Value.Endpoint;
        var store = new ModelSourcesStore(state.Paths);
        await store.SaveAsync(store.Read() with { LocalModels = [new(endpoint, "fixture:latest", "d1",
            SwarmCore.LlmRouting.LocalRuntime.LocalModelBehavior.Abliterated)] });
        using var active = original.Services.GetRequiredService<SwarmCore.Coding.RuntimeWorkAdmission>().TryEnter();
        Assert.NotNull(active);
        await state.ReloadWorkspaceAsync();
        Assert.True(state.RuntimeSettingsReloadPending);
        await using var context = new BunitContext();
        context.Services.AddSingleton(state);
        var requests = http.Count;
        var card = context.Render<SetupCard>();
        card.WaitForAssertion(() => Assert.Contains("Configured · inventory unchecked", card.Markup));
        Assert.Equal(requests, http.Count);
        active.Dispose();
        card.WaitForAssertion(() =>
        {
            Assert.False(state.RuntimeSettingsReloadPending);
            Assert.NotSame(original, state.Workspace);
            Assert.True(card.Instance.Status?.Fallback.State == CodingRefusalFallbackState.Configured, card.Instance.Status?.Fallback.Explanation);
            Assert.Contains("Found in last check · fixture:latest", card.Find("h2").TextContent);
            Assert.Equal("d1", card.Find("details code").TextContent);
        }, TimeSpan.FromSeconds(15));
    }

    private sealed class InventoryHttp : HttpMessageHandler, IHttpClientFactory
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            var json = request.RequestUri!.AbsolutePath switch
            {
                "/api/version" => """{"version":"1"}""",
                "/api/tags" => """{"models":[{"name":"fixture:latest","digest":"d1","size":100}]}""",
                "/api/show" => """{"capabilities":["tools"]}""",
                _ => """{"data":[]}"""
            };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    public sealed class HeldProjectionCard : SetupCard
    {
        public TaskCompletionSource<SetupStatus> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads { get; private set; }
        protected override async Task<SetupStatus> ReadProjectionAsync(CancellationToken ct)
        {
            if (++Reads != 1) return new([], [], [], 1) { StartingModel = "current" };
            using var registration = ct.Register(() => Cancelled.TrySetResult());
            return await First.Task;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_setup_read_cannot_publish_after_newer_revision_or_disposal(bool dispose)
    {
        await using var scratch = TestTempDirectory.Create("code-setup-revision");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await using var context = new BunitContext();
        context.Services.AddSingleton(state);
        var reported = new List<string?>();
        var card = context.Render<HeldProjectionCard>(p => p.Add(x => x.StatusChanged, (SetupStatus s) => reported.Add(s.StartingModel)));
        var instance = card.Instance;
        await card.InvokeAsync(() =>
        {
            Assert.Equal(1, instance.Reads);
            for (var i = 0; i < 10; i++) state.Preferences.Update(p => p.DefaultModel = $"choice-{i}");
        });
        var disposing = dispose ? card.InvokeAsync(() => instance.DisposeAsync().AsTask()) : Task.CompletedTask;
        if (dispose) await instance.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(dispose && disposing.IsCompleted);
        instance.First.SetResult(new([], [], [], 1) { StartingModel = "obsolete" });
        await disposing;
        if (!dispose) card.WaitForAssertion(() => Assert.Equal(["current"], reported));
        else Assert.Empty(reported);

        await card.InvokeAsync(() =>
        {
            var identity = state.SetupIdentity;
            for (var i = 0; i < 50; i++) state.ClearError(); // Same general Changed pulse as runner output.
            Assert.Equal(identity, state.SetupIdentity);
            if (dispose) state.Preferences.Update(p => p.DefaultModel = "after-dispose");
        });
        await card.InvokeAsync(() => Assert.Equal(dispose ? 1 : 2, instance.Reads));
    }

    [Fact]
    public async Task Empty_setup_can_install_grok_cli_directly_and_reports_sign_in_step()
    {
        await using var scratch = TestTempDirectory.Create("code-setup-install-cli");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        var fakeSetup = new StubCliSetupService();
        state.SubscriptionCliInstallerOverride = new SubscriptionCliInstaller(fakeSetup, isCliInstalled: _ => false);

        await using var context = new BunitContext();
        context.Services.AddSingleton(state);
        var card = context.Render<SetupCard>(p => p.Add(x => x.Initial, new SetupStatus([], [], [], 0)));

        var installButton = card.FindAll("button").Single(b => b.TextContent == "Install Grok Build CLI");
        await installButton.ClickAsync();

        Assert.Equal("GrokCli", fakeSetup.InstalledProvider);
        card.WaitForAssertion(() =>
        {
            var statusText = card.Find("[role=status]").TextContent;
            Assert.Contains("Grok Build CLI", statusText);
            Assert.Contains("grok login", statusText);
        });
    }

    private sealed class StubCliSetupService : SwarmCore.LlmRouting.Services.ISubscriptionCliSetupService
    {
        public string? InstalledProvider { get; private set; }
        public Task<SwarmCore.LlmRouting.Services.SubscriptionCliStatus> DetectAsync(string providerName, CancellationToken ct = default)
            => Task.FromResult(new SwarmCore.LlmRouting.Services.SubscriptionCliStatus(providerName, SwarmCore.LlmRouting.Services.SubscriptionCliStage.NotAuthenticated, @"C:\npm\grok.cmd", "grok 1.0.98", null));
        public Task<SwarmCore.LlmRouting.Services.SubscriptionCliInstallResult> InstallAsync(string providerName, IProgress<string>? progress = null, CancellationToken ct = default)
        {
            InstalledProvider = providerName;
            progress?.Report("Running: npm install -g @xai-official/grok");
            return Task.FromResult(new SwarmCore.LlmRouting.Services.SubscriptionCliInstallResult(
                true,
                null,
                new SwarmCore.LlmRouting.Services.SubscriptionCliStatus(providerName, SwarmCore.LlmRouting.Services.SubscriptionCliStage.NotAuthenticated, @"C:\npm\grok.cmd", "grok 1.0.98", null)));
        }
        public Task<bool> StartLoginAsync(string providerName, CancellationToken ct = default) => Task.FromResult(true);
    }
}
