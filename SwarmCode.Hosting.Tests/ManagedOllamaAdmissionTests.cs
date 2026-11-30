using System.IO.Pipelines;
using System.Net;
using System.Text.Json;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.LocalRuntime;
using SwarmCore.LlmRouting.Providers;

namespace SwarmCode.Hosting.Tests;

public sealed class ManagedOllamaAdmissionTests : TempDirTest
{
    private const string Endpoint = "http://127.0.0.1:11434";
    private const string Model = "community/abliterated:latest";

    [Fact]
    public async Task Old_fallback_and_unbound_override_cannot_send_replacement_even_after_another_process_activates_it()
    {
        using var daemon = new Daemon();
        var setup = new OllamaSetupClient(daemon);
        var writer = new ModelSourcesStore(Paths);
        var reader = new ModelSourcesStore(Paths);
        var runtime = Runtime(daemon, reader);
        var original = await LanesAsync(reader, setup);
        var old = Assert.Single(original).ArtifactBinding!;
        using var oldRun = OllamaArtifactSnapshot.Enter([old]);
        await ChatAsync(runtime);
        using (var pull = await writer.BeginPullAsync(writer.Read(), Endpoint, Model, setup))
        {
            Assert.Equal("a", pull.Artifact.AdmittedDigest);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reader.BeginPullAsync(reader.Read(), Endpoint, Model, setup));
            daemon.Digest = "b";
            Assert.Empty(await LanesAsync(reader, setup));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ChatAsync(runtime));
            await writer.FinishPullAsync(pull, setup);
        }
        var downloaded = reader.Read();
        var row = Assert.Single(downloaded.ManagedArtifacts);
        Assert.Equal("b", row.InstalledDigest);
        Assert.Equal("a", row.AdmittedDigest);
        Assert.Empty(downloaded.Sources);
        Assert.Empty(await LanesAsync(reader, setup));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ChatAsync(runtime));
        await reader.ActivateAsync(downloaded, row, setup);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ChatAsync(runtime));
        using (OllamaArtifactSnapshot.Enter([]))
            await Assert.ThrowsAsync<InvalidOperationException>(() => ChatAsync(runtime, "registry.ollama.ai/community/abliterated"));
        var fresh = Assert.Single(await LanesAsync(reader, setup)).ArtifactBinding!;
        var results = await Task.WhenAll(Task.Run(async () =>
        {
            using var accepted = OllamaArtifactSnapshot.Enter([fresh]);
            await Task.Yield();
            return (await ChatAsync(runtime)).Text;
        }), Task.Run(async () =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => ChatAsync(runtime));
            return "old held";
        }));
        Assert.Equal(["ok", "old held"], results);
        Assert.Equal(["a", "b"], daemon.Executed);
        daemon.Digest = "c";
        using (OllamaArtifactSnapshot.Enter([fresh]))
            await Assert.ThrowsAsync<InvalidOperationException>(() => ChatAsync(runtime));
        Assert.Equal(2, daemon.Executed.Count);
    }

    [Fact]
    public async Task Ambiguous_pull_retains_hold_across_restart_and_retired_completion_cannot_overwrite_explicit_retry()
    {
        using var daemon = new Daemon { Digest = null };
        var setup = new OllamaSetupClient(daemon);
        var store = new ModelSourcesStore(Paths);
        var old = await store.BeginPullAsync(store.Read(), Endpoint, Model, setup);
        var saved = store.Read();
        Assert.Null(old.Artifact.AdmittedDigest);
        old.Dispose();
        var restarted = new ModelSourcesStore(Paths);
        Assert.Equal(ManagedOllamaState.Pulling, Assert.Single(restarted.Read().ManagedArtifacts).State);
        daemon.Digest = "b";
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ActivateAsync(saved, old.Artifact, setup));
        using var next = await restarted.BeginPullAsync(saved, Endpoint, Model, setup);
        Assert.NotEqual(old.OperationId, next.OperationId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.FinishPullAsync(old, setup));
        var finished = await restarted.FinishPullAsync(next, setup);
        Assert.Null(finished.AdmittedDigest);
        next.Dispose();
        var baseline = restarted.Read();
        await store.SaveAsync(baseline with { PreferLocalModelsOnDecline = false, ManagedArtifacts = [] });
        Assert.Equal(finished, Assert.Single(store.Read().ManagedArtifacts));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ActivateAsync(baseline, finished, setup));
        daemon.Digest = "c";
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ActivateAsync(restarted.Read(), finished, setup));
        Assert.False(restarted.Read().PreferLocalModelsOnDecline);
    }

    [Fact]
    public async Task Same_revision_recreated_document_rejects_old_writer_and_missing_initialized_policy_blocks_transport()
    {
        using var daemon = new Daemon();
        var store = new ModelSourcesStore(Paths);
        var virgin = store.Read();
        await store.SaveAsync(virgin);
        var stale = store.Read();
        File.Delete(store.FilePath);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(virgin));
        await store.SaveAsync(store.Read());
        Assert.Equal(stale.Revision, store.Read().Revision);
        Assert.NotEqual(stale.Generation, store.Read().Generation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(stale));
        using var pull = await store.BeginPullAsync(store.Read(), Endpoint, Model, new(daemon));
        File.Delete(store.FilePath);
        var restarted = new ModelSourcesStore(Paths);
        await Assert.ThrowsAsync<InvalidDataException>(() => ChatAsync(Runtime(daemon, restarted)));
        Assert.Empty(daemon.Executed);
        Assert.False(File.Exists(store.FilePath));
    }

    [Fact]
    public async Task Restoring_an_older_identity_marker_cannot_hide_the_durable_download_hold()
    {
        using var daemon = new Daemon();
        var store = new ModelSourcesStore(Paths);
        await store.SaveAsync(store.Read());
        var markerPath = store.FilePath + ".identity";
        var oldMarker = await File.ReadAllBytesAsync(markerPath);
        using var pull = await store.BeginPullAsync(store.Read(), Endpoint, Model, new(daemon));
        daemon.Digest = "b";
        await File.WriteAllBytesAsync(markerPath, oldMarker);
        var restarted = new ModelSourcesStore(Paths);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ChatAsync(Runtime(daemon, restarted)));
        Assert.Empty(daemon.Executed);
    }

    [Fact]
    public async Task First_pull_waits_for_a_previously_unmanaged_physical_request()
    {
        using var daemon = new Daemon { GateChat = true };
        var store = new ModelSourcesStore(Paths);
        var chat = ChatAsync(Runtime(daemon, store));
        await daemon.ChatEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var start = store.BeginPullAsync(store.Read(), Endpoint, Model, new(daemon));
        try
        {
            await daemon.Inventoried.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(start.IsCompleted);
            Assert.Empty(store.Read().ManagedArtifacts);
        }
        finally { daemon.ReleaseChat.TrySetResult(); }
        await chat;
        using var pull = await start.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ManagedOllamaState.Pulling, Assert.Single(store.Read().ManagedArtifacts).State);
    }

    [Fact]
    public async Task Compatible_final_wire_model_shares_the_first_pull_fence_and_checks_the_activated_digest()
    {
        using var daemon = new Daemon { GateChat = true };
        var store = new ModelSourcesStore(Paths);
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IOllamaArtifactAdmission>(store);
        ManagedOllamaCompatibleHandler.Register(services);
        services.AddHttpClient("compatible").ConfigurePrimaryHttpMessageHandler(() => daemon);
        services.AddHttpClient("SwarmCore.ManagedOllama.Direct").ConfigurePrimaryHttpMessageHandler(() => daemon);
        await using var root = services.BuildServiceProvider();
        using var client = root.GetRequiredService<IHttpClientFactory>().CreateClient("compatible");
        Task<HttpResponseMessage> Send() => client.PostAsJsonAsync(Endpoint + "/v1/chat/completions",
            new { model = "registry.ollama.ai/community/abliterated", messages = new[] { new { role = "user", content = "fixture" } } });
        using var old = OllamaArtifactSnapshot.Enter([new(Endpoint, Model, "a")]);
        var active = Send();
        await daemon.ChatEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var setup = new OllamaSetupClient(daemon);
        var begin = store.BeginPullAsync(store.Read(), Endpoint, Model, setup);
        try
        {
            await daemon.Inventoried.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(begin.IsCompleted);
        }
        finally { daemon.ReleaseChat.TrySetResult(); }
        using var initial = await active;
        using var pull = await begin;
        daemon.Digest = "b";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send());
        var row = await store.FinishPullAsync(pull, setup);
        pull.Dispose();
        await store.ActivateAsync(store.Read(), row, setup);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send());
        using var fresh = OllamaArtifactSnapshot.Enter([new(Endpoint, Model, "b")]);
        using var accepted = await Send();
        Assert.True(accepted.IsSuccessStatusCode);
        daemon.Digest = "c";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send());
        Assert.Equal(["a", "b"], daemon.Executed);
    }

    [Fact]
    public async Task Same_generation_and_key_cannot_roll_back_a_new_hold_and_interrupted_publication_can_finish()
    {
        using var daemon = new Daemon();
        var store = new ModelSourcesStore(Paths);
        var setup = new OllamaSetupClient(daemon);
        using (var first = await store.BeginPullAsync(store.Read(), Endpoint, Model, setup))
            await store.FinishPullAsync(first, setup);
        await store.ActivateAsync(store.Read(), Assert.Single(store.Read().ManagedArtifacts), setup);
        var active = await File.ReadAllBytesAsync(store.FilePath);
        using var next = await store.BeginPullAsync(store.Read(), Endpoint, Model, setup);
        var held = await File.ReadAllBytesAsync(store.FilePath);
        await File.WriteAllBytesAsync(store.FilePath, active);
        using var selected = OllamaArtifactSnapshot.Enter([new(Endpoint, Model, "a")]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ChatAsync(Runtime(daemon, store)));
        Assert.Empty(daemon.Executed);

        // Simulate death after publishing the committed witness, before replacing the source.
        await File.WriteAllBytesAsync(store.FilePath + ".pending", held);
        var restart = new ModelSourcesStore(Paths);
        Assert.Equal(ManagedOllamaState.Pulling, Assert.Single(restart.Read().ManagedArtifacts).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ChatAsync(Runtime(daemon, restart)));
        await restart.FinishPullAsync(next, setup);
        Assert.Equal(ManagedOllamaState.Downloaded, Assert.Single(restart.Read().ManagedArtifacts).State);
        Assert.False(File.Exists(store.FilePath + ".pending"));
        Assert.Empty(daemon.Executed);
    }

    [Fact]
    public async Task Selected_managed_endpoint_cannot_be_replaced_by_a_different_configured_node()
    {
        using var daemon = new Daemon();
        var store = new ModelSourcesStore(Paths);
        var setup = new OllamaSetupClient(daemon);
        using (var pull = await store.BeginPullAsync(store.Read(), Endpoint, Model, setup))
            await store.FinishPullAsync(pull, setup);
        await store.ActivateAsync(store.Read(), Assert.Single(store.Read().ManagedArtifacts), setup);
        var other = new OllamaLlmProvider(NullLogger<OllamaLlmProvider>.Instance, daemon,
            Options.Create(new OllamaProviderOptions { Endpoint = Endpoint, Nodes = [new() { Name = "alternate", Endpoint = "http://other.example:11434" }] }),
            artifactAdmission: store);
        daemon.Digest = "b";
        using (OllamaArtifactSnapshot.Enter([new(Endpoint, Model, "a")]))
            await Assert.ThrowsAsync<InvalidOperationException>(() => ChatAsync(other));
        Assert.Empty(daemon.Executed);
        await ChatAsync(other);
        Assert.Equal(["b"], daemon.Executed);
    }

    [Fact]
    public async Task Setup_probe_requires_the_displayed_digest_and_allows_only_exact_completed_download()
    {
        using var daemon = new Daemon();
        var store = new ModelSourcesStore(Paths);
        var setup = new OllamaSetupClient(daemon);
        var shown = store.Read();
        using var pull = await store.BeginPullAsync(shown, Endpoint, Model, setup);
        daemon.Digest = "b";
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.TestArtifactAsync(shown, Endpoint, Model, "a", setup));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.TestArtifactAsync(store.Read(), Endpoint, Model, "b", setup));
        var completed = await store.FinishPullAsync(pull, setup);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.TestArtifactAsync(store.Read(), Endpoint, Model, "a", setup));
        daemon.Digest = "c";
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.TestArtifactAsync(store.Read(), Endpoint, Model, "b", setup));
        Assert.Empty(daemon.Executed);
        daemon.Digest = "b";
        await store.TestArtifactAsync(store.Read(), Endpoint, Model, "b", setup);
        Assert.Equal(["b"], daemon.Executed);
        Assert.Equal(completed, Assert.Single(store.Read().ManagedArtifacts));
    }

    [Theory]
    [InlineData(false, false, "read")]
    [InlineData(true, false, "read")]
    [InlineData(true, true, "read")]
    [InlineData(true, false, "dispose")]
    [InlineData(true, true, "cancel")]
    public async Task Response_body_fences_its_tag_through_completion_or_disposal(bool compatible, bool managed, string finish)
    {
        using var daemon = new Daemon { ChatBody = new Pipe() };
        var store = new ModelSourcesStore(Paths);
        if (managed)
        {
            var setup = new OllamaSetupClient(daemon);
            using (var first = await store.BeginPullAsync(store.Read(), Endpoint, Model, setup))
                await store.FinishPullAsync(first, setup);
            await store.ActivateAsync(store.Read(), Assert.Single(store.Read().ManagedArtifacts), setup);
        }
        using var snapshot = OllamaArtifactSnapshot.Enter([new(Endpoint, Model, "a")]);
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<IOllamaArtifactAdmission>(store);
        ManagedOllamaCompatibleHandler.Register(services);
        services.AddHttpClient("compatible").ConfigurePrimaryHttpMessageHandler(() => daemon);
        services.AddHttpClient("SwarmCore.ManagedOllama.Direct").ConfigurePrimaryHttpMessageHandler(() => daemon);
        await using var root = services.BuildServiceProvider();
        using var client = root.GetRequiredService<IHttpClientFactory>().CreateClient("compatible");
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint + "/v1/chat/completions")
            { Content = JsonContent.Create(new { model = Model, messages = Array.Empty<object>() }) };
        var native = compatible ? null : ChatAsync(Runtime(daemon, store));
        using var response = compatible ? await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead) : null;
        await daemon.ChatEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var begin = store.BeginPullAsync(store.Read(), Endpoint, Model, new(daemon));
        try
        {
            await daemon.Inventoried.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(begin.IsCompleted);
            using var other = await store.AdmitAsync(Endpoint, "another-tag", null, default).WaitAsync(TimeSpan.FromSeconds(2));
            if (finish == "dispose") response!.Dispose();
            else if (finish == "cancel")
            {
                using var stream = await response!.Content.ReadAsStreamAsync();
                using var cancel = new CancellationTokenSource();
                var read = stream.ReadAsync(new byte[1].AsMemory(), cancel.Token).AsTask();
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            }
            else
            {
                await daemon.ChatBody.Writer.WriteAsync("""{"model":"community/abliterated:latest","done":true,"message":{"role":"assistant","content":"ok"}}"""u8.ToArray());
                await daemon.ChatBody.Writer.CompleteAsync();
                if (native is not null) await native;
                else
                {
                    using var stream = await response!.Content.ReadAsStreamAsync();
                    await stream.CopyToAsync(Stream.Null);
                }
            }
            using var pull = await begin.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ManagedOllamaState.Pulling, pull.Artifact.State);
        }
        finally { response?.Dispose(); await daemon.ChatBody.Writer.CompleteAsync(); }
    }

    private static async Task<IReadOnlyList<CodingLane>> LanesAsync(ModelSourcesStore store, OllamaSetupClient setup)
    {
        var inventory = await setup.InventoryAsync(Endpoint);
        var saved = store.Read();
        return OllamaCodingLanes.Merge([], Endpoint, inventory.Models, saved.LocalModels, saved.PreferLocalModelsOnDecline, saved.ManagedArtifacts);
    }

    private static OllamaLlmProvider Runtime(Daemon daemon, ModelSourcesStore store) => new(
        NullLogger<OllamaLlmProvider>.Instance, daemon, Options.Create(new OllamaProviderOptions { Endpoint = Endpoint, AutoPullMissingModels = false }), artifactAdmission: store);

    private static Task<ChatToolUseResponse> ChatAsync(OllamaLlmProvider runtime, string model = Model) =>
        runtime.ToolUseProvider.ChatAsync(new()
        {
            Options = new() { OverrideProvider = "Ollama", OverrideModel = model, DisableFallback = true },
            Messages = [ChatMessage.Text(ChatRole.User, "fixture work")], Tools = []
        }, default);

    private sealed class Daemon : HttpMessageHandler, IHttpClientFactory
    {
        public string? Digest = "a";
        public List<string?> Executed { get; } = [];
        public bool GateChat;
        public Pipe? ChatBody;
        public TaskCompletionSource ChatEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseChat { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Inventoried { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string json;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/version": json = """{"version":"0.13.0"}"""; break;
                case "/api/ps": json = """{"models":[]}"""; break;
                case "/api/tags":
                    json = JsonSerializer.Serialize(new { models = Digest is null ? [] : new[] { new { name = Model, digest = Digest, size = 100 } } });
                    break;
                case "/api/show":
                    Inventoried.TrySetResult();
                    json = """{"capabilities":["completion","tools"],"model_info":{"general.architecture":"llama"}}""";
                    break;
                case "/v1/chat/completions":
                case "/api/chat":
                    ChatEntered.TrySetResult();
                    if (GateChat) await ReleaseChat.Task.WaitAsync(ct);
                    Executed.Add(Digest);
                    if (ChatBody is not null) return new(HttpStatusCode.OK) { Content = new StreamContent(ChatBody.Reader.AsStream()) };
                    json = """{"model":"community/abliterated:latest","message":{"role":"assistant","content":"ok"},"done":true,"done_reason":"stop","prompt_eval_count":2,"eval_count":1}""";
                    break;
                default: throw new InvalidOperationException("Unexpected fixture request: " + request.RequestUri.AbsolutePath);
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
