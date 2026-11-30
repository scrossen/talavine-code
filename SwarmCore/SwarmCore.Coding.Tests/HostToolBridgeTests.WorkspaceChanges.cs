using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Abstractions.Tools;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Native;
using SwarmCore.Testing;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public partial class HostToolBridgeTests
{
    private sealed record WorkspaceProbeResult(bool Succeeded = true,
        [property: JsonIgnore] bool NoPhysicalAction = false) : IToolDispatchEvidence;

    private static async Task<HostToolResult> WorkspaceCall(string root, Func<Task> action,
        bool success = true, bool undispatched = false, string toolId = "shell.exec")
    {
        var tool = ToolDescriptor.Create<EchoInput, WorkspaceProbeResult>(toolId, "test", "Workspace probe",
            ToolCostClass.Cheap, ToolSideEffect.Exec, async (_, _) =>
            {
                await action();
                return new WorkspaceProbeResult(success, undispatched);
            });
        var services = new ServiceCollection();
        services.AddSingleton<ActiveCodingWorkspaces>();
        services.AddSingleton<ICurrentTurnContextAccessor, AsyncLocalCurrentTurnContextAccessor>();
        services.AddSingleton<IProfileResolver>(new FakeResolver([tool], () => { }));
        services.AddSwarmCoreHostToolBridge();
        await using var provider = services.BuildServiceProvider();
        using var active = provider.GetRequiredService<ActiveCodingWorkspaces>()
            .Enter("conv", new CodingWorkspace { RepositoryRoot = root }, planMode: false);
        return await provider.GetRequiredService<HostToolBridgeBroker>()
            .CallAsync("conv", HostToolBridgeCatalog.McpName(toolId), Args(new { }), default);
    }

    private static void WorkspaceGit(string root, params string[] args)
    {
        var result = TestGit.Run(root, args);
        Assert.True(result.ExitCode == 0, result.Error);
    }

    private static void InitializeWorkspaceGit(string root)
    {
        WorkspaceGit(root, "init");
        WorkspaceGit(root, "config", "user.name", "Test");
        WorkspaceGit(root, "config", "user.email", "test@example.invalid");
        File.WriteAllText(Path.Combine(root, "tracked.txt"), "baseline");
        WorkspaceGit(root, "add", ".");
        WorkspaceGit(root, "commit", "-m", "baseline");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_change_observes_a_real_write_even_when_the_call_commits_it(bool commit)
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-write");
        var root = owned.Path;
        InitializeWorkspaceGit(root);
        var result = await WorkspaceCall(root, async () =>
        {
            await File.WriteAllTextAsync(Path.Combine(root, "tracked.txt"), "changed");
            if (commit) { WorkspaceGit(root, "add", "."); WorkspaceGit(root, "commit", "-m", "change"); }
        });
        Assert.False(result.IsError);
        Assert.True(result.WorkspaceChangeObserved);
        Assert.Equal("changed", File.ReadAllText(Path.Combine(root, "tracked.txt")));
        if (commit) Assert.Empty(TestGit.Run(root, ["status", "--porcelain"]).Output.Trim());
    }

    [Theory]
    [InlineData("new")]
    [InlineData("dirty")]
    [InlineData("delete")]
    public async Task Workspace_change_observes_created_dirty_and_deleted_files(string mode)
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-delta");
        var root = owned.Path;
        InitializeWorkspaceGit(root);
        if (mode == "dirty") File.WriteAllText(Path.Combine(root, "tracked.txt"), "earlier dirty bytes");
        var result = await WorkspaceCall(root, async () =>
        {
            if (mode == "delete") File.Delete(Path.Combine(root, "tracked.txt"));
            else await File.WriteAllTextAsync(Path.Combine(root, mode == "new" ? "new.txt" : "tracked.txt"), "changed");
        });
        Assert.True(result.WorkspaceChangeObserved);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("same-bytes")]
    [InlineData("commit-existing")]
    [InlineData("empty-commit")]
    public async Task Workspace_change_rejects_success_without_fresh_workspace_bytes(string mode)
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-unchanged");
        var root = owned.Path;
        InitializeWorkspaceGit(root);
        if (mode == "commit-existing") File.WriteAllText(Path.Combine(root, "tracked.txt"), "earlier dirty bytes");
        var before = File.ReadAllText(Path.Combine(root, "tracked.txt"));
        var result = await WorkspaceCall(root, async () =>
        {
            if (mode == "same-bytes") await File.WriteAllTextAsync(Path.Combine(root, "tracked.txt"), before);
            else if (mode == "commit-existing") { WorkspaceGit(root, "add", "."); WorkspaceGit(root, "commit", "-m", "existing"); }
            else if (mode == "empty-commit") WorkspaceGit(root, "commit", "--allow-empty", "-m", "metadata only");
            else _ = File.ReadAllText(Path.Combine(root, "tracked.txt"));
        });
        Assert.False(result.IsError);
        Assert.False(result.WorkspaceChangeObserved);
        Assert.Equal(before, File.ReadAllText(Path.Combine(root, "tracked.txt")));
    }

    [Theory]
    [InlineData(false, false, "shell.exec")]
    [InlineData(true, true, "shell.exec")]
    [InlineData(true, false, "shell.other")]
    public async Task Workspace_change_does_not_enrich_failed_undispatched_or_other_tools(bool success, bool undispatched, string toolId)
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-negative");
        InitializeWorkspaceGit(owned.Path);
        var result = await WorkspaceCall(owned.Path,
            () => File.WriteAllTextAsync(Path.Combine(owned.Path, "tracked.txt"), "changed"), success, undispatched, toolId);
        Assert.False(result.WorkspaceChangeObserved);
    }

    [Fact]
    public async Task Workspace_change_supports_a_small_workspace_without_git()
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-no-git");
        var result = await WorkspaceCall(owned.Path,
            () => File.WriteAllTextAsync(Path.Combine(owned.Path, "new.txt"), "changed"));
        Assert.True(result.WorkspaceChangeObserved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_change_does_not_borrow_an_overlapping_calls_edit(bool nested)
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-overlap");
        InitializeWorkspaceGit(owned.Path);
        var inner = nested ? Path.Combine(owned.Path, "nested") : owned.Path;
        Directory.CreateDirectory(inner);
        var readerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = WorkspaceCall(owned.Path, async () =>
        {
            readerStarted.SetResult();
            await releaseReader.Task;
        });
        await readerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        HostToolResult writer;
        try
        {
            writer = await WorkspaceCall(inner, () => File.WriteAllTextAsync(Path.Combine(inner, "changed.txt"), "changed"));
        }
        finally { releaseReader.SetResult(); }
        Assert.False(writer.WorkspaceChangeObserved);
        Assert.False((await reader).WorkspaceChangeObserved);
        Assert.True(File.Exists(Path.Combine(inner, "changed.txt")));
    }

    [Theory]
    [InlineData("large-before")]
    [InlineData("large-after")]
    [InlineData("linked")]
    public async Task Workspace_change_does_not_treat_incomplete_comparison_as_a_change(string mode)
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-incomplete");
        var path = Path.Combine(owned.Path, "large.bin");
        void LargeFile() { using var file = File.Create(path); file.SetLength(17 * 1024 * 1024); }
        if (mode == "large-before") LargeFile();
        if (mode == "linked")
            File.CreateSymbolicLink(Path.Combine(owned.Path, "linked.txt"), Path.Combine(owned.Path, "missing.txt"));
        var result = await WorkspaceCall(owned.Path, async () =>
        {
            await File.WriteAllTextAsync(Path.Combine(owned.Path, "new.txt"), "changed");
            if (mode == "large-after") LargeFile();
        });
        Assert.False(result.IsError);
        Assert.False(result.WorkspaceChangeObserved);
    }

    [Fact]
    public async Task Workspace_change_supports_an_unborn_repository()
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-unborn");
        WorkspaceGit(owned.Path, "init");
        var result = await WorkspaceCall(owned.Path,
            () => File.WriteAllTextAsync(Path.Combine(owned.Path, "new.txt"), "changed"));
        Assert.True(result.WorkspaceChangeObserved);
    }

    [Theory]
    [InlineData("index-only")]
    [InlineData("permissions-only")]
    [InlineData("git-init-only")]
    public async Task Workspace_change_rejects_metadata_without_file_content_changes(string mode)
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-metadata");
        if (mode != "git-init-only") InitializeWorkspaceGit(owned.Path);
        if (mode == "permissions-only") File.WriteAllText(Path.Combine(owned.Path, "tracked.txt"), "earlier dirty bytes");
        var result = await WorkspaceCall(owned.Path, () =>
        {
            if (mode == "index-only") WorkspaceGit(owned.Path, "rm", "--cached", "--", "tracked.txt");
            else if (mode == "git-init-only") WorkspaceGit(owned.Path, "init");
            else if (!OperatingSystem.IsWindows())
            {
                var path = Path.Combine(owned.Path, "tracked.txt");
                File.SetUnixFileMode(path, File.GetUnixFileMode(path) ^ UnixFileMode.GroupWrite);
            }
            return Task.CompletedTask;
        });
        Assert.False(result.IsError);
        Assert.False(result.WorkspaceChangeObserved);
    }

    [Fact]
    public void Workspace_change_root_overlap_is_conservative()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!;
        using var outer = SwarmCore.Coding.Routing.WorkspaceObservation.Begin(root);
        using var inner = SwarmCore.Coding.Routing.WorkspaceObservation.Begin(Path.GetTempPath());
        Assert.False(outer!.Complete());
        Assert.False(inner!.Complete());
    }

    [Fact]
    public async Task Workspace_change_does_not_borrow_a_write_through_a_directory_alias()
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-alias");
        var root = Path.Combine(owned.Path, "repo");
        Directory.CreateDirectory(root);
        InitializeWorkspaceGit(root);
        var alias = Path.Combine(owned.Path, "alias");
        Directory.CreateSymbolicLink(alias, root);
        var result = await WorkspaceCall(root, async () =>
        {
            var other = await WorkspaceCall(alias, () => File.WriteAllTextAsync(Path.Combine(alias, "tracked.txt"), "other call"));
            Assert.False(other.WorkspaceChangeObserved);
        });
        Assert.False(result.WorkspaceChangeObserved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_change_rejects_force_adding_preexisting_ignored_content(bool directory)
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-ignored");
        InitializeWorkspaceGit(owned.Path);
        File.WriteAllText(Path.Combine(owned.Path, ".gitignore"), directory ? "ignored/\n" : "ignored.txt\n");
        WorkspaceGit(owned.Path, "add", ".gitignore"); WorkspaceGit(owned.Path, "commit", "-m", "ignore");
        var relative = directory ? "ignored/existing.txt" : "ignored.txt";
        if (directory) Directory.CreateDirectory(Path.Combine(owned.Path, "ignored"));
        File.WriteAllText(Path.Combine(owned.Path, relative), "preexisting");
        var result = await WorkspaceCall(owned.Path, () =>
        {
            WorkspaceGit(owned.Path, "add", "-f", "--", relative);
            return Task.CompletedTask;
        });
        Assert.False(result.WorkspaceChangeObserved);
    }

    [Fact]
    public async Task Workspace_change_rejects_changed_metadata_normalization_without_new_bytes()
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-attributes");
        InitializeWorkspaceGit(owned.Path);
        File.WriteAllText(Path.Combine(owned.Path, ".gitattributes"), "tracked.txt text\n");
        File.WriteAllText(Path.Combine(owned.Path, "tracked.txt"), "before\r\n");
        WorkspaceGit(owned.Path, "add", "."); WorkspaceGit(owned.Path, "commit", "-m", "attributes");
        var result = await WorkspaceCall(owned.Path, () =>
        {
            Directory.CreateDirectory(Path.Combine(owned.Path, ".git", "info"));
            File.WriteAllText(Path.Combine(owned.Path, ".git", "info", "attributes"), "tracked.txt -text\n");
            File.SetLastWriteTimeUtc(Path.Combine(owned.Path, "tracked.txt"), DateTime.UtcNow.AddSeconds(2));
            return Task.CompletedTask;
        });
        Assert.False(result.WorkspaceChangeObserved);
        Assert.Equal("before\r\n", File.ReadAllText(Path.Combine(owned.Path, "tracked.txt")));
    }

    [Fact]
    public async Task Workspace_change_observes_new_content_while_initializing_git()
    {
        using var owned = TestTempDirectory.Create("bridge-workspace-new-git");
        var result = await WorkspaceCall(owned.Path, async () =>
        {
            WorkspaceGit(owned.Path, "init");
            await File.WriteAllTextAsync(Path.Combine(owned.Path, "new.txt"), "new content");
        });
        Assert.True(result.WorkspaceChangeObserved);
    }
}
