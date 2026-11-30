using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed class ConversationExportWorkspaceTests : TempDirTest
{
    [GitFact]
    public async Task Relative_exports_use_the_selected_worktree_and_hold_when_its_binding_is_unavailable()
    {
        var main = InitRepository();
        var catalog = new WorkspaceSessionCatalog(Paths);
        var worktrees = new TaskWorkspaceService(catalog, Paths);
        var choices = await worktrees.ReadChoicesAsync(main);
        var branch = Assert.Single(choices.Branches);
        var first = await worktrees.CreateAsync(choices, branch, null, null, null, false);
        var second = await worktrees.CreateAsync(choices, branch, null, null, null, false);
        var firstRoot = Assert.IsType<TaskWorktreeBinding>(first.TaskWorktree).Worktree.WorkingRoot;
        var secondRoot = Assert.IsType<TaskWorktreeBinding>(second.TaskWorktree).Worktree.WorkingRoot;

        var store = new FileAgentSessionStore(Paths);
        await store.AppendAsync(first.Id, ChatMessage.Text(ChatRole.User, "First task transcript"));
        await store.AppendAsync(second.Id, ChatMessage.Text(ChatRole.User, "Second task transcript"));
        await using var provider = CreateRunnerProvider(main, catalog, store);
        await using var firstRunner = new ConversationRunner(provider, first.Id);
        await using var secondRunner = new ConversationRunner(provider, second.Id);
        await catalog.RenameAsync(first.Id, "First task current title");
        await catalog.RenameAsync(second.Id, "Second task current title");

        var relative = Path.Combine("notes", "same.md");
        var mainFile = Path.Combine(main, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(mainFile)!);
        await File.WriteAllTextAsync(mainFile, "Main checkout file");
        var exports = await Task.WhenAll(firstRunner.ExportTranscriptAsync(relative), secondRunner.ExportTranscriptAsync(relative));
        Assert.Equal(new[] { Path.Combine(firstRoot, relative), Path.Combine(secondRoot, relative) }, exports);
        var firstMarkdown = await File.ReadAllTextAsync(exports[0]!);
        var secondMarkdown = await File.ReadAllTextAsync(exports[1]!);
        Assert.StartsWith("# First task current title", firstMarkdown);
        Assert.Contains("First task transcript", firstMarkdown);
        Assert.DoesNotContain("Second task transcript", firstMarkdown);
        Assert.StartsWith("# Second task current title", secondMarkdown);
        Assert.Contains("Second task transcript", secondMarkdown);
        Assert.Equal("Main checkout file", await File.ReadAllTextAsync(mainFile));

        var parentTarget = Path.Combine(Path.GetDirectoryName(firstRoot)!, "parent-export.md");
        Assert.Equal(parentTarget, await firstRunner.ExportTranscriptAsync(Path.Combine("..", "parent-export.md")));
        Assert.Contains("First task transcript", await File.ReadAllTextAsync(parentTarget));

        Directory.Move(firstRoot, Path.Combine(Tmp, "relocated-first-worktree"));
        var missing = await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => firstRunner.ExportTranscriptAsync(relative));
        Assert.Contains("working folder is unavailable", missing.Message);
        Assert.False(Directory.Exists(firstRoot));

        TestGit.RunChecked(secondRoot, "switch", "-c", "repurposed");
        var repurposed = await Assert.ThrowsAsync<TaskWorktreeUnavailableException>(() => secondRunner.ExportTranscriptAsync("wrong-branch.md"));
        Assert.Contains("checkout or branch changed", repurposed.Message);
        Assert.False(File.Exists(Path.Combine(secondRoot, "wrong-branch.md")));
        Assert.False(File.Exists(Path.Combine(main, "wrong-branch.md")));

        var explicitTarget = Path.Combine(Tmp, "explicit.md");
        Assert.Equal(explicitTarget, await firstRunner.ExportTranscriptAsync($"\"{explicitTarget}\""));
        Assert.Contains("First task transcript", await File.ReadAllTextAsync(explicitTarget));
        var profileExport = Assert.IsType<string>(await firstRunner.ExportTranscriptAsync(null));
        Assert.Equal(Path.Combine(Paths.RootDirectory, "exports"), Path.GetDirectoryName(profileExport));
        Assert.StartsWith("first-task-current-title-", Path.GetFileName(profileExport));
        Assert.Equal("Main checkout file", await File.ReadAllTextAsync(mainFile));
    }

    [GitFact]
    public async Task Relative_export_held_after_transcript_read_cannot_write_after_task_deletion()
    {
        var main = InitRepository();
        var catalog = new WorkspaceSessionCatalog(Paths);
        var worktrees = new TaskWorkspaceService(catalog, Paths);
        var choices = await worktrees.ReadChoicesAsync(main);
        var task = await worktrees.CreateAsync(choices, Assert.Single(choices.Branches), null, null, null, false);
        var taskRoot = Assert.IsType<TaskWorktreeBinding>(task.TaskWorktree).Worktree.WorkingRoot;
        var store = new PausedTranscriptStore(new FileAgentSessionStore(Paths));
        await store.AppendAsync(task.Id, ChatMessage.Text(ChatRole.User, "Only this task's transcript"));
        var mainFile = Path.Combine(main, "export.md");
        await File.WriteAllTextAsync(mainFile, "Existing foreground file");

        await using var provider = CreateRunnerProvider(main, catalog, store);
        await using var runner = new ConversationRunner(provider, task.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var export = runner.ExportTranscriptAsync("export.md", timeout.Token);
        try
        {
            await store.Copied.Task.WaitAsync(timeout.Token);
            await new WorkspaceSessionCatalog(Paths).DeleteAsync(task.Id, timeout.Token);
        }
        finally { store.Release.TrySetResult(); }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => export);
        Assert.Contains("deleted", failure.Message);
        Assert.Equal("Existing foreground file", await File.ReadAllTextAsync(mainFile));
        Assert.False(File.Exists(Path.Combine(taskRoot, "export.md")));
    }

    [Fact]
    public async Task A_local_relative_export_cannot_write_after_its_workspace_read_races_task_deletion()
    {
        var foreground = Directory.CreateDirectory(Path.Combine(Tmp, "foreground")).FullName;
        var local = Directory.CreateDirectory(Path.Combine(Tmp, "local")).FullName;
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(local);
        var store = new FileAgentSessionStore(Paths);
        await store.AppendAsync(task.Id, ChatMessage.Text(ChatRole.User, "Local transcript"));
        var foregroundFile = Path.Combine(foreground, "export.md");
        await File.WriteAllTextAsync(foregroundFile, "Foreground file");
        var resolver = new SessionCodingWorkspaceResolver(catalog, Options.Create(new CodingOptions { RepositoryRoot = foreground }));
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var export = SessionTranscriptExport.WriteAsync(catalog, store, task.Id, "export.md", null, async ct =>
        {
            var workspace = await resolver.ResolveAsync(task.Id, ct);
            Assert.Equal(local, workspace?.FullRoot);
            captured.TrySetResult();
            await release.Task.WaitAsync(ct);
            return workspace;
        }, timeout.Token);
        try
        {
            await captured.Task.WaitAsync(timeout.Token);
            await new WorkspaceSessionCatalog(Paths).DeleteAsync(task.Id, timeout.Token);
        }
        finally { release.TrySetResult(); }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => export);
        Assert.Contains("deleted", failure.Message);
        Assert.False(File.Exists(Path.Combine(local, "export.md")));
        Assert.Equal("Foreground file", await File.ReadAllTextAsync(foregroundFile));
    }

    private string InitRepository()
    {
        var main = Path.Combine(Tmp, "main");
        Directory.CreateDirectory(main);
        TestGit.InitRepository(main);
        TestGit.RunChecked(main, "commit", "--allow-empty", "-m", "Baseline");
        return main;
    }

    private ServiceProvider CreateRunnerProvider(string main, WorkspaceSessionCatalog catalog, IAgentSessionStore store)
        => new ServiceCollection().AddLogging()
            .AddSingleton(Paths)
            .AddSingleton(catalog)
            .AddSingleton(store)
            .AddSingleton(Options.Create(new CodingOptions { RepositoryRoot = main }))
            .AddSingleton<ICodingWorkspaceResolver, SessionCodingWorkspaceResolver>()
            .BuildServiceProvider();

    private sealed class PausedTranscriptStore(IAgentSessionStore store) : IAgentSessionStore
    {
        public TaskCompletionSource Copied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<List<ChatMessage>> LoadAsync(string conversationId, CancellationToken ct = default)
        {
            var messages = await store.LoadAsync(conversationId, ct);
            Copied.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return messages;
        }

        public Task AppendAsync(string conversationId, ChatMessage message, CancellationToken ct = default)
            => store.AppendAsync(conversationId, message, ct);

        public Task AppendRangeAsync(string conversationId, IReadOnlyList<ChatMessage> messages, CancellationToken ct = default)
            => store.AppendRangeAsync(conversationId, messages, ct);
    }
}
