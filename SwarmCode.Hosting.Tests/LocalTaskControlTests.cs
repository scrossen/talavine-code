using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.AppControl;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Extensions;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting.Tests;

public sealed partial class LocalTaskControlTests : TempDirTest
{
    private sealed class Worker : ICodingTurnOrchestrator
    {
        public readonly TaskCompletionSource<CodingTurnRequest> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<CodingTurnRequest, CancellationToken, Task>? WaitForUser { get; set; }
        public int Runs;
        public IReadOnlyList<CodingLane> Lanes { get; } = [new("synthetic", "fixture", "exact")];
        public CodingLane? ResolveLane(string? name) => Lanes[0];
        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Interlocked.Increment(ref Runs);
            Started.TrySetResult(request);
            if (WaitForUser is not null) await WaitForUser(request, ct);
            else await Release.Task.WaitAsync(ct);
            yield return new TurnCompleted("fixture-turn", "Saved answer.", TimeSpan.Zero);
        }
    }

    private async Task<(ServiceProvider Services, WorkspaceSessionInfo Task, Worker Worker)> PrepareAsync(Action<IServiceCollection>? configure = null)
    {
        var checkout = Directory.CreateDirectory(Path.Combine(Tmp, "checkout")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(checkout, "Served", laneName: "synthetic", model: "exact", userSelected: true);
        var worker = new Worker();
        var registration = new ServiceCollection().AddLogging().AddSingleton(Paths).AddSingleton(catalog)
            .AddSingleton<FileTaskOwnership>().AddSingleton<FileConversationJobStore>().AddSingleton<FileTranscriptJournal>()
            .AddSingleton<IConversationStore, FileConversationStore>().AddSingleton<ICodingTurnOrchestrator>(worker);
        configure?.Invoke(registration);
        return (registration.BuildServiceProvider(), task, worker);
    }

    private sealed class HeldHookSource : ICodingHookSource
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyList<CodingHook>> GetHooksAsync(string? root, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return [];
        }
        public Task<RepoHookInspection?> InspectRepositoryAsync(string? root, CancellationToken ct = default) => Task.FromResult<RepoHookInspection?>(null);
    }

    private sealed class LifecycleHooks(bool failEnd = false) : ICodingHookSource
    {
        public Task<IReadOnlyList<CodingHook>> GetHooksAsync(string? root, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CodingHook>>([
                new(CodingHookEvent.SessionStart, null, "echo start >> lifecycle.log && echo selected-checkout-context", TimeSpan.FromSeconds(5), ExtensionSource.User, "fixture"),
                new(CodingHookEvent.SessionEnd, null, failEnd ? "echo end >> lifecycle.log && exit 2" : "echo end >> lifecycle.log",
                    TimeSpan.FromSeconds(5), ExtensionSource.User, "fixture")]);
        public Task<RepoHookInspection?> InspectRepositoryAsync(string? root, CancellationToken ct = default) => Task.FromResult<RepoHookInspection?>(null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_an_admitted_owner_runs_start_context_and_end_once_in_the_selected_checkout(bool held)
    {
        var (services, task, worker) = await PrepareAsync(s =>
        {
            s.AddSingleton<ICodingHookSource, LifecycleHooks>().AddSingleton<CodingHookRunner>().AddSingleton<CodingHooks>();
            s.AddSingleton<SwarmCore.Coding.ICodingWorkspaceResolver>(sp => new SessionCodingWorkspaceResolver(
                sp.GetRequiredService<WorkspaceSessionCatalog>(), Microsoft.Extensions.Options.Options.Create(
                    new SwarmCore.Coding.CodingOptions { RepositoryRoot = Tmp })));
            s.AddSingleton<SwarmCore.Agent.ToolUseEngine.IPendingToolCallJournal, FilePendingToolCallJournal>();
        });
        await using var host = services;
        if (held)
        {
            var pending = services.GetRequiredService<SwarmCore.Agent.ToolUseEngine.IPendingToolCallJournal>();
            await pending.RecordRequestedAsync(task.Id, [new("call", "fixture.write", "{}", SwarmCore.Agent.Catalog.ToolSideEffect.WritesLocal, DateTimeOffset.UtcNow)]);
            await pending.RecordStartedAsync(task.Id, "call");
        }
        var log = Path.Combine(task.RepositoryRoot, "lifecycle.log");
        await using (var runner = new ConversationRunner(services, task.Id, false) { RequireOpenedHookSession = true })
        {
            var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
            await control.OpenSessionHooksAsync(default);
            await control.OpenSessionHooksAsync(default);
            if (!held)
            {
                var command = Send(await control.ReadAsync(0, default));
                await control.ApplyAsync(command, default);
                var request = await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Contains("selected-checkout-context", request.UserMessage);
                Assert.Equal(command.Text, request.AuthenticatedOriginalUserMessage);
                Assert.Equal(["start"], File.ReadAllLines(log).Select(line => line.Trim()));
            }
            await control.StopAndDrainAsync();
        }
        if (held) Assert.False(File.Exists(log));
        else Assert.Equal(["start", "end"], File.ReadAllLines(log).Select(line => line.Trim()));
        Assert.False(File.Exists(Path.Combine(Tmp, "lifecycle.log")));
    }

    [Fact]
    public async Task Budget_command_can_retry_once_and_rejects_a_competing_desktop_setting_baseline()
    {
        var (services, task, _) = await PrepareAsync();
        await using var host = services;
        await using var runner = new ConversationRunner(services, task.Id, false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        var status = await control.ReadAsync(0, default);
        TaskControlCommand Set(TaskControlStatus seen, decimal usd) => new(2, "budget.set", seen.Binding, null,
            seen.Revision, LocalTaskControlServer.NewOperationId(seen.Revision), seen.LastRunId, ExpectedSettingsStamp: seen.SettingsStamp,
            Value: new(Enabled: true, BudgetRoot: seen.Budget!.RootTaskId, BudgetRevision: seen.Budget.Revision, LimitUsd: usd));
        var command = Set(status, 2);
        var receipt = await control.ApplyAsync(command, default);
        Assert.Equal("Accepted", receipt.State);
        Assert.Equal(receipt, await control.ApplyAsync(command, default));
        var updated = await control.ReadAsync(0, default);
        Assert.Equal(2, updated.Budget!.LimitUsd);
        Assert.Equal(1, updated.Budget.Revision);
        await new WorkspaceSessionCatalog(Paths).SetBudgetAsync(task.Id, task.Id, 1, 0);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(Set(updated, 10), default));
        Assert.Equal(0, (await control.ReadAsync(0, default)).Budget!.LimitUsd);
    }

    [Fact]
    public async Task Missing_provider_ledger_keeps_active_run_discoverable_and_exact_Stop_available()
    {
        var (services, task, worker) = await PrepareAsync();
        await using var host = services;
        await using var runner = new ConversationRunner(services, task.Id, false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        await new WorkspaceSessionCatalog(Paths).SetBudgetAsync(task.Id, task.Id, 0, 1);
        await control.ApplyAsync(Send(await control.ReadAsync(0, default)), default);
        await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        File.Delete(Assert.Single(Directory.GetFiles(Path.Combine(Paths.SessionsDirectory, "budgets"), "*.json")));
        var live = await control.ReadAsync(0, default);
        Assert.NotNull(live.RunId);
        Assert.Null(live.Budget);
        Assert.Contains("Spending is held", live.BudgetError);
        Assert.Equal("Accepted", (await control.ApplyAsync(Stop(live), default)).State);
    }

    private static TaskControlCommand Send(TaskControlStatus status, string text = "Inspect the saved task.")
        => new(1, "send", status.Binding, null, status.Revision, LocalTaskControlServer.NewOperationId(status.Revision), status.LastRunId, text);
    private static TaskControlCommand Stop(TaskControlStatus status)
        => new(1, "stop", status.Binding, status.RunId, status.Revision, LocalTaskControlServer.NewOperationId(status.Revision), status.LastRunId);

    [Fact]
    public async Task Simultaneous_duplicate_and_detached_client_deliver_one_protected_run_with_saved_policy()
    {
        var (services, task, worker) = await PrepareAsync();
        await using var host = services;
        await services.GetRequiredService<WorkspaceSessionCatalog>().SetLocalInferenceOnlyAsync(task.Id, true, 0);
        new AppPreferencesStore(Paths).Update(p => { p.SetMode(CodingPermissionMode.Ask); p.HandOffOnRefusal = false; });
        await using var runner = new ConversationRunner(services, task.Id, false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        await runner.SetPlanModeAsync(true);
        var command = Send(await control.ReadAsync(0, default));
        using var disconnect = new CancellationTokenSource();
        var results = await Task.WhenAll(control.ApplyAsync(command, disconnect.Token), control.ApplyAsync(command, default));
        disconnect.Cancel();
        Assert.Equal(results[0], results[1]);
        Assert.Equal("Accepted", results[0].State);
        var request = await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(request.PlanMode && request.LocalInferenceOnly);
        Assert.Equal("exact", request.ModelOverride);
        Assert.False(request.AllowHandOff);
        Assert.Equal(CodingPermissionMode.Ask, request.Permissions!.Mode);
        Assert.Equal(1, worker.Runs);
        var status = await control.ReadAsync(0, default);
        Assert.Equal(results[0].RunId, status.RunId);
        Assert.Contains(status.Entries, e => e.Text == command.Text);
        Assert.DoesNotContain(command.Text!, File.ReadAllText(Path.Combine(Paths.SessionsDirectory, "controls", task.Id + ".json")));
        Assert.Throws<TaskOwnedElsewhereException>(() => new ConversationRunner(services, task.Id));
        Assert.Equal("Accepted", (await control.ApplyAsync(Stop(status), default)).State);
        await control.StopAndDrainAsync();
    }

    [Fact]
    public async Task Stale_identity_revision_and_idle_run_history_cannot_admit_work()
    {
        var (services, task, worker) = await PrepareAsync();
        await using var host = services;
        await using var runner = new ConversationRunner(services, task.Id, false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        var initial = await control.ReadAsync(0, default);
        var send = Send(initial);
        foreach (var wrong in new[] { initial.Binding with { OwnerGeneration = Guid.NewGuid() }, initial.Binding with { Checkout = Tmp },
            initial.Binding with { ProfileId = "other" }, initial.Binding with { TaskId = "other" }, initial.Binding with { BindingId = "old" } })
            await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(send with { Binding = wrong }, default));
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.TurnFinished += _ => finished.TrySetResult();
        Assert.True(runner.TrySend("Independent delivery.", "synthetic"));
        await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var delayedStop = Stop(await control.ReadAsync(0, default));
        worker.Release.TrySetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(send, default));
        var current = await control.ReadAsync(0, default);
        Assert.Equal(initial.Revision, current.Revision);
        Assert.NotEqual(initial.LastRunId, current.LastRunId);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(delayedStop, default));
        Assert.Equal(1, worker.Runs);
        worker.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = await control.ApplyAsync(Send(current, "Second delivery."), default);
        var secondStatus = await control.ReadAsync(0, default);
        Assert.NotEqual(delayedStop.ExpectedRunId, secondStatus.RunId);
        var staleAgainstSecond = Stop(secondStatus) with { ExpectedRunId = delayedStop.ExpectedRunId };
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(staleAgainstSecond, default));
        Assert.Equal(second.RunId, (await control.ReadAsync(0, default)).RunId);
        await control.ApplyAsync(Stop(secondStatus), default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claimed_send_recovers_only_from_the_exact_durable_run_and_is_never_replayed(bool saved)
    {
        var (services, task, worker) = await PrepareAsync();
        await using var host = services;
        TaskControlCommand original;
        var runId = Guid.NewGuid().ToString("N");
        var priorRun = Guid.NewGuid().ToString("N");
        await using (var old = new ConversationRunner(services, task.Id, false))
        {
            var control = await old.AttachLocalControlAsync(task.RepositoryRoot, default);
            original = Send(await control.ReadAsync(0, default));
            using var owner = old.BeginTaskMaintenance();
            var journal = new FileTaskControlJournal(Paths, task.Id);
            // Reproduce the exact v1 command fields as written before editor controls existed.
            var legacy = new { original.Version, original.Operation, original.Binding, original.ExpectedRunId,
                original.ExpectedRevision, original.OperationId, original.ExpectedLastRunId, original.Text };
            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(legacy)));
            journal.Save(journal.Read(), new(new(original.OperationId, 1, "send", "Claimed", runId, "Command saved."), digest));
            services.GetRequiredService<FileTranscriptJournal>().Append(task.Id, new NoticeEntry { Kind = NoticeKind.Info, Text = "Earlier saved evidence." });
            services.GetRequiredService<FileConversationJobStore>().Save(task.Id,
                new() { State = "Running", Request = "protected work", RouteSwitchTurnId = saved ? runId : null,
                    RouteSwitches = [new(priorRun, "older-choice", "synthetic", "fixture", "exact", RouteSwitchStatus.Applied)] });
        }
        await using var next = new ConversationRunner(services, task.Id, false);
        var recovered = await next.AttachLocalControlAsync(task.RepositoryRoot, default);
        var status = await recovered.ReadAsync(0, default);
        Assert.NotEqual(original.Binding.OwnerGeneration, status.Binding.OwnerGeneration);
        var duplicate = await recovered.ApplyAsync(original, default);
        Assert.Equal(saved ? "Accepted" : "Uncertain", duplicate.State);
        Assert.Equal(duplicate, Assert.Single(status.Receipts));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => recovered.ApplyAsync(original with { Text = "different" }, default));
        if (!saved)
        {
            Assert.Equal("Held", status.State);
            Assert.Equal(priorRun, status.LastRunId);
            Assert.Contains(status.Entries, e => e.Text == "Earlier saved evidence.");
            await Assert.ThrowsAsync<TaskControlConflictException>(() => recovered.ApplyAsync(Send(status), default));
        }
        Assert.Equal(0, worker.Runs);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Owned_shutdown_defers_the_end_hook_until_tool_cleanup_finishes(bool controlled, bool failEnd)
    {
        var (services, task, worker) = await PrepareAsync(s =>
        {
            s.AddSingleton<ICodingHookSource>(new LifecycleHooks(failEnd)).AddSingleton<CodingHookRunner>().AddSingleton<CodingHooks>();
            s.AddSingleton<SwarmCore.Coding.ICodingWorkspaceResolver>(sp => new SessionCodingWorkspaceResolver(
                sp.GetRequiredService<WorkspaceSessionCatalog>(), Microsoft.Extensions.Options.Options.Create(new SwarmCore.Coding.CodingOptions())));
        });
        await using var host = services;
        var cancellationSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = Path.Combine(task.RepositoryRoot, "lifecycle.log");
        worker.WaitForUser = async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally
            {
                cancellationSeen.TrySetResult();
                await allowCleanup.Task;
                await File.AppendAllTextAsync(log, "cleanup" + Environment.NewLine);
            }
        };
        await using var runner = new ConversationRunner(services, task.Id, allowInstalledRepair: !controlled) { RequireOpenedHookSession = controlled };
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        await control.OpenSessionHooksAsync(default);
        await control.ApplyAsync(Send(await control.ReadAsync(0, default)), default);
        await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await control.StopAndDrainAsync();
        var closing = runner.DisposeAsync().AsTask();
        try
        {
            await cancellationSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(closing.IsCompleted);
            Assert.Throws<TaskOwnedElsewhereException>(() => services.GetRequiredService<FileTaskOwnership>().Acquire(task.Id));
            Assert.Equal(["start"], File.ReadAllLines(log).Select(line => line.Trim()));
        }
        finally { allowCleanup.TrySetResult(); }
        await closing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["start", "cleanup", "end"], File.ReadAllLines(log).Select(line => line.Trim()));
        using var successor = services.GetRequiredService<FileTaskOwnership>().Acquire(task.Id);
    }

    [Fact]
    public async Task Missing_claim_run_id_cannot_confirm_against_unrelated_legacy_job()
    {
        var (services, task, worker) = await PrepareAsync();
        await using var host = services;
        var owners = services.GetRequiredService<FileTaskOwnership>();
        using (var previous = owners.Acquire(task.Id))
        using (owners.Bind(previous))
        {
            var journal = new FileTaskControlJournal(Paths, task.Id);
            journal.Save(journal.Read(), new(new(LocalTaskControlServer.NewOperationId(0), 1, "send", "Claimed", null, "Missing identity."), "fixture"));
            services.GetRequiredService<FileConversationJobStore>().Save(task.Id, new() { Request = "Older unrelated task", State = "Completed" });
        }
        await using var runner = new ConversationRunner(services, task.Id, false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        var status = await control.ReadAsync(0, default);
        Assert.Equal("Held", status.State);
        Assert.Equal("Uncertain", Assert.Single(status.Receipts).State);
        Assert.Equal(0, worker.Runs);
    }

    [Fact]
    public async Task Disconnected_send_before_intake_is_settled_once_for_the_reconnecting_client()
    {
        var hook = new HeldHookSource();
        var (services, task, worker) = await PrepareAsync(s => s.AddSingleton<ICodingHookSource>(hook).AddSingleton<CodingHookRunner>().AddSingleton<CodingHooks>());
        await using var host = services;
        await using var runner = new ConversationRunner(services, task.Id, false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        var dir = Path.Combine(Tmp, "disconnect");
        await using var server = new LocalTaskControlServer(control, dir, NullLogger.Instance);
        await server.StartAsync();
        var endpoint = new LoopbackDiscoveryDirectory(dir).Find(LocalTaskControlServer.DiscoveryKey(control.Binding.ProfileId, task.Id))!;
        var command = Send(await control.ReadAsync(0, default));
        HttpClient Connect()
        {
            var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
            return client;
        }
        try
        {
            using (var first = Connect())
            {
                var unacknowledged = first.PostAsJsonAsync(endpoint.Url, command);
                await hook.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("Claimed", Assert.Single((await control.ReadAsync(0, default)).Receipts).State);
                first.Dispose();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unacknowledged);
            }
            using var second = Connect();
            var retry = second.PostAsJsonAsync(endpoint.Url, command);
            hook.Release.TrySetResult();
            using var response = await retry;
            response.EnsureSuccessStatusCode();
            var ack = await response.Content.ReadFromJsonAsync<TaskControlReceipt>();
            Assert.Equal("Accepted", ack!.State);
            await worker.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var status = await control.ReadAsync(0, default);
            Assert.Equal(ack, Assert.Single(status.Receipts));
            Assert.Equal(1, worker.Runs);
            Assert.Equal("Running", status.State);
            await control.ApplyAsync(Stop(status), default);
        }
        finally { hook.Release.TrySetResult(); await control.StopAndDrainAsync(); }
    }

    [Fact]
    public async Task Headless_runtime_registers_and_executes_real_checkout_tool_without_starting_background_work()
    {
        var checkout = Directory.CreateDirectory(Path.Combine(Tmp, "checkout")).FullName;
        File.WriteAllText(Path.Combine(checkout, "marker.txt"), "proof-of-physical-checkout");
        var sessions = new WorkspaceSessionCatalog(Paths);
        var task = await sessions.CreateAsync(checkout, "fixture");
        var scope = await new IdeCompanionTasks(sessions, Paths, _ => null).FindAsync(checkout, task.Id, default);
        await using var workspace = await HeadlessTaskHost.PrepareWorkspaceAsync(Paths, scope!,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), default);
        Assert.All(workspace.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(),
            service => Assert.IsAssignableFrom<SwarmCore.Abstractions.IRuntimeCapabilityRegistration>(service));
        await workspace.StartAsync(default);
        var catalog = workspace.Services.GetRequiredService<ICapabilityCatalog>();
        Assert.NotNull(catalog.Get("skills.read"));
        Assert.NotNull(catalog.Get("user.ask"));
        Assert.Null(catalog.Get("agents.spawn"));
        Assert.NotEmpty(workspace.Services.GetRequiredService<SwarmCore.Abstractions.LlmRouting.ILlmProviderRegistry>().GetAllProviders());
        Assert.False(Assert.IsType<UiPermissionBroker>(workspace.Services.GetRequiredService<IPermissionBroker>()).AutoApprove);
        var grep = catalog.Get("code.grep")!;
        var result = Assert.IsType<SwarmCore.Coding.Tools.GrepTool.Output>(await grep.Invoke(
            new SwarmCore.Coding.Tools.GrepTool.Input { Pattern = "proof-of-physical-checkout", Path = "marker.txt" }, default));
        Assert.Equal("proof-of-physical-checkout", Assert.Single(result.Matches).Text);
    }

    [Fact]
    public async Task Headless_wait_states_require_a_person_and_exact_stop_cancels_the_wait()
    {
        var permissions = new UiPermissionBroker { AutoApprove = false };
        var questions = new UiUserQuestionBroker();
        var (services, task, worker) = await PrepareAsync(s => s.AddSingleton<IPermissionBroker>(permissions)
            .AddSingleton<SwarmCore.Coding.Interaction.IUserQuestionBroker>(questions));
        await using var host = services;
        await using var runner = new ConversationRunner(services, task.Id, false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        foreach (var question in new[] { false, true })
        {
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var p = permissions.Subscribe(_ => waiting.TrySetResult());
            using var q = questions.Subscribe(_ => waiting.TrySetResult());
            runner.TurnFinished += _ => finished.TrySetResult();
            worker.WaitForUser = async (request, ct) =>
            {
                if (question) await questions.AskAsync(new(task.Id, "Which file?", []), ct);
                else await permissions.RequestAsync(UiPermissionBrokerTests.Request(task.Id), ct);
            };
            await control.ApplyAsync(Send(await control.ReadAsync(0, default)), default);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var status = await control.ReadAsync(0, default);
            Assert.Equal(question ? "WaitingForAnswer" : "WaitingForPermission", status.State);
            await control.ApplyAsync(Stop(status), default);
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(permissions.PendingRequestIds);
            Assert.Empty(questions.PendingRequestIds);
            Assert.Equal("Stopped", (await control.ReadAsync(0, default)).State);
        }
    }

    [Fact]
    public async Task Pruned_command_id_cannot_be_reused_with_new_revision_or_replayed()
    {
        var (services, task, worker) = await PrepareAsync();
        await using var host = services;
        await using var runner = new ConversationRunner(services, task.Id, false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        var original = Send(await control.ReadAsync(0, default));
        using (runner.BeginTaskMaintenance())
        {
            var journal = new FileTaskControlJournal(Paths, task.Id);
            var state = journal.Read();
            for (int i = 0; i <= FileTaskControlJournal.Limit; i++)
            {
                var guid = i == 0 ? original.OperationId : LocalTaskControlServer.NewOperationId(i);
                state = journal.Save(state, new(new(guid, i + 1, "send", "Rejected", null, "Fixture admission rejected."), "fixture"));
            }
        }
        var current = await control.ReadAsync(0, default);
        Assert.DoesNotContain(current.Receipts, r => r.OperationId == original.OperationId);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(original, default));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => control.ApplyAsync(original with { ExpectedRevision = current.Revision }, default));
        Assert.Equal(0, worker.Runs);
        Assert.True(LocalTaskControlServer.Valid(original with { ExpectedRevision = 0x0102030405060708,
            OperationId = Guid.Parse("01020304-0506-0708-90ab-cdef12345678") }));
    }

    [Fact]
    public async Task Private_loopback_status_requires_bearer_and_binding_and_returns_bounded_transcript()
    {
        var (services, task, worker) = await PrepareAsync();
        await using var host = services;
        var journal = new FileTranscriptJournal(Paths);
        for (var i = 0; i < 25; i++) journal.Append(task.Id, new NoticeEntry { Kind = NoticeKind.Info, Text = new string('x', 2000) });
        await using var runner = new ConversationRunner(services, task.Id, false);
        var control = await runner.AttachLocalControlAsync(task.RepositoryRoot, default);
        var dir = Path.Combine(Tmp, "user-discovery");
        await using var server = new LocalTaskControlServer(control, dir, NullLogger.Instance);
        if (OperatingSystem.IsWindows())
        {
            var parent = Directory.CreateDirectory(dir);
            var acl = parent.GetAccessControl();
            acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
                System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            parent.SetAccessControl(acl);
        }
        await server.StartAsync();
        var discovery = new LoopbackDiscoveryDirectory(dir);
        var key = LocalTaskControlServer.DiscoveryKey(control.Binding.ProfileId, task.Id);
        var record = discovery.Find(key)!;
        if (OperatingSystem.IsWindows())
        {
            var acl = new FileInfo(discovery.PathFor(key)).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected);
            using var currentUser = System.Security.Principal.WindowsIdentity.GetCurrent();
            var rule = Assert.Single(acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>());
            Assert.Equal(currentUser.User, rule.IdentityReference);
        }
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        object Status(string checkout, int cursor) => new { version = 1, operation = "status", profileId = control.Binding.ProfileId, taskId = task.Id, checkout, cursor };
        using var anonymous = await client.PostAsJsonAsync(record.Url, Status(control.Binding.Checkout, 0));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", record.Token);
        using var wrongRoot = await client.PostAsJsonAsync(record.Url, Status(Tmp, 0));
        Assert.Equal(HttpStatusCode.Conflict, wrongRoot.StatusCode);
        using var part = await client.PostAsJsonAsync(record.Url, Status(control.Binding.Checkout, 0));
        part.EnsureSuccessStatusCode();
        var first = (await part.Content.ReadFromJsonAsync<TaskControlStatus>())!;
        Assert.True(first.HasMore);
        Assert.Equal(16, first.NextCursor);
        Assert.All(first.Entries, e => { Assert.True(e.Truncated); Assert.Equal(1024, e.Text.Length); });
        using var end = await client.PostAsJsonAsync(record.Url, Status(control.Binding.Checkout, first.NextCursor));
        var second = (await end.Content.ReadFromJsonAsync<TaskControlStatus>())!;
        Assert.False(second.HasMore);
        Assert.Equal(25, second.NextCursor);
        Assert.Equal(0, worker.Runs);
    }
}
