using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCode.Hosting.Tests;

[Trait("LlmMode", "Mock")]
public sealed class OllamaToolProbeEvidenceTests : TempDirTest
{
    private const string Endpoint = OllamaSetupClient.DefaultEndpoint;
    private const string Model = "fixture:latest";
    private const string LegacyDocument = """{"revision":0,"sources":[],"preferLocalModelsOnDecline":false}""";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Legacy_probe_initializes_identity_once_and_only_saves_exact_evidence()
    {
        var store = new ModelSourcesStore(Paths);
        await SeedLegacyAsync(store);
        using var daemon = new Daemon();
        var client = new OllamaSetupClient(daemon);
        var baseline = store.Read();
        Assert.Equal(Guid.Empty, baseline.Generation);

        var evidence = await store.TestArtifactAndSaveAsync(baseline, Endpoint, Model, "a", client);

        var reopened = new ModelSourcesStore(Paths);
        var current = reopened.Read();
        Assert.NotEqual(Guid.Empty, current.Generation);
        Assert.Equal(1, current.Revision);
        Assert.False(current.PreferLocalModelsOnDecline);
        Assert.Empty(current.Sources);
        Assert.Empty(current.ManagedArtifacts);
        Assert.Equal(evidence, Assert.Single(reopened.ReadToolProbeEvidence(current)));
        Assert.Equal(OllamaToolProbeKey.Create(Endpoint + "/", "fixture", " A "), evidence.Key);
        Assert.NotEqual(OllamaToolProbeKey.Create("http://localhost:11434", Model, "a"), evidence.Key);
        Assert.Equal(OllamaToolProbeVerdict.Passed, evidence.Result.Verdict);
        Assert.Equal(TimeSpan.Zero, evidence.Result.CompletedUtc.Offset);
        Assert.True(evidence.Result.Duration > TimeSpan.Zero);
        var bytes = await File.ReadAllTextAsync(store.FilePath + ".probes");
        Assert.DoesNotContain("raw fixture model content", bytes);
        Assert.DoesNotContain("report_ready", bytes);
        Assert.Equal(1, daemon.ChatCount);

        var savedSources = await File.ReadAllTextAsync(store.FilePath);
        daemon.Passes = false;
        var failed = await reopened.TestArtifactAndSaveAsync(current, Endpoint, Model, "a", client);
        Assert.Equal(OllamaToolProbeVerdict.Failed, failed.Result.Verdict);
        Assert.Equal(failed, Assert.Single(store.ReadToolProbeEvidence(store.Read())));
        Assert.Equal(savedSources, await File.ReadAllTextAsync(store.FilePath));
    }

