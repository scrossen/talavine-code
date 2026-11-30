using System.Diagnostics;
using System.Text.Json;
using SwarmCode.Hosting;
using SwarmCore.Testing;
using Talavine.TestSupport;

namespace SwarmCode.Tests;

public sealed class TaskCreationCommandTests
{
    [Fact]
    public void Creation_requires_an_explicit_checkout_and_excludes_prompt_permission_and_fallback_modes()
    {
        var root = Path.GetFullPath("fixture");
        Assert.Null(CliOptions.Parse(["--preview-task", "--repo", root]).Error);
        foreach (var extra in new[] { new[] { "--yes" }, ["--no-handoff"], ["--prompt", "go"], ["--repo", root],
                     ["--from-branch", "refs/heads/main"], ["--operation-id", "invalid"], ["--preview-task"] })
            Assert.NotNull(CliOptions.Parse(["--create-task", "--repo", root, .. extra]).Error);
        Assert.NotNull(CliOptions.Parse(["--create-task"]).Error);
        Assert.NotNull(CliOptions.Parse(["--create-task", "--repo", "."]).Error);
    }

    [GitFact]
    public async Task Real_cli_previews_explicit_repo_and_retries_checked_worktree_after_branch_moves()
    {
        using var scratch = TestTempDirectory.Create("task-create-cli");
        var root = Directory.CreateDirectory(Path.Combine(scratch.Path, "repo")).FullName;
        TestGit.InitRepository(root);
        TestGit.RunChecked(root, "commit", "--allow-empty", "-m", "fixture");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var prefs = new AppPreferencesStore(paths);
        prefs.Update(p => { p.DefaultLane = "fixture"; p.DefaultModel = "selected"; p.HandOffOnRefusal = false; });
        var preview = await Run("--preview-task", "--repo", root);
        var selected = preview.GetProperty("branches")[0];
        var id = Guid.NewGuid().ToString("D");
        string[] create = ["--create-task", "--repo", root, "--from-branch", selected.GetProperty("ref").GetString()!,
            "--base", selected.GetProperty("commit").GetString()!, "--operation-id", id];
        var first = await Run(create);
        TestGit.RunChecked(root, "commit", "--allow-empty", "-m", "next");
        Assert.Equal(first.GetRawText(), (await Run(create)).GetRawText());
        var catalog = new WorkspaceSessionCatalog(paths);
        var saved = Assert.Single(await catalog.ObserveListAsync());
        Assert.Equal("selected", saved.Selection!.Model);
        Assert.False(prefs.Current.HandOffOnRefusal);
        Assert.Equal(saved.Id, first.GetProperty("taskId").GetString());
        Assert.Equal(saved.WorkingRoot, first.GetProperty("checkout").GetString());
        Assert.Equal(saved.Id, CliOptions.Parse(first.GetProperty("serveArgs").EnumerateArray().Select(a => a.GetString()!).ToArray()).ServeTask);
        Assert.Null(new FileConversationJobStore(paths).Load(saved.Id));
        async Task<JsonElement> Run(params string[] args)
        {
            var binary = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "swarmcode.exe" : "swarmcode");
            var start = new ProcessStartInfo(binary) { WorkingDirectory = scratch.Path, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            start.Environment[SwarmCodeDataPaths.HomeEnvironmentVariable] = paths.RootDirectory;
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)); }
            finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
            Assert.True(process.ExitCode == 0, await errors);
            return JsonSerializer.Deserialize<JsonElement>(await output);
        }
    }
}
