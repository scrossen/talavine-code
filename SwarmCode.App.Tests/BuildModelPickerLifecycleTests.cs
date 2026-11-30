using System.Net;
using Bunit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Services;
using SwarmCode.App.Tests.Components;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Tests;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.ProviderPacks;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class BuildModelPickerLifecycleTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Navigation_does_not_run_or_dispose_a_live_catalog_read(bool lookupAlreadyStarted)
    {
        using var scratch = TestTempDirectory.Create("build-picker-catalog");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        await using var app = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        var selectionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSelection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new TestCatalog(paths);
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.SetupModule("./js/modelPicker.js");
        context.Services.AddSingleton(app);
        context.Services.AddSingleton(catalog);
        var view = context.Render<FixturePicker>(p => p.Add(c => c.SelectionChanged, async (CodingModelChoice? choice) =>
        {
            Assert.Equal("fixture", choice?.Lane);
            selectionStarted.TrySetResult();
            if (!lookupAlreadyStarted) await releaseSelection.Task;
        }));
        view.WaitForAssertion(() => Assert.DoesNotContain("Looking for installed", view.Markup), Deadline);
        await view.InvokeAsync(() => view.Find("button[aria-label='Provider for this build']").ClickAsync());
        var selection = await context.Renderer.Dispatcher.InvokeAsync<Task>(() => view.FindAll("[aria-label='Providers'] button")
            .Single(button => button.TextContent.Trim() == "fixture").ClickAsync());

        try
        {
            await selectionStarted.Task.WaitAsync(Deadline);
            if (lookupAlreadyStarted) await catalog.Native.LookupStarted.Task.WaitAsync(Deadline);
            var disposing = await context.Renderer.Dispatcher.InvokeAsync<Task>(() => view.Instance.DisposeAsync().AsTask());
            if (lookupAlreadyStarted)
            {
                Assert.False(disposing.IsCompleted);
                catalog.Native.ReleaseLookup.TrySetResult();
            }
            else
            {
                await disposing.WaitAsync(Deadline);
                releaseSelection.TrySetResult();
            }

            await Task.WhenAll(selection, disposing).WaitAsync(Deadline);
            Assert.Equal(lookupAlreadyStarted ? 1 : 0, catalog.Native.Lookups);
            Assert.False(context.Renderer.UnhandledException.IsCompleted);
        }
        finally
        {
            releaseSelection.TrySetResult();
            catalog.Native.ReleaseLookup.TrySetResult();
        }
    }

    [Fact]
    public async Task A_failed_model_list_keeps_the_resolved_provider_reasoning_options()
    {
        using var scratch = TestTempDirectory.Create("build-picker-catalog-failure");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        await using var app = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        var catalog = new TestCatalog(paths) { Model = ProviderPackCatalog.GetRequired("CodexCli").ModelDefaults.Balanced };
        catalog.Native.ModelCatalogProvider = "CodexCli";
        catalog.Native.FailModelLookup = true;
        catalog.Native.ReleaseLookup.SetResult();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.SetupModule("./js/modelPicker.js");
        context.Services.AddSingleton(app);
        context.Services.AddSingleton(catalog);
        var view = context.Render<FixturePicker>();
        view.WaitForAssertion(() => Assert.DoesNotContain("Looking for installed", view.Markup), Deadline);
        await view.InvokeAsync(() => view.Find("button[aria-label='Provider for this build']").ClickAsync());
        await view.InvokeAsync(() => view.FindAll("[aria-label='Providers'] button")
            .Single(button => button.TextContent.Trim() == "fixture").ClickAsync());

        Assert.Contains("The model list is unavailable", view.Markup);
        Assert.Equal(catalog.Model, view.Find("input[aria-label='Model']").GetAttribute("value"));
        Assert.Equal("Provider default", view.Find("input[type=range][aria-label='Thinking level']").GetAttribute("aria-valuetext"));
        Assert.Equal(2, catalog.Native.Lookups);
    }

    [Fact]
    public async Task An_unavailable_catalog_warns_and_keeps_manual_model_entry()
    {
        using var scratch = TestTempDirectory.Create("build-picker-catalog-unavailable");
        var paths = new SwarmCodeDataPaths(scratch.Path);
        await using var app = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        var catalog = new TestCatalog(paths);
        catalog.Native.ModelCatalogProvider = "LMStudio";
        catalog.Native.ReleaseLookup.SetResult();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.SetupModule("./js/modelPicker.js");
        context.Services.AddSingleton(app);
        context.Services.AddSingleton(catalog);
        var view = context.Render<FixturePicker>();
        view.WaitForAssertion(() => Assert.DoesNotContain("Looking for installed", view.Markup), Deadline);
        await view.InvokeAsync(() => view.Find("button[aria-label='Provider for this build']").ClickAsync());
        await view.InvokeAsync(() => view.FindAll("[aria-label='Providers'] button")
            .Single(button => button.TextContent.Trim() == "fixture").ClickAsync());

        Assert.Contains("LM Studio catalog unavailable", view.Find("[role='status']").TextContent);
        Assert.Equal(catalog.Model, view.Find("input[aria-label='Model']").GetAttribute("value"));
        await view.InvokeAsync(() => view.Find("input[aria-label='Model']")
            .InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "manual-model-id" }));
        await view.InvokeAsync(() => view.FindAll(".model-picker__option")
            .Single(button => button.TextContent.Trim() == "Use model ID: manual-model-id").ClickAsync());
        Assert.Equal("manual-model-id", view.Find("input[aria-label='Model']").GetAttribute("value"));
    }

    public sealed class FixturePicker : BuildModelPicker
    {
        [Microsoft.AspNetCore.Components.Inject] public TestCatalog Fixture { get; set; } = default!;
        protected override ModelSelectionCatalog CreateCatalog() => Fixture.Create();
    }

    public sealed class TestCatalog(SwarmCodeDataPaths paths)
    {
        public string Model { get; init; } = "fixture-model";
        public BlockingNative Native { get; } = new();
        public ModelSelectionCatalog Create() => new(new SwarmCodeHostOptions
        {
            DataPaths = paths,
            RepositoryRoot = paths.RootDirectory,
            Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CodingLanes:Lanes:0:Name"] = "fixture",
                ["CodingLanes:Lanes:0:Provider"] = "FixtureNative",
                ["CodingLanes:Lanes:0:Model"] = Model,
            }).Build(),
            ConfigureServices = services =>
            {
                services.AddSingleton<INativeLaneRunner>(Native);
                services.AddSingleton<IHttpClientFactory, FixtureHttp>();
                services.AddSingleton<SwarmCore.Secrets.IOsKeyStore, EncryptedTestKeyStore>();
            },
        });
    }

    public sealed class BlockingNative : INativeLaneRunner
    {
        private int _lookups;
        public int Lookups => Volatile.Read(ref _lookups);
        public string? ModelCatalogProvider { get; set; }
        public bool FailModelLookup { get; set; }
        public TaskCompletionSource LookupStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseLookup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Supports(CodingLane lane)
        {
            if (lane.Provider != "FixtureNative") return false;
            var lookups = Interlocked.Increment(ref _lookups);
            if (FailModelLookup && lookups > 1) throw new InvalidOperationException("The model list is unavailable.");
            LookupStarted.TrySetResult();
            ReleaseLookup.Task.WaitAsync(Deadline).GetAwaiter().GetResult();
            return true;
        }

        public IAsyncEnumerable<TurnEvent> RunAsync(NativeLaneTurn turn, CancellationToken ct = default) =>
            throw new InvalidOperationException("This renderer test never runs a model.");
    }

    private sealed class FixtureHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Unavailable());
        private sealed class Unavailable : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
