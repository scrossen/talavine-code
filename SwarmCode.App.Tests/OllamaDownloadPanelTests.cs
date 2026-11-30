using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Shared;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Tests;
using SwarmCore.LlmRouting.LocalRuntime;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class OllamaDownloadPanelTests
{
    private const string Model = "fixture-abliterated:latest";
    private const string SecondModel = "second-model:latest";
    private const string SecondAddress = "https://second-ollama.fixture.test";
    private static readonly string Digest = new('d', 64);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Reopened_settings_observes_download_and_requires_explicit_activation()
    {
        await using var scratch = TestTempDirectory.Create("code-download-panel");
        var paths = new SwarmCodeDataPaths(scratch.Combine("profile"));
        var store = new ModelSourcesStore(paths);
        await store.SaveAsync(store.Read() with { PreferLocalModelsOnDecline = false });
        using var endpoint = new PullEndpoint(store);
        var client = new OllamaSetupClient(endpoint);
        await using var downloads = new OllamaDownloadCoordinator(store, client, NullLogger<OllamaDownloadCoordinator>.Instance);
        await using var app = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance,
            new EncryptedTestKeyStore(), ollamaDownloads: downloads);
        var setupChanges = 0;
        app.SetupChanged += () => Interlocked.Increment(ref setupChanges);

        await using (var firstScreen = Screen(app, client, downloads, endpoint))
        {
            var panel = firstScreen.Render<OllamaSetupPanel>();
            await BeginAsync(panel);
            await endpoint.First.ReadingTail.Task.WaitAsync(Wait);
            Assert.Equal(ManagedOllamaState.Pulling, endpoint.First.HoldAtDispatch?.State);
            panel.WaitForAssertion(() => AssertProgressAndCancel(panel));
        }

        await using var reopened = Screen(app, client, downloads, endpoint);
        var view = reopened.Render<OllamaSetupPanel>();
        view.WaitForAssertion(() => AssertProgressAndCancel(view));
        Assert.False(endpoint.First.TransportStopped.Task.IsCompleted);
        endpoint.First.Complete();
        view.WaitForAssertion(() => Assert.Contains("Download verified in Ollama.", view.Markup));
        Assert.Equal(2, Volatile.Read(ref setupChanges));
        var downloaded = store.Read();
        Assert.Empty(downloaded.Sources);
        Assert.Empty(downloaded.LocalModels);
        Assert.Equal(ManagedOllamaState.Downloaded, Assert.Single(downloaded.ManagedArtifacts).State);
        Assert.False(downloaded.PreferLocalModelsOnDecline);
        Assert.Null(app.Preferences.Current.DefaultLane);
        Assert.Null(app.Preferences.Current.DefaultModel);
        Assert.Null(app.Workspace);

        view.WaitForAssertion(() => Assert.DoesNotContain(view.FindAll("button"), button =>
            button.TextContent == "Review installed model" && button.HasAttribute("disabled")));
        await view.FindAll("button").Single(button => button.TextContent == "Review installed model").ClickAsync();
        Assert.Contains("Installed and held", view.Markup);
        Assert.Empty(view.FindAll($"input[aria-label='Prefer {Model} after refusals']"));
        await view.Find($"button[aria-label='Enable {Model}']").ClickAsync();

        var activated = store.Read();
        var artifact = Assert.Single(activated.ManagedArtifacts);
        Assert.Equal(ManagedOllamaState.Active, artifact.State);
        Assert.True(ManagedOllamaArtifact.SameDigest(Digest, artifact.AdmittedDigest));
        Assert.Empty(activated.Sources);
        Assert.False(activated.PreferLocalModelsOnDecline);
        Assert.Null(app.Preferences.Current.DefaultModel);
        Assert.Equal(1, endpoint.PullCount);
        Assert.Equal(0, endpoint.InferenceCount);
    }

    [Fact]
    public async Task Second_download_uses_fresh_preferences_and_review_preserves_later_draft()
    {
        await using var scratch = TestTempDirectory.Create("code-second-download-panel");
        var paths = new SwarmCodeDataPaths(scratch.Combine("profile"));
        var store = new ModelSourcesStore(paths);
        using var endpoint = new PullEndpoint(store);
        var client = new OllamaSetupClient(endpoint);
        await using var downloads = new OllamaDownloadCoordinator(store, client, NullLogger<OllamaDownloadCoordinator>.Instance);
        await using var app = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance,
            new EncryptedTestKeyStore(), ollamaDownloads: downloads);
        await using var screen = Screen(app, client, downloads, endpoint);
        var view = screen.Render<OllamaSetupPanel>();
        await BeginAsync(view);
        await endpoint.First.ReadingTail.Task.WaitAsync(Wait);
        await SetDraftAsync(view, SecondAddress, SecondModel);
        endpoint.First.Complete();
        view.WaitForAssertion(() => Assert.Contains("Download verified in Ollama.", view.Markup));
        AssertDraft(view, SecondAddress, SecondModel);

        // Start directly from the existing panel, with its pre-pull form and no review/reload action.
        await view.FindAll("button").Single(button => button.TextContent == "Download model").ClickAsync();
        await endpoint.Second.ReadingTail.Task.WaitAsync(Wait);
        Assert.Equal(ManagedOllamaState.Pulling, endpoint.Second.HoldAtDispatch?.State);
        Assert.Equal(2, store.Read().ManagedArtifacts.Count);
        AssertDraft(view, SecondAddress, SecondModel);

        const string preparedAddress = "https://third-ollama.fixture.test";
        const string preparedModel = "prepared-next-model";
        await SetDraftAsync(view, preparedAddress, preparedModel);
        endpoint.Second.Complete();
        view.WaitForAssertion(() => Assert.Contains("Download verified in Ollama.", view.Markup));
        await view.FindAll("button").Single(button => button.TextContent == "Review installed model").ClickAsync();

        AssertDraft(view, preparedAddress, preparedModel);
        Assert.Equal(SecondAddress, view.Find("[aria-label='Ollama inventory address'] code").TextContent);
        Assert.Contains("Installed and held", view.Markup);
        Assert.Single(view.FindAll($"button[aria-label='Enable {SecondModel}']"));
        Assert.DoesNotContain(view.FindAll("button"), button => button.TextContent == "Connect to Talavine Code");
        Assert.Equal(2, endpoint.PullCount);
        Assert.Empty(store.Read().Sources);

        // An explicit metadata reload also keeps the next download draft intact.
        await view.FindAll("button").Single(button => button.TextContent == "Reload model preferences").ClickAsync();
        AssertDraft(view, preparedAddress, preparedModel);
    }

    [Fact]
    public async Task Test_model_rejects_a_stale_artifact_then_probes_the_refreshed_held_version_without_enabling_it()
    {
        await using var scratch = TestTempDirectory.Create("code-stale-test-artifact");
        var paths = new SwarmCodeDataPaths(scratch.Combine("profile"));
        var store = new ModelSourcesStore(paths);
        using var endpoint = new PullEndpoint(store);
        endpoint.First.Installed = true;
        var client = new OllamaSetupClient(endpoint);
        await using var downloads = new OllamaDownloadCoordinator(store, client, NullLogger<OllamaDownloadCoordinator>.Instance);
        await using var app = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance,
            new EncryptedTestKeyStore(), ollamaDownloads: downloads);
        await using var screen = Screen(app, client, downloads, endpoint);
        var view = screen.Render<OllamaSetupPanel>();
        var testSelector = $"button[aria-label='Test model {Model}']";
        view.WaitForAssertion(() => Assert.False(view.Find(testSelector).HasAttribute("disabled")));
        var staleTest = view.Find(testSelector);

        // Use a separate store owner for the same profile, without updating the mounted panel.
        var otherOwner = new ModelSourcesStore(paths);
        var replacementDigest = new string('b', 64);
        using (var pull = await otherOwner.BeginPullAsync(otherOwner.Read(), OllamaSetupClient.DefaultEndpoint, Model, client))
        {
            endpoint.First.Complete(replacementDigest);
            await foreach (var _ in client.PullAsync(pull.Artifact.Endpoint, pull.Artifact.Model)) { }
            await otherOwner.FinishPullAsync(pull, client);
        }

        await staleTest.ClickAsync();
        Assert.Equal(0, endpoint.InferenceCount);
        Assert.Contains("Model sources changed", view.Find("[role=status]").TextContent);

        await view.FindAll("button").Single(button => button.TextContent == "Check connection").ClickAsync();
        Assert.Contains("Installed and held", view.Markup);
        Assert.False(view.Find(testSelector).HasAttribute("disabled"));
        await view.Find(testSelector).ClickAsync();

        Assert.Equal(1, endpoint.InferenceCount);
        Assert.Contains("Passed a real local tool-call test", view.Markup);
        var completed = Assert.Single(store.Read().ManagedArtifacts);
        Assert.Equal(ManagedOllamaState.Downloaded, completed.State);
        Assert.True(ManagedOllamaArtifact.SameDigest(Digest, completed.AdmittedDigest));
        Assert.True(ManagedOllamaArtifact.SameDigest(replacementDigest, completed.InstalledDigest));
    }

    [Fact]
    public async Task Legacy_panel_can_retry_an_unverified_probe_and_saved_evidence_survives_restart()
    {
        await using var scratch = TestTempDirectory.Create("code-saved-tool-test-panel");
        var paths = new SwarmCodeDataPaths(scratch.Combine("profile"));
        var store = new ModelSourcesStore(paths);
        Directory.CreateDirectory(paths.RootDirectory);
        await File.WriteAllTextAsync(store.FilePath, """{"revision":0,"sources":[],"preferLocalModelsOnDecline":false}""");
        using var endpoint = new PullEndpoint(store);
        endpoint.First.Installed = true;
        var client = new OllamaSetupClient(endpoint);
        var testSelector = $"button[aria-label='Test model {Model}']";

        await using (var downloads = new OllamaDownloadCoordinator(store, client, NullLogger<OllamaDownloadCoordinator>.Instance))
        await using (var app = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance,
                         new EncryptedTestKeyStore(), ollamaDownloads: downloads))
        await using (var screen = Screen(app, client, downloads, endpoint))
        {
            var view = screen.Render<OllamaSetupPanel>();
            view.WaitForAssertion(() => Assert.False(view.Find(testSelector).HasAttribute("disabled")));
            Assert.Contains("Tool test · Untested", view.Markup);
            await SetDraftAsync(view, SecondAddress, SecondModel);
            endpoint.ProbeReply = """{"model":"fixture-abliterated:latest","done":false,"message":{"tool_calls":[{"function":{"name":"report_ready","arguments":{"ready":true}}}]}}""";
            await view.Find(testSelector).ClickAsync();
            Assert.Contains("tool test response could not be verified", view.Find("[role=status]").TextContent);
            Assert.Contains("Tool test · Untested", view.Markup);
            AssertDraft(view, SecondAddress, SecondModel);
            var assignedGeneration = store.Read().Generation;
            Assert.NotEqual(Guid.Empty, assignedGeneration);

            endpoint.ProbeReply = null;
            await view.Find(testSelector).ClickAsync();
            AssertDraft(view, SecondAddress, SecondModel);
            Assert.Contains("Saved tool test · Passed", view.Find(".ollama-list").TextContent);
            await view.Find(testSelector).ClickAsync();
            Assert.Equal(3, endpoint.InferenceCount);
            Assert.Equal(assignedGeneration, store.Read().Generation);
            AssertDraft(view, SecondAddress, SecondModel);
        }

        await using var nextDownloads = new OllamaDownloadCoordinator(store, client, NullLogger<OllamaDownloadCoordinator>.Instance);
        await using var nextApp = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance,
            new EncryptedTestKeyStore(), ollamaDownloads: nextDownloads);
        await using var nextScreen = Screen(nextApp, client, nextDownloads, endpoint);
        var reopened = nextScreen.Render<OllamaSetupPanel>();
        reopened.WaitForAssertion(() => Assert.Contains("Saved tool test · Passed", reopened.Find(".ollama-list").TextContent));
        Assert.True(DateTimeOffset.TryParse(reopened.Find(".ollama-list time").GetAttribute("datetime"), out _));
        Assert.Equal(Digest, reopened.Find(".ollama-list details code").TextContent);
        Assert.Equal(3, endpoint.InferenceCount);

        endpoint.First.Complete(new string('b', 64));
        await reopened.FindAll("button").Single(button => button.TextContent == "Check connection").ClickAsync();
        Assert.Contains("Tool test · Untested", reopened.Find(".ollama-list").TextContent);
        Assert.DoesNotContain("Saved tool test", reopened.Find(".ollama-list").TextContent);
        Assert.Equal(3, endpoint.InferenceCount);
    }

    [Fact]
    public async Task Cancelling_from_reopened_settings_releases_the_stream_and_retains_the_hold()
    {
        await using var scratch = TestTempDirectory.Create("code-cancel-download-panel");
        var paths = new SwarmCodeDataPaths(scratch.Combine("profile"));
        var store = new ModelSourcesStore(paths);
        using var endpoint = new PullEndpoint(store);
        var client = new OllamaSetupClient(endpoint);
        await using var downloads = new OllamaDownloadCoordinator(store, client, NullLogger<OllamaDownloadCoordinator>.Instance);
        await using var app = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance,
            new EncryptedTestKeyStore(), ollamaDownloads: downloads);

        await using (var firstScreen = Screen(app, client, downloads, endpoint))
        {
            var first = firstScreen.Render<OllamaSetupPanel>();
            await BeginAsync(first);
            await endpoint.First.ReadingTail.Task.WaitAsync(Wait);
        }
        await using var reopened = Screen(app, client, downloads, endpoint);
        var view = reopened.Render<OllamaSetupPanel>();
        view.WaitForAssertion(() => AssertProgressAndCancel(view));
        await view.FindAll("button").Single(button => button.TextContent == "Cancel download").ClickAsync();

        await endpoint.First.TransportStopped.Task.WaitAsync(Wait);
        view.WaitForAssertion(() => Assert.Contains("Download connection cancelled.", view.Markup));
        Assert.Equal(OllamaDownloadPhase.Cancelled, downloads.Current?.Phase);
        Assert.Equal(ManagedOllamaState.Pulling, Assert.Single(store.Read().ManagedArtifacts).State);
        Assert.Empty(store.Read().Sources);
    }

    [Fact]
    public async Task App_shutdown_cancels_and_drains_active_download_and_rejects_new_work()
    {
        await using var scratch = TestTempDirectory.Create("code-download-shutdown");
        var paths = new SwarmCodeDataPaths(scratch.Combine("profile"));
        var store = new ModelSourcesStore(paths);
        using var endpoint = new PullEndpoint(store);
        var client = new OllamaSetupClient(endpoint);
        await using var downloads = new OllamaDownloadCoordinator(store, client, NullLogger<OllamaDownloadCoordinator>.Instance);
        var app = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance,
            new EncryptedTestKeyStore(), ollamaDownloads: downloads);
        try
        {
            Assert.True(downloads.TryStart(store.Read(), OllamaSetupClient.DefaultEndpoint, Model));
            await endpoint.First.ReadingTail.Task.WaitAsync(Wait);
            Assert.False(downloads.TryStart(store.Read(), OllamaSetupClient.DefaultEndpoint, "second-model"));
            downloads.Cancel(Guid.NewGuid());
            Assert.False(endpoint.First.TransportStopped.Task.IsCompleted);
        }
        finally { await app.DisposeAsync(); }

        Assert.True(endpoint.First.TransportStopped.Task.IsCompletedSuccessfully);
        Assert.Equal(OllamaDownloadPhase.Cancelled, downloads.Current?.Phase);
        Assert.False(downloads.TryStart(store.Read(), OllamaSetupClient.DefaultEndpoint, Model));
        Assert.Equal(1, endpoint.PullCount);
    }

    private static BunitContext Screen(AppState app, OllamaSetupClient client, OllamaDownloadCoordinator downloads, PullEndpoint endpoint)
    {
        var screen = new BunitContext();
        screen.Services.AddSingleton(app);
        screen.Services.AddSingleton(client);
        screen.Services.AddSingleton(downloads);
        screen.Services.AddSingleton(new OpenModelDiscovery(endpoint));
        return screen;
    }

    private static async Task BeginAsync(IRenderedComponent<OllamaSetupPanel> panel)
    {
        panel.WaitForAssertion(() => Assert.Contains("Ollama answered.", panel.Markup));
        await panel.Find("#ollama-model").ChangeAsync(new ChangeEventArgs { Value = Model });
        await panel.FindAll("button").Single(button => button.TextContent == "Download model").ClickAsync();
    }

    private static async Task SetDraftAsync(IRenderedComponent<OllamaSetupPanel> panel, string address, string model)
    {
        await panel.Find("#ollama-address").ChangeAsync(new ChangeEventArgs { Value = address });
        await panel.Find("#ollama-model").ChangeAsync(new ChangeEventArgs { Value = model });
    }

    private static void AssertDraft(IRenderedComponent<OllamaSetupPanel> panel, string address, string model)
    {
        Assert.Equal(address, panel.Find("#ollama-address").GetAttribute("value"));
        Assert.Equal(model, panel.Find("#ollama-model").GetAttribute("value"));
    }

    private static void AssertProgressAndCancel(IRenderedComponent<OllamaSetupPanel> panel)
    {
        Assert.Contains("Current layer", panel.Markup);
        Assert.Equal("25", panel.Find("progress").GetAttribute("value"));
        Assert.False(panel.FindAll("button").Single(button => button.TextContent == "Cancel download").HasAttribute("disabled"));
    }

    private sealed class PullEndpoint(ModelSourcesStore store) : HttpMessageHandler, IHttpClientFactory
    {
        public PullTarget First { get; } = new(OllamaSetupClient.DefaultEndpoint, Model, Digest);
        public PullTarget Second { get; } = new(SecondAddress, SecondModel, new string('e', 64));
        public int PullCount;
        public int InferenceCount;
        public volatile string? ProbeReply;

        public HttpClient CreateClient(string name = "") => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            var address = uri.GetLeftPart(UriPartial.Authority);
            var target = address == First.Address ? First : address == Second.Address ? Second
                : throw new InvalidOperationException("Unexpected fixture address: " + address);
            if (uri.AbsolutePath == "/api/pull")
            {
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Assert.Equal(target.Model, payload.RootElement.GetProperty("model").GetString());
                Interlocked.Increment(ref PullCount);
                target.HoldAtDispatch = store.Read().ManagedArtifacts.Single(row => row.Matches(address, target.Model));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new PullStream(target)) };
            }

            if (uri.AbsolutePath == "/api/chat") Interlocked.Increment(ref InferenceCount);
            var json = uri.AbsolutePath switch
            {
                "/api/version" => """{"version":"fixture"}""",
                "/api/tags" when target.Installed => $$"""{"models":[{"name":"{{target.Model}}","digest":"{{target.Digest}}","size":4}]}""",
                "/api/tags" => """{"models":[]}""",
                "/api/show" => """{"capabilities":["tools"],"model_info":{"general.architecture":"fixture","general.parameter_count":100}}""",
                "/api/chat" => ProbeReply ?? JsonSerializer.Serialize(new
                {
                    model = target.Model,
                    done = true,
                    message = new { tool_calls = new[] { new { function = new { name = "report_ready", arguments = new { ready = true } } } } },
                }),
                _ => throw new InvalidOperationException("Unexpected fixture request: " + uri.AbsolutePath),
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class PullTarget(string address, string model, string digest)
    {
        public string Address { get; } = address;
        public string Model { get; } = model;
        public string Digest { get; private set; } = digest;
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadingTail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TransportStopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManagedOllamaArtifact? HoldAtDispatch { get; set; }
        public volatile bool Installed;

        public void Complete(string? newDigest = null)
        {
            if (newDigest is not null) Digest = newDigest;
            Installed = true;
            Finish.TrySetResult();
        }
    }

    private sealed class PullStream(PullTarget target) : Stream
    {
        private int _chunk;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_chunk == 0)
            {
                _chunk++;
                return CopyLine("""{"status":"pulling layer","completed":1,"total":4}""", buffer);
            }
            if (_chunk > 1) return 0;
            target.ReadingTail.TrySetResult();
            try { await target.Finish.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { target.TransportStopped.TrySetResult(); throw; }
            _chunk++;
            return CopyLine("""{"status":"success"}""", buffer);
        }

        private static int CopyLine(string line, Memory<byte> buffer)
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            bytes.AsMemory().CopyTo(buffer);
            return bytes.Length;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
