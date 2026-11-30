using System.Text.Json;
using Bunit;
using AngleSharp.Html.Dom;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Pages;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Tests;
using SwarmCore.Abstractions.IO;
using SwarmCore.Coding.Agents;
using SwarmCore.Testing;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class NewTaskTests
{
    [Fact]
    public async Task App_startup_reaps_abandoned_snapshot_scratch_without_opening_a_task()
    {
        await using var temp = TestTempDirectory.Create("snapshot-startup-sweep");
        var paths = new SwarmCodeDataPaths(Path.Combine(temp.Path, "profile"));
        await new SwarmCore.HarnessLearning.FileHarnessLearningState(Path.Combine(paths.RootDirectory, "harness-learning")).SetPausedAsync(true);
        await File.WriteAllTextAsync(paths.UserConfigPath, """
            {"Coding":{"SelfImprovement":{"Enabled":false},"Schedules":{"StartupDelay":"01:00:00"}}}
            """);
        var root = Path.Combine(paths.RootDirectory, "task-worktree-snapshots");
        using var active = ManagedScratch.Create(root, "task-capture");
        var abandoned = Path.Combine(root, "task-capture-abandoned");
        Directory.CreateDirectory(abandoned);
        await File.WriteAllTextAsync(Path.Combine(abandoned, ManagedScratch.MarkerFileName), JsonSerializer.Serialize(new
        {
            ProcessId = Environment.ProcessId, StartedUtcTicks = DateTime.UtcNow.AddYears(-1).Ticks, CreatedUtc = DateTime.UtcNow,
        }));
        await File.WriteAllTextAsync(Path.Combine(abandoned, "copied.txt"), "abandoned copied bytes");

        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (Directory.Exists(abandoned)) await Task.Delay(25, timeout.Token);
        Assert.True(Directory.Exists(active.Path));
        Assert.Null(state.Workspace);
    }

    [GitFact]
    public async Task New_task_defaults_to_local_and_creates_the_selected_worktree_from_committed_files()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var root = fixture.Root;
        TestGit.InitRepository(root);
        var file = Path.Combine(root, "task.txt");
        await File.WriteAllTextAsync(file, "committed files");
        TestGit.RunChecked(root, "add", "--", "task.txt");
        TestGit.RunChecked(root, "commit", "-m", "starting commit");
        var startingCommit = TestGit.RunChecked(root, "rev-parse", "HEAD").Trim();
        await File.WriteAllTextAsync(file, "uncommitted project change");

        await using var renderer = new BunitContext();
        renderer.Services.AddSingleton(fixture.State);
        var page = renderer.Render<NewTask>();
        Assert.Equal("Local", Assert.IsAssignableFrom<IHtmlSelectElement>(page.Find("select")).Value);
        await page.Find("select").ChangeAsync("Worktree");
        Assert.Contains(startingCommit, page.Markup);
        await page.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty);

        var navigation = renderer.Services.GetRequiredService<NavigationManager>();
        page.WaitForAssertion(() =>
        {
            Assert.True(page.FindAll("[role=alert]").Count == 0, string.Join(" ", page.FindAll("[role=alert]").Select(alert => alert.TextContent)));
            Assert.Contains("/session/", navigation.Uri);
        });
        var id = new Uri(navigation.Uri).Segments.Last();
        var created = await fixture.State.Sessions.GetAsync(id);
        var binding = Assert.IsType<TaskWorktreeBinding>(created?.TaskWorktree);
        Assert.Equal(root, created!.RepositoryRoot);
        Assert.Equal(startingCommit, binding.Worktree.BaseCommit);
        Assert.Equal("committed files", await File.ReadAllTextAsync(Path.Combine(binding.Worktree.WorkingRoot, "task.txt")));
        Assert.Equal("uncommitted project change", await File.ReadAllTextAsync(file));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }

    [GitFact]
    public async Task Including_current_changes_requires_review_and_only_copies_checked_untracked_files()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var root = fixture.Root;
        TestGit.InitRepository(root);
        var tracked = Path.Combine(root, "work.txt");
        await File.WriteAllTextAsync(tracked, "baseline");
        TestGit.RunChecked(root, "add", "--", "work.txt");
        TestGit.RunChecked(root, "commit", "-m", "starting commit");
        await File.AppendAllTextAsync(Path.Combine(root, ".git", "info", "exclude"), "\n/profile/\n");
        await File.WriteAllTextAsync(tracked, "current tracked");
        await File.WriteAllTextAsync(Path.Combine(root, "include.txt"), "selected file");
        await File.WriteAllTextAsync(Path.Combine(root, "leave.txt"), "unselected file");

        await using var renderer = new BunitContext();
        renderer.Services.AddSingleton(fixture.State);
        var page = renderer.Render<NewTask>();
        var wait = TimeSpan.FromSeconds(60);
        page.Find("select").Change("Worktree");
        page.WaitForAssertion(() => Assert.Contains("Starting commit", page.Markup), wait);
        page.Find("input[type=checkbox]").Change(true);
        page.Find("form").Submit();
        page.WaitForAssertion(() => Assert.Contains("Preview the current changes", page.Find("[role=alert]").TextContent), wait);

        page.FindAll("button").Single(button => button.TextContent == "Preview current changes").Click();
        page.WaitForAssertion(() =>
        {
            var alerts = page.FindAll("[role=alert]");
            Assert.True(alerts.Count == 0, string.Join(" ", alerts.Select(alert => alert.TextContent)));
            Assert.Contains(root, page.Markup);
            Assert.Contains("work.txt", page.Find("ul[aria-label='Files in the snapshot preview']").TextContent);
        }, wait);
        var selected = page.FindAll("ul[aria-label='Files in the snapshot preview'] label").Single(label => label.TextContent.Trim() == "include.txt");
        selected.QuerySelector("input")!.Change(true);
        page.Find("form").Submit();
        var navigation = renderer.Services.GetRequiredService<NavigationManager>();
        page.WaitForAssertion(() =>
        {
            Assert.True(page.FindAll("[role=alert]").Count == 0, string.Join(" ", page.FindAll("[role=alert]").Select(alert => alert.TextContent)));
            Assert.Contains("/session/", navigation.Uri);
        }, wait);

        var id = new Uri(navigation.Uri).Segments.Last();
        var created = await fixture.State.Sessions.GetAsync(id);
        var binding = Assert.IsType<TaskWorktreeBinding>(created?.TaskWorktree);
        Assert.Equal("current tracked", await File.ReadAllTextAsync(Path.Combine(binding.Worktree.WorkingRoot, "work.txt")));
        Assert.Equal("selected file", await File.ReadAllTextAsync(Path.Combine(binding.Worktree.WorkingRoot, "include.txt")));
        Assert.False(File.Exists(Path.Combine(binding.Worktree.WorkingRoot, "leave.txt")));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }
}
