using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCore.Agent.AppControl;
using SwarmCore.Coding.Ide;
using SwarmCore.Missions;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed class IdeCompanionTests
{
    [Fact]
    public async Task Companion_requires_auth_version_profile_and_current_task_binding()
    {
        using var scratch = TestTempDirectory.Create("ide-companion-auth");
        var root = SandboxPathResolver.ResolvePhysicalPath(scratch.Path);
        var tasks = new Tasks(root);
        var discovery = Path.Combine(root, "discovery");
        await using var server = new IdeCompanionServer("profile", tasks, NullLogger.Instance, discovery);
        Assert.True(await server.StartAsync());
        var record = new LoopbackDiscoveryDirectory(discovery).Find(IdeCompanionServer.DiscoveryName)!;
        using var client = new HttpClient { BaseAddress = new Uri(record.Url) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, Request("hello"))).Status);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", record.Token);
        var unsupported = Request("hello");
        unsupported["version"] = 999;
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await PostAsync(client, unsupported)).Status);
        Assert.Equal(0, tasks.Calls);
        var (_, hello) = await PostAsync(client, Request("hello"));
        Assert.Equal(6, hello["capabilities"]!.AsArray().Count);

        var list = Request("task.list", hello);
        list["workspace"] = root;
        list["profileId"] = "another-profile";
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, list)).Status);
        list["profileId"] = "profile";
        var (listed, reply) = await PostAsync(client, list);
        Assert.Equal(HttpStatusCode.OK, listed);
        Assert.Equal("task", Assert.Single(reply["tasks"]!.AsArray())!["id"]!.GetValue<string>());

        var attach = Attach(root, hello);
        tasks.Current = tasks.Current with { BindingId = "rebound" };
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, attach)).Status);
        attach["bindingId"] = "rebound";
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, attach)).Status);
        await server.DisposeAsync();
        Assert.False(File.Exists(Path.Combine(discovery, IdeCompanionServer.DiscoveryName + ".json")));
    }

    [Fact]
    public async Task Staged_buffer_is_explicit_bounded_and_ends_when_attachment_expires_or_changes()
    {
        using var scratch = TestTempDirectory.Create("ide-companion-stage");
        var root = SandboxPathResolver.ResolvePhysicalPath(scratch.Path);
        await File.WriteAllTextAsync(Path.Combine(root, "fixture.cs"), "saved text");
        var tasks = new Tasks(root);
        var time = new Clock();
        var discovery = Path.Combine(root, "discovery");
        await using var server = new IdeCompanionServer("profile", tasks, NullLogger.Instance, discovery, time);
        Assert.True(await server.StartAsync());
        var record = new LoopbackDiscoveryDirectory(discovery).Find(IdeCompanionServer.DiscoveryName)!;
        using var client = new HttpClient { BaseAddress = new Uri(record.Url) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", record.Token);
        var (_, hello) = await PostAsync(client, Request("hello"));
        var (_, attached) = await PostAsync(client, Attach(root, hello));
        var stage = Request("context.stage", hello, attached);
        var context = Document("unsaved draft");
        context["relativePath"] = "../fixture.cs";
        stage["document"] = context;
        stage["stageSequence"] = 1;
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PostAsync(client, stage)).Status);
        context["relativePath"] = "fixture.cs";
        stage["stageSequence"] = 2;
        var (staged, confirmation) = await PostAsync(client, stage);
        Assert.Equal(HttpStatusCode.OK, staged);
        Assert.Equal(2, confirmation["stageSequence"]!.GetValue<int>());
        var snapshot = Request("task.snapshot", hello, attached);
        snapshot["includeSelection"] = true;
        Assert.Null((await PostAsync(client, snapshot)).Body["context"]);
        var confirm = Request("context.confirm", hello, attached);
        confirm["stageSequence"] = 2;
        var (_, summary) = await PostAsync(client, confirm);
        Assert.Equal("", summary["context"]!["selectionText"]!.GetValue<string>());
        var (_, captured) = await PostAsync(client, snapshot);
        Assert.Equal("unsaved draft", captured["context"]!["selectionText"]!.GetValue<string>());
        Assert.Equal(2, captured["contextSequence"]!.GetValue<int>());
        Assert.Equal("saved text", await File.ReadAllTextAsync(Path.Combine(root, "fixture.cs")));
        context["documentVersion"] = 9;
        stage["stageSequence"] = 3;
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, stage)).Status);
        context["documentVersion"] = 10;
        stage["stageSequence"] = 4;
        context["contentSha256"] = new string('b', 64);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, stage)).Status);

        // A once-confined file can disappear after prepare. Returning at the same path cannot revive that generation.
        stage["document"] = Document("stale file");
        stage["stageSequence"] = 5;
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(client, stage)).Status);
        var file = Path.Combine(root, "fixture.cs");
        File.Delete(file);
        confirm["stageSequence"] = 5;
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, confirm)).Status);
        await File.WriteAllTextAsync(file, "different file");
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, confirm)).Status);
        Assert.Equal(2, (await PostAsync(client, snapshot)).Body["contextSequence"]!.GetValue<int>());

        tasks.Current = tasks.Current with { BindingId = "rebound" };
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, snapshot)).Status);
        tasks.Current = tasks.Current with { BindingId = "binding" };
        time.Now += TimeSpan.FromMinutes(15);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, snapshot)).Status);
    }

    [Fact]
    public async Task Invalidation_and_new_generations_fence_delayed_stage_and_confirmation()
    {
        using var scratch = TestTempDirectory.Create("ide-companion-stage-race");
        var root = SandboxPathResolver.ResolvePhysicalPath(scratch.Path);
        await File.WriteAllTextAsync(Path.Combine(root, "fixture.cs"), "on disk");
        var tasks = new Tasks(root);
        var discovery = Path.Combine(root, "discovery");
        await using var server = new IdeCompanionServer("profile", tasks, NullLogger.Instance, discovery);
        Assert.True(await server.StartAsync());
        var record = new LoopbackDiscoveryDirectory(discovery).Find(IdeCompanionServer.DiscoveryName)!;
        using var client = new HttpClient { BaseAddress = new Uri(record.Url), Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", record.Token);
        var (_, hello) = await PostAsync(client, Request("hello"));
        var (_, attached) = await PostAsync(client, Attach(root, hello));
        async Task<HttpStatusCode> Send(string operation, int sequence, string? text = null)
        {
            var request = Request(operation, hello, attached);
            request["stageSequence"] = sequence;
            if (text is not null) request["document"] = Document(text);
            return (await PostAsync(client, request)).Status;
        }

        var stageLookup = tasks.PauseNextLookup();
        var oldStage = Send("context.stage", 1, "aborted stage");
        await stageLookup.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, await Send("context.invalidate", 1));
        stageLookup.Release.TrySetResult();
        Assert.Equal(HttpStatusCode.Conflict, await oldStage);
        Assert.Equal(HttpStatusCode.Conflict, await Send("context.confirm", 1));

        Assert.Equal(HttpStatusCode.OK, await Send("context.stage", 2, "old confirmation"));
        var confirmationLookup = tasks.PauseNextLookup();
        var oldConfirmation = Send("context.confirm", 2);
        await confirmationLookup.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, await Send("context.stage", 3, "new selection"));
        Assert.Equal(HttpStatusCode.OK, await Send("context.confirm", 3));
        Assert.Equal(HttpStatusCode.OK, await Send("context.invalidate", 2));
        confirmationLookup.Release.TrySetResult();
        Assert.Equal(HttpStatusCode.Conflict, await oldConfirmation);
        Assert.Equal(HttpStatusCode.OK, await Send("context.invalidate", 4));
        Assert.Equal(HttpStatusCode.Conflict, await Send("context.stage", 4, "late stage"));

        var snapshot = Request("task.snapshot", hello, attached);
        snapshot["includeSelection"] = true;
        Assert.Equal("new selection", (await PostAsync(client, snapshot)).Body["context"]!["selectionText"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, await Send("context.invalidate", 3));
        Assert.Null((await PostAsync(client, snapshot)).Body["context"]);
    }

    private static JsonObject Document(string text) => new()
    {
        ["relativePath"] = "fixture.cs", ["documentVersion"] = 10, ["documentId"] = Guid.NewGuid().ToString("D"),
        ["contentSha256"] = new string('a', 64), ["isDirty"] = true, ["languageId"] = "csharp",
        ["startLine"] = 1, ["startColumn"] = 1, ["endLine"] = 1, ["endColumn"] = text.Length + 1, ["selectionText"] = text,
    };

    private static JsonObject Request(string operation, JsonObject? hello = null, JsonObject? attached = null)
    {
        var request = new JsonObject { ["version"] = IdeCompanionServer.ProtocolVersion, ["operation"] = operation };
        if (hello is not null)
        {
            request["hostInstance"] = hello["hostInstance"]!.DeepClone();
            request["profileId"] = hello["profileId"]!.DeepClone();
        }
        if (attached is not null) request["attachmentId"] = attached["attachmentId"]!.DeepClone();
        return request;
    }

    private static JsonObject Attach(string root, JsonObject hello)
    {
        var request = Request("task.attach", hello);
        request["workspace"] = root;
        request["taskId"] = "task";
        request["bindingId"] = "binding";
        return request;
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body)> PostAsync(HttpClient client, JsonObject request)
    {
        using var response = await client.PostAsJsonAsync(IdeCompanionServer.Route, request);
        return (response.StatusCode, (await response.Content.ReadFromJsonAsync<JsonObject>())!);
    }

    private sealed class Tasks(string root) : IIdeCompanionTasks
    {
        private PausedLookup? _lookup;
        public IdeCompanionTask Current { get; set; } = new("task", "Fixture", root, "binding", "Idle", false);
        public int Calls;
        public Task<IReadOnlyList<IdeCompanionTask>> ListAsync(string workspace, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<IReadOnlyList<IdeCompanionTask>>([Current]);
        }
        public PausedLookup PauseNextLookup()
        {
            var lookup = new PausedLookup();
            Volatile.Write(ref _lookup, lookup);
            return lookup;
        }
        public async Task<IdeCompanionTask?> FindAsync(string workspace, string taskId, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _lookup, null) is { } lookup)
            {
                lookup.Entered.TrySetResult();
                await lookup.Release.Task.WaitAsync(ct);
            }
            return Current;
        }
    }

    private sealed class PausedLookup
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