    [Fact]
    public async Task Older_pass_cannot_replace_a_newer_completed_failure()
    {
        var store = new ModelSourcesStore(Paths);
        await store.SaveAsync(store.Read());
        using var daemon = new Daemon { HoldChatNumber = 1 };
        var client = new OllamaSetupClient(daemon);
        var older = store.TestArtifactAndSaveAsync(store.Read(), Endpoint, Model, "a", client);
        try
        {
            await daemon.HeldChatEntered.Task.WaitAsync(Wait);
            daemon.Passes = false;
            var otherOwner = new ModelSourcesStore(Paths);
            var newer = await otherOwner.TestArtifactAndSaveAsync(otherOwner.Read(), Endpoint, Model, "a", client);
            Assert.Equal(OllamaToolProbeVerdict.Failed, newer.Result.Verdict);
        }
        finally { daemon.ReleaseChat.TrySetResult(); }

        var stale = await Assert.ThrowsAsync<InvalidOperationException>(() => older.WaitAsync(Wait));
        Assert.Contains("Tool test evidence changed", stale.Message);
        Assert.Equal(OllamaToolProbeVerdict.Failed, Assert.Single(store.ReadToolProbeEvidence(store.Read())).Result.Verdict);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Competing_source_write_or_same_revision_recreation_blocks_legacy_probe_commit(bool recreate)
    {
        var store = new ModelSourcesStore(Paths);
        await SeedLegacyAsync(store);
        using var daemon = new Daemon { HoldChatNumber = 1 };
        var client = new OllamaSetupClient(daemon);
        var testing = store.TestArtifactAndSaveAsync(store.Read(), Endpoint, Model, "a", client);
        try
        {
            await daemon.HeldChatEntered.Task.WaitAsync(Wait);
            var writer = new ModelSourcesStore(Paths);
            var running = writer.Read();
            Assert.NotEqual(Guid.Empty, running.Generation);
            if (recreate) File.Delete(store.FilePath);
            await writer.SaveAsync(writer.Read() with { PreferLocalModelsOnDecline = true });
            if (recreate)
            {
                Assert.Equal(running.Revision, writer.Read().Revision);
                Assert.NotEqual(running.Generation, writer.Read().Generation);
            }
        }
        finally { daemon.ReleaseChat.TrySetResult(); }

        await Assert.ThrowsAsync<InvalidOperationException>(() => testing.WaitAsync(Wait));
        Assert.Empty(store.ReadToolProbeEvidence(store.Read()));
        Assert.True(store.Read().PreferLocalModelsOnDecline);
    }

    [Fact]
    public async Task Cancelled_interrupted_and_replaced_artifact_runs_leave_the_last_valid_result()
    {
        var store = new ModelSourcesStore(Paths);
        await store.SaveAsync(store.Read());
        using var daemon = new Daemon { HoldChatNumber = 2 };
        var client = new OllamaSetupClient(daemon);
        var baseline = store.Read();
        var first = await store.TestArtifactAndSaveAsync(baseline, Endpoint, Model, "a", client);
        using var cancel = new CancellationTokenSource();
        var cancelled = store.TestArtifactAndSaveAsync(baseline, Endpoint, Model, "a", client, cancel.Token);
        await daemon.HeldChatEntered.Task.WaitAsync(Wait);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Wait));

