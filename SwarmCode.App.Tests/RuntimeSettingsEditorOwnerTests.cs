using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwarmCode.Hosting;
using SwarmCore.Agent.AppControl;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Extensions;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.TaskControl;
using SwarmCore.LlmRouting.Configuration;

namespace SwarmCode.App.Tests;

public sealed partial class RuntimeSettingsLifecycleTests
{
    private sealed class CredentialGate
    {
        public object? KeyStore;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Collections.Concurrent.ConcurrentQueue<int> Generations { get; } = new();
    }

    private sealed class GatedCredentialMetadata(CredentialGate gate, SwarmCodeApiKeyProvider provider, SwarmCore.Secrets.IOsKeyStore keyStore)
        : IHostedService, SwarmCore.Abstractions.IRuntimeCapabilityRegistration
    {
        public async Task StartAsync(CancellationToken ct)
        {
            if (gate.KeyStore is null) return;
            Assert.Same(gate.KeyStore, keyStore);
            var key = await provider.GetApiKeyAsync("EditorFixture");
            gate.Generations.Enqueue(key switch { "fixture-before" => 1, "fixture-after" => 2, _ => 0 });
            if (gate.Entered.TrySetResult()) await gate.Release.Task.WaitAsync(ct);
        }
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_provider_key_saved_while_the_first_editor_owner_is_preparing_refreshes_its_desktop_vault_generation()
    {
        var gate = new CredentialGate();
        await using var fixture = await Fixture.OpenAsync(s => s.AddSingleton(gate).AddSingleton<IHostedService, GatedCredentialMetadata>());
        var app = fixture.State;
        await app.UpdateProviderKeyAsync("EditorFixture", "fixture-before");
        await fixture.AppliedAsync();
        await app.Workspaces.CloseAsync();
        var root = Directory.CreateDirectory(Path.Combine(fixture.Root, "first-editor")).FullName;
        var task = await app.Sessions.CreateAsync(root);
        var views = new IdeCompanionTasks(app.Sessions, app.Paths, app.TryGetRunner);
        var saved = (await views.FindAsync(root, task.Id, default))!;
        gate.KeyStore = app.KeyStore;
        var opening = app.EditorOwners.OpenAsync(saved, app.TryGetRunner, default);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(app.EditorOwners.HasOwners);
            await app.UpdateProviderKeyAsync("EditorFixture", "fixture-after");
            Assert.True(fixture.Pending);
        }
        finally { gate.Release.TrySetResult(); }
        await opening;
        await fixture.AppliedAsync();
        Assert.Equal([1, 2], gate.Generations.ToArray());
        Assert.True(app.EditorOwners.Find(task.Id)!.HasPublishedDesktopControl);
        await app.UpdateProviderKeyAsync("EditorFixture", null);
        await fixture.AppliedAsync();
        Assert.Equal([1, 2, 0], gate.Generations.ToArray());
    }

    private sealed class HandoffHooks : ICodingHookSource
    {
        public Task<IReadOnlyList<CodingHook>> GetHooksAsync(string? root, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CodingHook>>([
            new(CodingHookEvent.SessionStart, null, "echo start >> owner-hooks.log && echo pending-editor-context", TimeSpan.FromSeconds(5), ExtensionSource.User, "fixture"),
            new(CodingHookEvent.SessionEnd, null, "echo end >> owner-hooks.log", TimeSpan.FromSeconds(5), ExtensionSource.User, "fixture")]);
        public Task<RepoHookInspection?> InspectRepositoryAsync(string? root, CancellationToken ct = default) => Task.FromResult<RepoHookInspection?>(null);
    }

