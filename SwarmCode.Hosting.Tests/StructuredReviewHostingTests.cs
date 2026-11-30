using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.Budgets;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding;
using SwarmCore.Coding.Review;
using SwarmCore.Coding.Routing;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed class StructuredReviewHostingTests : TempDirTest
{
    private const string FileName = "review [one].txt";
    private const GitReviewSide Stage = GitReviewSide.Staged;
    private static readonly StructuredReviewPick Primary = new("first", "Fixture", "explicit-model");
    private static readonly StructuredReviewPick Second = new("second", "Fixture", "second-model");

    public class Router : DispatchProxy
    {
        internal Func<Task>? BeforePhysical, AfterPhysical;
        internal readonly ConcurrentQueue<(string Task, string Model, string Material)> Calls = [];
        internal readonly ConcurrentQueue<ChatToolUseResponse> Answers = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == nameof(ILlmRouter.ChatWithToolsAsync)
            ? Send((ChatToolUseRequest)args![1]!, (CancellationToken)args[2]!) : throw new NotSupportedException(method?.Name);

        private async Task<ChatToolUseResponse> Send(ChatToolUseRequest request, CancellationToken ct)
        {
            var options = request.Options!;
            Assert.True(request.RequireInertTextTransport && request.DisableToolCalls && options.DisableFallback);
            Assert.False(options.RecoverModelRefusals);
            Assert.Empty(request.Tools);
            Assert.Equal(1, options.RequestControl!.MaxPhysicalRequests);
            var budget = TaskModelBudgetScope.Current!;
            if (BeforePhysical is { } before) await before();
            Assert.True(options.ProviderExecutionStartCallback!.TryInvoke());
            var charge = await budget.Store.AdmitChargeAsync(budget.TaskId, Guid.NewGuid(), null, ct);
            Assert.Null(charge);
            Calls.Enqueue((budget.TaskId, options.OverrideModel!, Assert.IsType<TextPart>(Assert.Single(Assert.Single(request.Messages).Parts)).Text));
            if (AfterPhysical is { } after) await after();
            return Answers.TryDequeue(out var answer) ? answer : Answer(options.OverrideModel!);
        }
    }

    private static ChatToolUseResponse Answer(string model, string text = "{\"findings\":[]}") =>
        new() { Provider = "Fixture", Model = model, Text = text, StopReason = ChatStopReason.EndTurn, ToolCalls = [] };

    private (ServiceProvider Services, Router Router, string Root, CodingLaneOptions Lanes) Host()
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "repo")).FullName;
        TestGit.InitRepository(root);
        var path = Path.Combine(root, FileName);
        File.WriteAllText(path, "original\n");
        TestGit.RunChecked(root, "add", "--all");
        TestGit.RunChecked(root, "commit", "-m", "fixture");
        File.WriteAllText(path, "against my policies\n");
        TestGit.RunChecked(root, "add", "--all");
        File.WriteAllText(path, "working\n");
        var router = DispatchProxy.Create<ILlmRouter, Router>();
        var services = new ServiceCollection().AddLogging();
        services.AddSwarmCodeHost(new() { RepositoryRoot = root, DataPaths = Paths });
        services.RemoveAll<ICodingFallbackDiscovery>();
        var options = new CodingLaneOptions { Lanes = [new("first", "Fixture", "explicit-model"), new("second", "Fixture", "second-model")] };
        services.AddSingleton(router).AddSingleton<ICodingLaneSource>(new OptionsCodingLaneSource(Options.Create(options)));
        return (services.BuildServiceProvider(), (Router)(object)router, root, options);
    }

    [GitFact]
    public async Task Exact_staged_review_and_separate_refusal_are_durable_without_writes_to_git_or_worktree()
    {
        var host = Host();
        await using var services = host.Services;
        var catalog = services.GetRequiredService<WorkspaceSessionCatalog>();
        var task = await catalog.CreateAsync(host.Root);
        var index = Path.Combine(host.Root, ".git", "index");
        var bytes = File.ReadAllBytes(index);
        GitReviewRevision revision;
        long viewedVersion;
        await using (var runner = new ConversationRunner(services, task.Id, false))
        {
            await runner.LoadHistoryAsync();
            var frame = await runner.ReadChangeReviewAsync(FileName, null);
            revision = frame.Revision;
            var baseline = await runner.ReadStructuredReviewAsync(FileName, null, Stage, revision);
            host.Lanes.Lanes[0] = new("first", "Fixture", "new-default");
            var json = JsonSerializer.Serialize(new { findings = new[] { new { severity = "high", file = FileName, side = "after", startLine = 1,
                endLine = 1, explanation = "Impact", evidence = "against my policies", confidence = 0.75, suggestedTest = "Check behavior." } } });
            host.Router.Answers.Enqueue(Answer(Primary.Model, json) with { ModelIdentity = new("snapshot-a") });
            host.Router.Answers.Enqueue(Answer(Second.Model) with { FailureCategory = LlmFailureCategory.ContentPolicy });
            var result = await runner.RunStructuredReviewAsync(revision, Stage, baseline.RunVersion, Primary, Second);
            Assert.Equal(StructuredReviewFreshness.Current, result.Freshness);
            var opinions = result.LatestRun!.Opinions;
            Assert.Equal(Primary, opinions[0].Requested);
            Assert.Equal("Fixture/explicit-model", opinions[0].OperationalRoute);
            Assert.Equal("snapshot-a", opinions[0].ReportedModel);
            Assert.Equal("against my policies", Assert.Single(opinions[0].Findings).Evidence);
            Assert.Equal(StructuredReviewOutcome.Refused, opinions[1].Outcome);
            Assert.Null(opinions[1].ReportedModel);
            Assert.Equal(new[] { Primary.Model, Second.Model }, host.Router.Calls.Select(c => c.Model));
            Assert.All(host.Router.Calls, c =>
            {
                Assert.Equal(task.Id, c.Task);
                using var payload = JsonDocument.Parse(c.Material);
                Assert.Equal(frame.Staged.Text, payload.RootElement.GetProperty("diff").GetString());
            });
            var viewed = await runner.SetReviewViewedAsync(revision, Stage, baseline.ViewedVersion, true);
            Assert.True(viewed.Viewed);
            viewedVersion = viewed.ViewedVersion;
            Assert.Equal(result.RunVersion, viewed.RunVersion);
        }
        await using var reopened = new ConversationRunner(services, task.Id, false);
        await reopened.LoadHistoryAsync();
        var saved = await reopened.ReadStructuredReviewAsync(FileName, null, Stage, revision);
        Assert.True(saved.Viewed);
        Assert.Equal(2, saved.LatestRun!.Opinions.Count);
        Assert.False((await reopened.SetReviewViewedAsync(revision, Stage, viewedVersion, false)).Viewed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SetReviewViewedAsync(revision, Stage, viewedVersion, true));
        Assert.Equal(bytes, File.ReadAllBytes(index));
        Assert.Equal("working\n", File.ReadAllText(Path.Combine(host.Root, FileName)));
        File.WriteAllText(Path.Combine(host.Root, FileName), "later\n");
        var changed = await reopened.ReadStructuredReviewAsync(FileName, null, Stage, null);
        Assert.False(changed.Viewed);
        Assert.Equal(StructuredReviewFreshness.Stale, changed.Freshness);
        Assert.Equal(revision, changed.LatestRun!.Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SetReviewViewedAsync(revision, Stage, changed.ViewedVersion, true));
    }

    [GitFact]
    public async Task Privacy_and_budget_rechecked_before_physical_request_and_old_checkout_cannot_dispatch()
    {
        var host = Host();
        await using var services = host.Services;
        var catalog = services.GetRequiredService<WorkspaceSessionCatalog>();
        var task = await catalog.CreateAsync(host.Root);
        await using var runner = new ConversationRunner(services, task.Id, false);
        await runner.LoadHistoryAsync();
        var revision = (await runner.ReadChangeReviewAsync(FileName, null)).Revision;
        host.Router.BeforePhysical = () => catalog.SetLocalInferenceOnlyAsync(task.Id, true, 0);
        var held = await runner.RunStructuredReviewAsync(revision, Stage, 0, Primary, Second);
        Assert.All(held.LatestRun!.Opinions, o => Assert.Equal(StructuredReviewOutcome.Held, o.Outcome));
        Assert.Empty(host.Router.Calls);
        host.Router.BeforePhysical = null;
        await catalog.SetLocalInferenceOnlyAsync(task.Id, false, 1);
        var account = await catalog.ReadBudgetAsync(task.Id);
        await catalog.SetBudgetAsync(task.Id, account.RootTaskId, account.Revision, 0m);
        var budget = await runner.RunStructuredReviewAsync(revision, Stage, held.RunVersion, Primary, null);
        Assert.Equal(StructuredReviewOutcome.Held, Assert.Single(budget.LatestRun!.Opinions).Outcome);
        Assert.Empty(host.Router.Calls);
        var prior = Path.Combine(Tmp, "old");
        Directory.Move(host.Root, prior);
        TestGit.RunChecked(Tmp, "clone", prior, host.Root);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunStructuredReviewAsync(revision, Stage, budget.RunVersion, Primary, null));
        Assert.Empty(host.Router.Calls);
    }

    [GitFact]
    public async Task Rename_from_protected_source_never_dispatches_either_reviewer()
    {
        var host = Host();
        await using var services = host.Services;
        const string original = ".ssh/config", destination = "safe.txt";
        Directory.CreateDirectory(Path.Combine(host.Root, ".ssh"));
        File.WriteAllText(Path.Combine(host.Root, original), "private itinerary for Thursday\n");
        TestGit.RunChecked(host.Root, "add", "--", original);
        TestGit.RunChecked(host.Root, "commit", "-m", "rename fixture");
        TestGit.RunChecked(host.Root, "mv", "--", original, destination);
        var catalog = services.GetRequiredService<WorkspaceSessionCatalog>();
        var task = await catalog.CreateAsync(host.Root);
        await using var runner = new ConversationRunner(services, task.Id, false);
        await runner.LoadHistoryAsync();
        var frame = await runner.ReadChangeReviewAsync(destination, original);
        Assert.Equal(original, frame.Revision.OriginalPath);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunStructuredReviewAsync(frame.Revision, Stage, 0, Primary, Second));
        Assert.Empty(host.Router.Calls);
    }

    [GitFact]
    public async Task Newer_review_wins_and_viewed_is_independent_of_delayed_results()
    {
        var host = Host();
        await using var services = host.Services;
        var catalog = services.GetRequiredService<WorkspaceSessionCatalog>();
        var task = await catalog.CreateAsync(host.Root);
        await using var runner = new ConversationRunner(services, task.Id, false);
        await runner.LoadHistoryAsync();
        var frame = await runner.ReadChangeReviewAsync(FileName, null);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Router.AfterPhysical = () => { started.TrySetResult(); return resume.Task; };
        var delayed = runner.RunStructuredReviewAsync(frame.Revision, GitReviewSide.Unstaged, 0, Primary, null);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            host.Router.AfterPhysical = null;
            var viewed = await runner.SetReviewViewedAsync(frame.Revision, GitReviewSide.Unstaged, 0, true);
            host.Router.Answers.Enqueue(Answer(Second.Model, "malformed"));
            var latest = await runner.RunStructuredReviewAsync(frame.Revision, GitReviewSide.Unstaged, viewed.RunVersion, Second, null);
            Assert.True(latest.Viewed);
            Assert.Equal(StructuredReviewOutcome.Malformed, Assert.Single(latest.LatestRun!.Opinions).Outcome);
            using var payload = JsonDocument.Parse(host.Router.Calls.First().Material);
            Assert.Equal(frame.Unstaged.Text, payload.RootElement.GetProperty("diff").GetString());
        }
        finally { resume.TrySetResult(); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => delayed);
        var current = await runner.ReadStructuredReviewAsync(FileName, null, GitReviewSide.Unstaged, frame.Revision);
        Assert.Equal(Second, Assert.Single(current.LatestRun!.Opinions).Requested);
        Assert.True(current.Viewed);
    }

    [GitFact]
    public async Task Deleted_task_and_rebound_workspace_cannot_publish_a_delayed_opinion()
    {
        var host = Host();
        await using var services = host.Services;
        var catalog = services.GetRequiredService<WorkspaceSessionCatalog>();
        var task = await catalog.CreateAsync(host.Root);
        var runner = new ConversationRunner(services, task.Id, false);
        await runner.LoadHistoryAsync();
        var frame = await runner.ReadChangeReviewAsync(FileName, null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Router.AfterPhysical = () => { entered.TrySetResult(); return finish.Task; };
        var delayed = runner.RunStructuredReviewAsync(frame.Revision, Stage, 0, Primary, null);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await runner.DisposeAsync();
            await catalog.DeleteAsync(task.Id);
            await catalog.FinishDeletedTaskCleanupAsync(task.Id, services);
        }
        finally { finish.TrySetResult(); }
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => delayed);
        Assert.Null(await catalog.ObserveAsync(task.Id));
        Assert.False(File.Exists(TaskStructuredReviewStore.FileFor(Paths, task.Id)));
        await using var deleted = new ConversationRunner(services, (await catalog.CreateAsync(host.Root)).Id, false);
        await deleted.LoadHistoryAsync();
        var current = await deleted.ReadStructuredReviewAsync(FileName, null, Stage, frame.Revision);
        Assert.Null(current.LatestRun);
        Assert.False(current.Viewed);
    }

    [Fact]
    public async Task Eviction_invalidates_versions_even_for_absent_field_baselines()
    {
        var session = await new WorkspaceSessionCatalog(Paths).CreateAsync(Tmp);
        TaskStructuredReviewStore Slot(string name) => new(Paths, session, "physical-id", name, null, Stage);
        var target = Slot("before");
        var absent = target.Observe();
        var running = target.Update((row, next) => row.Begin(absent.RunVersion, next));
        for (var i = 0; i < 16; i++) Slot("other-" + i).Update((row, next) => row.Begin(row.RunVersion, next));
        var missing = target.Observe();
        Assert.True(missing.RunVersion > running.RunVersion);
        Assert.Throws<InvalidOperationException>(() => target.Update((row, next) => row.Begin(absent.RunVersion, next)));
        Assert.Throws<InvalidOperationException>(() => target.Update((row, next) => row.SetViewed(null!, absent.ViewedVersion, next, false)));
        Assert.Throws<InvalidOperationException>(() => target.Update((row, next) => row.Publish(running.RunVersion, next, null!)));
    }
}
