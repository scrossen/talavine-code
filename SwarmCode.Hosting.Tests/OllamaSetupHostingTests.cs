using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCode.Hosting.Tests;

public sealed class OllamaSetupHostingTests : TempDirTest
{
    private const string Endpoint = "http://127.0.0.1:11434";
    private const string Name = "community/abliterated:latest";
    private sealed class Http : HttpMessageHandler, IHttpClientFactory
    {
        public string Tags { get; set; } = """{"models":[{"name":"community/abliterated:latest","digest":"d1","size":100,"capabilities":["tools"]}]}""";
        public bool Offline { get; set; }
        public string Show { get; set; } = """{"capabilities":["tools"]}""";
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            if (Offline) throw new HttpRequestException("Offline");
            var json = request.RequestUri!.AbsolutePath switch { "/api/version" => """{"version":"1"}""", "/api/show" => Show, _ => Tags };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
    private static OllamaCodingLaneSource Source(Http http, ModelSourcesStore store, int attempts = 3) => new(
        Options.Create(new CodingLaneOptions { Lanes = [new("cloud", "Cloud", "model"), new("earlier", "Fixture", "earlier") { PreferOnDecline = true }], MaxLanesPerRequest = attempts }),
        Options.Create(new OllamaProviderOptions { Endpoint = Endpoint }), store, new(http), NullLogger<OllamaCodingLaneSource>.Instance);

    [Fact]
    public async Task FreshRequestDropsDeletedAndOfflineModelsAndHonorsDisable()
    {
        using var http = new Http(); var store = new ModelSourcesStore(Paths); var source = Source(http, store);
        Assert.True((await source.GetLanesAsync("c")).Lanes.Single(l => l.Provider == "Ollama").PreferOnDecline);
        http.Tags = "{\"models\":[]}";
        Assert.DoesNotContain((await source.GetLanesAsync("c")).Lanes, l => l.Provider == "Ollama");
        http.Offline = true;
        Assert.DoesNotContain((await source.GetLanesAsync("c")).Lanes, l => l.Provider == "Ollama");
        http.Offline = false;
        await store.SaveAsync(store.Read() with { Sources = [new() { Kind="Ollama", Name="ollama", Endpoint=Endpoint, Model=Name, RequiresApiKey=false, Enabled=false }] });
        Assert.DoesNotContain((await source.GetLanesAsync("c")).Lanes, l => l.Provider == "Ollama");
    }