    private sealed class HookContextTurn(TaskCompletionSource<string> context) : ICodingTurnOrchestrator
    {
        public IReadOnlyList<CodingLane> Lanes { get; } = [new("native", "CodexNative", "fixture")];
        public CodingLane? ResolveLane(string? name) => Lanes[0];
        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            context.TrySetResult(request.UserMessage);
            await Task.Yield();
            yield return new TurnCompleted("fixture", "done", TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task Foreground_owner_rebound_to_editor_preserves_pending_hook_context_and_ends_only_when_closed()
    {
        var context = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await Fixture.OpenAsync(s => s.AddSingleton<ICodingHookSource, HandoffHooks>()
            .AddSingleton<ICodingTurnOrchestrator>(new HookContextTurn(context)));
        var app = fixture.State;
        var root = Directory.CreateDirectory(Path.Combine(fixture.Root, "hook-task")).FullName;
        var task = await app.Sessions.CreateAsync(root);
        var foreground = await app.GetRunnerAsync(task.Id);
        var log = Path.Combine(root, "owner-hooks.log");
        Assert.Equal(["start"], File.ReadAllLines(log).Select(line => line.Trim()));
        var views = new IdeCompanionTasks(app.Sessions, app.Paths, app.TryGetRunner);
        await app.EditorOwners.OpenAsync((await views.FindAsync(root, task.Id, default))!, app.TryGetRunner, default);
        Assert.Same(foreground, app.TryGetRunner(task.Id));
        await app.ReloadWorkspaceAsync();
        await fixture.AppliedAsync();
        Assert.Equal(["start"], File.ReadAllLines(log).Select(line => line.Trim()));
        var refreshed = app.EditorOwners.Find(task.Id)!;
        Assert.NotSame(foreground, refreshed);
        Assert.True(refreshed.TrySend("synthetic context read", "native"));
        Assert.Contains("pending-editor-context", await context.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await UntilAsync(() => !refreshed.IsRunning);
        await app.EditorOwners.CloseAsync(task.Id);
        Assert.Equal(["start", "end"], File.ReadAllLines(log).Select(line => line.Trim()));
    }

    // Exercise the real saved source, provider options, desktop apply coordinator, owner files and wire commands.
    // Only the coding turn is synthetic. Its single HTTP request goes to the provider endpoint captured by its host.
    private sealed class FixtureEndpointTurn(string url, string token) : ICodingTurnOrchestrator
    {
        public IReadOnlyList<CodingLane> Lanes { get; } = [new("fixture", "LMStudio", "selected")];
        public CodingLane? ResolveLane(string? name) => Lanes[0];
        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.PostAsJsonAsync(url, new { task = request.ConversationId }, ct);
            response.EnsureSuccessStatusCode();
            yield return new TurnCompleted("synthetic", "endpoint acknowledged the turn", TimeSpan.Zero);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Editor_owner_preserves_active_turn_then_rebinds_same_task_to_saved_endpoint(bool closeForeground)
    {
        var token = LoopbackMcpServer.NewToken();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int aCount = 0, bCount = 0;
        await using var a = new LoopbackJsonEndpoint("/fixture", token, async (_, ct) =>
        {
            Interlocked.Increment(ref aCount);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return LoopbackJsonResult.Ok();
        }, NullLogger.Instance);
        await using var b = new LoopbackJsonEndpoint("/fixture", token, (_, _) =>
        {
            Interlocked.Increment(ref bCount);
            return Task.FromResult(LoopbackJsonResult.Ok());
        }, NullLogger.Instance);
        a.Start(); b.Start();
        await using var fixture = await Fixture.OpenAsync(services => services.AddSingleton<ICodingTurnOrchestrator>(sp =>
            new FixtureEndpointTurn(sp.GetRequiredService<IOptions<LMStudioProviderOptions>>().Value.Endpoint!, token)));
        var app = fixture.State;
        var sources = new ModelSourcesStore(app.Paths);
        var source = new ConfiguredModelSource { Kind = "LMStudio", Name = "fixture", Endpoint = a.Url, Model = "selected", RequiresApiKey = false };
        await SaveSource(a.Url);
        var root = Directory.CreateDirectory(Path.Combine(fixture.Root, "editor-project")).FullName;
        var session = await app.Sessions.CreateAsync(root, laneName: "fixture", model: "selected", userSelected: true);
        var tasks = new IdeCompanionTasks(app.Sessions, app.Paths, app.TryGetRunner);
        var task = (await tasks.FindAsync(root, session.Id, default))!;
        await app.EditorOwners.OpenAsync(task, app.TryGetRunner, default);
        if (closeForeground) await app.Workspaces.CloseAsync();
        var directory = new LoopbackDiscoveryDirectory(Path.Combine(fixture.Root, "editor-owners"));
        var key = LocalTaskControlServer.DiscoveryKey(tasks.ProfileId, task.Id);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        var first = await Status();
        Assert.Equal("NotPreferred", first.FallbackState);
        Assert.Equal(0, aCount + bCount);
        try
        {
            var initial = await Send(first);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await SaveSource(b.Url);
            await app.ReloadWorkspaceAsync();
            Assert.True(fixture.Pending);
            Assert.Equal(first.Binding.OwnerGeneration, (await Status()).Binding.OwnerGeneration);
            Assert.Equal(1, aCount);
            Assert.Equal(0, bCount);
            release.TrySetResult();
            await fixture.AppliedAsync();
            var after = await Status();
            Assert.Equal(first.Binding with { OwnerGeneration = after.Binding.OwnerGeneration }, after.Binding);
            Assert.NotEqual(first.Binding.OwnerGeneration, after.Binding.OwnerGeneration);
            Assert.Equal(initial, Assert.Single(after.Receipts));
            Assert.Contains(after.Entries, e => e.Text == "endpoint acknowledged the turn");
            Assert.Equal("selected", after.Starting.Model);
            Assert.Equal(first.FallbackState, after.FallbackState);
            Assert.Equal(0, bCount);
            var second = await Send(after);
            await UntilAsync(() => bCount == 1 && app.EditorOwners.Find(task.Id)?.IsRunning == false);
            Assert.Contains(second, (await Status()).Receipts);
            await SaveSource(a.Url);
            await app.ReloadWorkspaceAsync();
            await fixture.AppliedAsync();
            var idle = await Status();
            Assert.NotEqual(after.Binding.OwnerGeneration, idle.Binding.OwnerGeneration);
            Assert.Equal(1, aCount);
            Assert.Equal(1, bCount);
            var third = await Send(idle);
            await UntilAsync(() => aCount == 2 && app.EditorOwners.Find(task.Id)?.IsRunning == false);
            Assert.Equal(3, (await Status()).Receipts.Select(r => r.OperationId).Distinct().Count());
            Assert.Contains(third, (await Status()).Receipts);
            Assert.Equal(1, bCount);
        }
        finally { release.TrySetResult(); }

        Task SaveSource(string endpoint) => sources.SaveAsync(sources.Read() with
        {
            Sources = [source with { Endpoint = endpoint }, new() { Name = "ollama", Kind = "Ollama", Endpoint = "http://127.0.0.1:1", Model = "disabled", Enabled = false }],
            PreferLocalModelsOnDecline = false
        });
        Task<TaskControlStatus> Status() => Post<TaskControlStatus>(new { version = 2, operation = "status", profileId = tasks.ProfileId,
            taskId = task.Id, checkout = task.WorkingRoot });
        Task<TaskControlReceipt> Send(TaskControlStatus status) => Post<TaskControlReceipt>(new TaskControlCommand(
            2, "send", status.Binding, null, status.Revision, LocalTaskControlServer.NewOperationId(status.Revision), status.LastRunId,
            "Exercise the synthetic endpoint.", status.SettingsStamp));
        async Task<T> Post<T>(object payload)
        {
            var discovery = directory.Find(key)!;
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", discovery.Token);
            using var reply = await client.PostAsJsonAsync(discovery.Url, payload);
            Assert.True(reply.IsSuccessStatusCode, await reply.Content.ReadAsStringAsync());
            return (await reply.Content.ReadFromJsonAsync<T>())!;
        }
    }
}