        daemon.IncompleteResponse = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => store.TestArtifactAndSaveAsync(baseline, Endpoint, Model, "a", client));
        daemon.IncompleteResponse = false;
        daemon.ReplaceOnChat = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.TestArtifactAndSaveAsync(baseline, Endpoint, Model, "a", client));

        var saved = Assert.Single(store.ReadToolProbeEvidence(store.Read()));
        Assert.Equal(first, saved);
        Assert.NotEqual(OllamaToolProbeKey.Create(Endpoint, Model, "b"), saved.Key);
    }

    [Fact]
    public async Task Nonterminal_or_wrong_model_reply_cannot_replace_saved_evidence()
    {
        var store = new ModelSourcesStore(Paths);
        await store.SaveAsync(store.Read());
        using var daemon = new Daemon();
        var client = new OllamaSetupClient(daemon);
        var baseline = store.Read();
        var prior = await store.TestArtifactAndSaveAsync(baseline, Endpoint, Model, "a", client);

        foreach (var (model, done) in new (string?, bool?)[] { (Model, false), (Model, null), ("other:latest", true), (null, true) })
        {
            var reply = JsonNode.Parse("""{"message":{"tool_calls":[{"function":{"name":"report_ready","arguments":{"ready":true}}}]}}""")!;
            if (model is not null) reply["model"] = model;
            if (done is not null) reply["done"] = done.Value;
            daemon.OverrideReply = reply.ToJsonString();

            await Assert.ThrowsAsync<InvalidDataException>(() => store.TestArtifactAndSaveAsync(baseline, Endpoint, Model, "a", client));
            Assert.Equal(prior, Assert.Single(store.ReadToolProbeEvidence(baseline)));
        }

        daemon.OverrideReply = """{"model":"fixture:latest","done":true,"error":"interrupted","message":{"tool_calls":[{"function":{"name":"report_ready","arguments":{"ready":true}}}]}}""";
        await Assert.ThrowsAsync<InvalidDataException>(() => store.TestArtifactAndSaveAsync(baseline, Endpoint, Model, "a", client));
        Assert.Equal(prior, Assert.Single(store.ReadToolProbeEvidence(baseline)));

        var duplicates = new[]
        {
            """{"model":"fixture:latest","done":false,"done":true,"message":{"tool_calls":[{"function":{"name":"report_ready","arguments":{"ready":true}}}]}}""",
            """{"model":"other:latest","model":"fixture:latest","done":true,"message":{"tool_calls":[{"function":{"name":"report_ready","arguments":{"ready":true}}}]}}""",
            """{"model":"fixture:latest","done":true,"message":{"tool_calls":[{"function":{"name":"other","name":"report_ready","arguments":{"ready":true}}}]}}""",
            """{"model":"fixture:latest","done":true,"message":{"tool_calls":[{"function":{"name":"report_ready","arguments":{"ready":false,"ready":true}}}]}}""",
        };
        foreach (var reply in duplicates)
        {
            daemon.OverrideReply = reply;
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => store.TestArtifactAndSaveAsync(baseline, Endpoint, Model, "a", client));
            Assert.Equal(prior, Assert.Single(store.ReadToolProbeEvidence(baseline)));
        }
    }

    [Fact]
    public async Task Saved_evidence_is_not_reused_in_new_source_generation_or_for_another_probe_revision()
    {
        var store = new ModelSourcesStore(Paths);
        using var daemon = new Daemon();
        var client = new OllamaSetupClient(daemon);
        await store.TestArtifactAndSaveAsync(store.Read(), Endpoint, Model, "a", client);
        var original = store.Read();
        var probePath = store.FilePath + ".probes";
        var unchanged = await File.ReadAllTextAsync(probePath);
        var future = JsonNode.Parse(unchanged)!;
        future["receipts"]![0]!["evidence"]!["key"]!["revision"] = OllamaToolProbeKey.CurrentRevision + 1;
        await File.WriteAllTextAsync(probePath, future.ToJsonString());
        Assert.Empty(store.ReadToolProbeEvidence(original));

        await File.WriteAllTextAsync(probePath, unchanged);
        File.Delete(store.FilePath);
        await store.SaveAsync(store.Read());
        Assert.Equal(original.Revision, store.Read().Revision);
        Assert.Empty(store.ReadToolProbeEvidence(store.Read()));
        Assert.Equal(1, daemon.ChatCount);
    }

    private static Task SeedLegacyAsync(ModelSourcesStore store)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        return File.WriteAllTextAsync(store.FilePath, LegacyDocument);
    }

    private sealed class Daemon : HttpMessageHandler, IHttpClientFactory
    {
        public int HoldChatNumber { get; init; }
        public volatile bool Passes = true;
        public volatile bool IncompleteResponse;
        public volatile bool ReplaceOnChat;
        public volatile string? OverrideReply;
        private volatile string _digest = "a";
        public int ChatCount;
        public TaskCompletionSource HeldChatEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseChat { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/chat")
            {
                var passes = Passes;
                if (Interlocked.Increment(ref ChatCount) == HoldChatNumber)
                {
                    HeldChatEntered.TrySetResult();
                    await ReleaseChat.Task.WaitAsync(ct);
                }
                if (ReplaceOnChat) _digest = "b";
                if (OverrideReply is { } reply) return Reply(reply);
                return Reply(IncompleteResponse ? "{}" : passes
                    ? """{"model":"fixture:latest","done":true,"message":{"content":"raw fixture model content","tool_calls":[{"function":{"name":"report_ready","arguments":{"ready":true}}}]}}"""
                    : """{"model":"fixture:latest","done":true,"message":{"content":"raw fixture model content"}}""");
            }

            return Reply(path switch
            {
                "/api/version" => """{"version":"fixture"}""",
                "/api/tags" => $$"""{"models":[{"name":"{{Model}}","digest":"{{_digest}}","size":4}]}""",
                "/api/show" => """{"capabilities":["tools"],"model_info":{"general.architecture":"fixture","general.parameter_count":100}}""",
                _ => throw new InvalidOperationException("Unexpected fixture request: " + path),
            });
        }

        private static HttpResponseMessage Reply(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