    [Fact]
    public async Task PreferencesSurviveRestartAndRejectCompetingAndDeleteThenSaveWriters()
    {
        var a = new ModelSourcesStore(Paths); var b = new ModelSourcesStore(Paths);
        var original = new LocalModelPreference(Endpoint, Name, "d1", LocalModelBehavior.Uncensored, false);
        await a.SaveAsync(new(0, []) { LocalModels = [original], PreferLocalModelsOnDecline = false });
        var stale = a.Read();
        await b.SaveAsync(b.Read() with { Sources = [new() { Kind="Ollama", Name="ollama", Endpoint=Endpoint, Model=Name, RequiresApiKey=false }] });
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SaveAsync(stale with { LocalModels = [original with { UseOnDecline = true }] }));
        var current = new ModelSourcesStore(Paths).Read();
        Assert.False(current.PreferLocalModelsOnDecline); Assert.Equal(original, Assert.Single(current.LocalModels));
        await a.SaveAsync(current with { LocalModels = [] });
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.SaveAsync(current));
        Assert.Empty(new ModelSourcesStore(Paths).Read().LocalModels);
    }

    [Fact]
    public async Task SavedCorrectionsAffectTheNextRequestButNotAReplacementArtifact()
    {
        using var http = new Http(); var store = new ModelSourcesStore(Paths);
        await store.SaveAsync(new(0, []) { LocalModels = [new(Endpoint, Name, "d1", LocalModelBehavior.Standard)] });
        Assert.False((await Source(http, store).GetLanesAsync("c")).Lanes.Single(l => l.Provider == "Ollama").PreferOnDecline);
        http.Tags = http.Tags.Replace("d1", "d2");
        Assert.True((await Source(http, new ModelSourcesStore(Paths)).GetLanesAsync("c")).Lanes.Single(l => l.Provider == "Ollama").PreferOnDecline);
    }

    [Fact]
    public async Task Route_status_reads_existing_inventory_and_handoff_settings_without_requesting_a_model()
    {
        using var http = new Http();
        var store = new ModelSourcesStore(Paths);
        var source = Source(http, store);
        Assert.Equal(CodingRefusalFallbackState.Unchecked, source.ReadRouteOptions("cloud", "chosen", true).Fallback.State);
        Assert.Equal(0, http.Requests);

        await source.RefreshAsync();
        var afterRefresh = http.Requests;
        var fallback = source.ReadRouteOptions("cloud", "chosen", true).Fallback;
        Assert.Equal(CodingRefusalFallbackState.Configured, fallback.State);
        Assert.Equal(Name, fallback.Lane?.Model);
        Assert.Equal(CodingModelLocation.ThisDevice, fallback.Lane?.ModelLocation);
        Assert.Equal("d1", fallback.ArtifactDigest);
        Assert.Equal("earlier", fallback.EarlierRoute?.Name);
        Assert.Contains("Publisher", fallback.ClassificationEvidence);
        Assert.Contains("unverified", fallback.Explanation);
        Assert.NotNull(fallback.InventoryCheckedAt);
        Assert.Equal(CodingRefusalFallbackState.Unavailable, source.ReadRouteOptions(fallback.Lane?.Name, Name, true).Fallback.State);
        Assert.Equal(CodingRefusalFallbackState.Off, source.ReadRouteOptions("cloud", "chosen", false).Fallback.State);
        Assert.Equal(CodingRefusalFallbackState.Off, Source(http, store, attempts: 1).ReadRouteOptions("cloud", "chosen", true).Fallback.State);
        Assert.Equal(afterRefresh, http.Requests);

        await store.SaveAsync(store.Read() with { PreferLocalModelsOnDecline = false });
        await source.RefreshAsync();
        Assert.Equal(CodingRefusalFallbackState.NotPreferred, source.ReadRouteOptions("cloud", "chosen", true).Fallback.State);
    }

    [Fact]
    public async Task Setup_reads_the_observed_artifact_only_for_the_current_source_revision()
    {
        using var http = new Http();
        var store = new ModelSourcesStore(Paths);
        await store.SaveAsync(new(0, []) { LocalModels = [new(Endpoint, Name, "d1", LocalModelBehavior.Abliterated)] });
        var source = Source(http, store);
        await source.RefreshAsync();
        var requestCount = http.Requests;
        var preferences = new AppPreferences { DefaultLane = "cloud", DefaultModel = "chosen", HandOffOnRefusal = true };
        Task<SetupStatus> Read() => SetupStatus.ReadAsync(Paths, new UserSettingsFile(Paths), _ => Task.FromResult(false),
            _ => false, preferences: preferences, live: source);

        var observed = await Read();
        Assert.Equal(CodingRefusalFallbackState.Configured, observed.Fallback.State);
        Assert.Equal("d1", observed.Fallback.ArtifactDigest);
        Assert.Equal("chosen", observed.StartingModel);

        var original = store.Read();
        File.Delete(store.FilePath);
        await store.SaveAsync(store.Read() with { LocalModels = original.LocalModels });
        Assert.Equal(original.Revision, store.Read().Revision);
        Assert.NotEqual(original.Generation, store.Read().Generation);
        Assert.Equal(CodingRefusalFallbackState.Unchecked, (await Read()).Fallback.State);
        Assert.Equal(requestCount, http.Requests);
        await source.RefreshAsync();
        requestCount = http.Requests;
        Assert.Equal(CodingRefusalFallbackState.Configured, (await Read()).Fallback.State);

        await store.SaveAsync(store.Read() with { LocalModels = [new(Endpoint, Name, "d2", LocalModelBehavior.Abliterated)] });
        var uncheckedStatus = await Read();
        Assert.Equal(CodingRefusalFallbackState.Unchecked, uncheckedStatus.Fallback.State);
        Assert.Null(uncheckedStatus.Fallback.ArtifactDigest);
        Assert.Equal(requestCount, http.Requests);
    }

    [Fact]
    public async Task Route_status_distinguishes_missing_artifacts_tool_support_and_uncensored_labels()
    {
        using var http = new Http { Tags = """{"models":[{"name":"example:latest","digest":"d1","size":100}]}""" };
        var store = new ModelSourcesStore(Paths);
        await store.SaveAsync(new(0, []) { LocalModels = [new(Endpoint, "example:latest", "d1", LocalModelBehavior.Abliterated)] });
        var source = Source(http, store);
        await source.RefreshAsync();
        Assert.Equal(CodingRefusalFallbackState.Configured, source.ReadRouteOptions("cloud", null, true).Fallback.State);

        http.Show = """{"capabilities":[]}""";
        await source.RefreshAsync();
        var fallback = source.ReadRouteOptions("cloud", null, true).Fallback;
        Assert.Equal(CodingRefusalFallbackState.Unavailable, fallback.State);
        Assert.Contains("tool support", fallback.Explanation);
        Assert.Null(fallback.Lane);

        http.Show = """{"capabilities":["tools"]}""";
        http.Tags = http.Tags.Replace("d1", "d2");
        await source.RefreshAsync();
        fallback = source.ReadRouteOptions("cloud", null, true).Fallback;
        Assert.Equal(CodingRefusalFallbackState.Unavailable, fallback.State);
        Assert.Contains("saved abliterated artifact", fallback.Explanation);
        Assert.Null(fallback.ArtifactDigest);

        http.Offline = true;
        await source.RefreshAsync();
        fallback = source.ReadRouteOptions("cloud", null, true).Fallback;
        Assert.Equal(CodingRefusalFallbackState.Unavailable, fallback.State);
        Assert.Null(fallback.Lane);

        await store.SaveAsync(store.Read() with { LocalModels = [] });
        http.Offline = false;
        http.Tags = http.Tags.Replace("example:latest", "example-uncensored:latest");
        await source.RefreshAsync();
        Assert.True(source.GetLanes().Lanes.Single(l => l.Provider == "Ollama").PreferOnDecline);
        Assert.Equal(CodingRefusalFallbackState.NotConfigured, source.ReadRouteOptions("cloud", null, true).Fallback.State);
    }

    [Fact]
    public void CompositionKeepsACustomLaneSourceAndDisablesImplicitDownloads()
    {
        var custom = new OptionsCodingLaneSource(Options.Create(new CodingLaneOptions()));
        var services = new ServiceCollection(); services.AddLogging();
        services.AddSwarmCodeHost(new() { DataPaths = Paths, RepositoryRoot = Tmp, ConfigureServices = s => s.AddSingleton<ICodingLaneSource>(custom) });
        using var provider = services.BuildServiceProvider();
        Assert.Same(custom, provider.GetRequiredService<ICodingLaneSource>());
        Assert.False(provider.GetRequiredService<IOptions<OllamaProviderOptions>>().Value.AutoPullMissingModels);
    }
}
