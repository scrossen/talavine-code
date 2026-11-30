using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.Hosting.Secrets;
using SwarmCore.Secrets;
using SwarmCore.Services.Abstractions;
using SwarmCore.Coding;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.Abstractions.Processes;
using System.Text;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed partial class TaskCommandControlTests
{
    private async Task<(string Root, WorkspaceSessionCatalog Catalog, ServiceProvider Services, ConversationRunner Runner)> ProjectCommandsAsync(
        bool git = false, ICredentialStore? credentials = null)
    {
        var root = Directory.CreateDirectory(Path.Combine(Tmp, "command project")).FullName;
        File.WriteAllText(Path.Combine(root, "package.json"), """{"scripts":{"test":"declared"}}""");
        if (git)
        {
            TestGit.InitRepository(root);
            TestGit.RunChecked(root, "add", "package.json");
            TestGit.RunChecked(root, "commit", "-m", "project");
        }
        var catalog = new WorkspaceSessionCatalog(Paths);
        var options = new CodingOptions { RepositoryRoot = root };
        var task = await catalog.CreateAsync(root);
        var services = Services(catalog, new SessionCodingWorkspaceResolver(catalog, Options.Create(options)), options, credentials: credentials);
        var runner = new ConversationRunner(services, task.Id);
        await runner.LoadHistoryAsync();
        return (root, catalog, services, runner);
    }

    private static async Task<(ITaskProjectCommandControl Control, TaskCommandBinding Binding, TaskProjectCommandRevision Revision)> ReviewedAsync(ConversationRunner runner)
    {
        var binding = await runner.CommandControl!.ReadBindingAsync();
        var control = Assert.IsAssignableFrom<ITaskProjectCommandControl>(runner.CommandControl);
        var candidate = Assert.Single((await control.DiscoverAsync(binding)).Candidates);
        return (control, binding, await control.LoadAsync(binding, candidate));
    }

    private static async Task<BackgroundShellInfo> ProjectExitAsync(ConversationRunner runner, string id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var info = runner.CommandControl!.List().Single(s => s.Id == id);
            if (info.Status is BackgroundShellStatus.Stopped or BackgroundShellStatus.Exited) return info;
            await Task.Delay(25, timeout.Token);
        }
    }

    [WindowsFact]
    public async Task Project_command_compare_exchange_rejects_competing_edit_and_deleted_task()
    {
        var (_, catalog, services, runner) = await ProjectCommandsAsync();
        await using var provider = services;
        await using var owner = runner;
        var (control, binding, revision) = await ReviewedAsync(runner);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.RunAsync(binding, revision));
        var second = await control.LoadAsync(binding, revision.Candidate);
        var firstEdit = revision.Definition with { Arguments = ["a"], EnvironmentReferences = ["EXAMPLE_KEY"] };
        var winner = await control.SaveAsync(binding, revision, firstEdit);
        Assert.Equal(1, winner.Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.SaveAsync(binding, second, second.Definition with { TimeoutSeconds = 2 }));
        Assert.Equal(["a"], (await control.LoadAsync(binding, revision.Candidate)).Definition.Arguments);
        var clear = await control.SaveAsync(binding, winner, winner.Definition with { EnvironmentReferences = [], Arguments = [] });
        Assert.Empty(clear.Definition.EnvironmentReferences);
        using (runner.BeginTaskMaintenance()) await catalog.DeleteAsync(binding.TaskId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.SaveAsync(binding, clear, firstEdit));
    }

    [WindowsFact]
    public async Task Project_command_passes_literal_arguments_and_refuses_changed_folder_or_metadata()
    {
        var (root, _, services, runner) = await ProjectCommandsAsync();
        await using var provider = services;
        await using var owner = runner;
        var (control, binding, initial) = await ReviewedAsync(runner);
        var nested = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
        const string value = "quotes \" & | %TEMP% $(stuff) \\";
        var current = await control.SaveAsync(binding, initial, initial.Definition with
        {
            Executable = FixtureImage, Arguments = ["write", "proof.txt", value], RelativeDirectory = "nested",
        });
        var started = await control.RunAsync(binding, current);
        var done = await ProjectExitAsync(runner, started.Id);
        Assert.Equal(0, done.ExitCode);
        Assert.Contains("unchecked", done.ProjectCommandResult);
        Assert.Equal(value, File.ReadAllText(Path.Combine(nested, "proof.txt")));
        Assert.Empty(services.GetRequiredService<BackgroundShellManager>().List(binding.TaskId));
        Directory.Move(nested, nested + "-old");
        Directory.CreateDirectory(nested);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.RunAsync(binding, current));
        Assert.False(File.Exists(Path.Combine(nested, "proof.txt")));
        var fresh = await control.LoadAsync(binding, current.Candidate);
        Assert.True(fresh.RequiresSave);
        var repaired = await control.SaveAsync(binding, fresh, fresh.Definition);
        Assert.False(repaired.RequiresSave);
        File.WriteAllText(Path.Combine(nested, ".git"), "gitdir: alternate");
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.RunAsync(binding, repaired));
        File.Delete(Path.Combine(nested, ".git"));
        File.WriteAllText(Path.Combine(root, "package.json"), """{"scripts":{"test":"changed"}}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.RunAsync(binding, repaired));
        var (_, _, rediscovered) = await ReviewedAsync(runner);
        Assert.True(rediscovered.RequiresSave);
        Assert.Equal(FixtureImage, rediscovered.Definition.Executable);
        Assert.Equal(repaired.Definition.Arguments, rediscovered.Definition.Arguments);
        Assert.Equal("nested", rediscovered.Definition.RelativeDirectory);
    }

    [WindowsFact]
    public async Task Project_command_verifies_single_report_process_and_tracks_later_source_change()
    {
        var (root, _, services, runner) = await ProjectCommandsAsync(git: true);
        await using var provider = services;
        await using var owner = runner;
        var (control, binding, initial) = await ReviewedAsync(runner);
        var counter = Path.Combine(Tmp, "launch-count");
        var current = await control.SaveAsync(binding, initial, initial.Definition with
        {
            Executable = FixtureImage, Arguments = ["project-report", counter, "{reportPath}"], ExpectedEvidence = ProjectCommandExpectedEvidence.JUnit,
        });
        var done = await ProjectExitAsync(runner, (await control.RunAsync(binding, current)).Id);
        Assert.Equal(["ran"], File.ReadAllLines(counter));
        var evidence = Assert.IsType<CodingTestEvidence>(done.TestEvidence);
        Assert.Equal(CodingTestRunStatus.Passed, evidence.Status);
        Assert.Equal(1, evidence.Counts!.Executed);
        var result = runner.ProjectCommandAcceptance!;
        Assert.Equal(CodingTestFreshness.Current, (await runner.ReadTestEvidenceFreshnessAsync(result))[evidence.RunId]);
        File.WriteAllText(Path.Combine(root, "source.txt"), "a changed input");
        Assert.Equal(CodingTestFreshness.Stale, (await runner.ReadTestEvidenceFreshnessAsync(result))[evidence.RunId]);
        Assert.Contains("One owned test process.", (await runner.CommandControl!.ReadOutputAsync(done.Id)).Output);
    }

    [WindowsFact]
    public async Task Project_command_resolves_only_at_run_and_redacts_named_environment_values()
    {
        var vault = new SqliteSecretVault(Paths.SecretsDbPath, new EnvelopeSecretProtector(new NoOpKeyStore(), NullLogger<EnvelopeSecretProtector>.Instance));
        var credentials = new VaultCredentialStore(vault);
        var (_, _, services, runner) = await ProjectCommandsAsync(git: true, credentials: credentials);
        await using var provider = services;
        await using var owner = runner;
        var (control, binding, initial) = await ReviewedAsync(runner);
        const string variable = "FIXTURE_TAG", sentinel = "fixture-only-private-transient";
        var inherited = "FIXTURE_" + Guid.NewGuid().ToString("N") + "_PRIVATE_KEY";
        const string top = "synthetic-first-private-line", bottom = "synthetic-last-private-line";
        var current = await control.SaveAsync(binding, initial, initial.Definition with
        {
            Executable = FixtureImage, Arguments = ["project-report", Path.Combine(Tmp, "runs.txt"), "{reportPath}", variable, inherited],
            EnvironmentReferences = [variable], ExpectedEvidence = ProjectCommandExpectedEvidence.JUnit,
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => control.RunAsync(binding, current));
        Assert.Contains(variable, error.Message);
        Assert.Empty(runner.CommandControl!.List());
        await vault.SetAsync(new SecretWriteRequest { Name = variable, Value = sentinel });
        Environment.SetEnvironmentVariable(inherited, top + "\r\n" + bottom);
        try
        {
            var done = await ProjectExitAsync(runner, (await control.RunAsync(binding, current)).Id);
            Assert.Equal(0, done.ExitCode);
            var output = (await runner.CommandControl!.ReadOutputAsync(done.Id)).Output;
            var evidence = Assert.IsType<CodingTestEvidence>(done.TestEvidence);
            var report = await runner.ReadTestReportAsync(runner.ProjectCommandAcceptance!, evidence.RunId);
            var retained = await runner.ReadTestCommandOutputAsync(runner.ProjectCommandAcceptance!, evidence.RunId);
            Assert.Contains(variable, output);
            Assert.Contains(variable, Encoding.UTF8.GetString(retained!));
            foreach (var text in new[] { output, Encoding.UTF8.GetString(retained!), Encoding.UTF8.GetString(report!) })
                foreach (var hidden in new[] { sentinel, top, bottom }) Assert.DoesNotContain(hidden, text);
        }
        finally { Environment.SetEnvironmentVariable(inherited, null); }
        Assert.DoesNotContain(sentinel, File.ReadAllText(TaskProjectCommandStore.FileFor(Paths, binding.TaskId)));
    }

    [WindowsFact]
    public async Task Project_command_stop_returns_cleanup_pending_but_holds_owner_through_job_verification()
    {
        var (root, _, services, runner) = await ProjectCommandsAsync();
        await using var provider = services;
        await using var owner = runner;
        var (control, binding, initial) = await ReviewedAsync(runner);
        var current = await control.SaveAsync(binding, initial, initial.Definition with
            { Executable = FixtureImage, Arguments = ["terminal-descendant"] });
        using var release = new ManualResetEventSlim();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        ChildProcessLifetimeContainment.DelayEmptyJobForTests.Value = _ => !release.IsSet;
        try
        {
            var run = await control.RunAsync(binding, current);
            var pair = await DescendantsAsync(root, timeout.Token);
            using var parent = pair.Child;
            using var child = pair.Grandchild;
            var pending = await Task.Run(() => runner.CommandControl!.Stop(run.Id)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(BackgroundShellStatus.CleanupPending, pending.Status);
            Assert.Throws<InvalidOperationException>(() => runner.CommandControl!.Remove(run.Id));
            var closing = runner.DisposeAsync().AsTask();
            Assert.False(closing.IsCompleted);
            Assert.Throws<TaskOwnedElsewhereException>(() => new ConversationRunner(services, binding.TaskId));
            release.Set();
            await closing.WaitAsync(timeout.Token);
            Assert.True(parent.HasExited && child.HasExited);
        }
        finally { release.Set(); ChildProcessLifetimeContainment.DelayEmptyJobForTests.Value = null; }
    }

    [WindowsFact]
    public async Task Project_command_timeout_ends_its_descendants()
    {
        var (root, _, services, runner) = await ProjectCommandsAsync();
        await using var provider = services;
        await using var owner = runner;
        var (control, binding, initial) = await ReviewedAsync(runner);
        var current = await control.SaveAsync(binding, initial, initial.Definition with
            { Executable = FixtureImage, Arguments = ["terminal-descendant"], TimeoutSeconds = 4 });
        var started = await control.RunAsync(binding, current);
        var pidPath = Path.Combine(root, "descendants.pid");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!File.Exists(pidPath)) await Task.Delay(20, limit.Token);
        var ids = File.ReadAllText(pidPath).Split(' ').Select(int.Parse).ToArray();
        using var parent = Process.GetProcessById(ids[0]);
        using var child = Process.GetProcessById(ids[1]);
        Assert.Contains("timed out", (await ProjectExitAsync(runner, started.Id)).ProjectCommandResult);
        Assert.True(parent.HasExited && child.HasExited);
    }
}
