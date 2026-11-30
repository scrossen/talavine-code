using System.Text.Json;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Projects;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.Testing;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed class CheckoutPreparationTests
{
    private static readonly AgentProcedurePlannerRoute StartingRoute = new("api", "openai", "model-b");
    private static readonly AgentProcedurePlannerRoute ActualRoute = new("api", "openai", "model-a");

    private sealed class Store : ICheckoutPreparationCommitStore
    {
        public AgentProcedureHistory? Current;
        public bool RejectAcceptance;
        public Action? BeforeCommit;
        public async Task<bool> CompareExchangeCheckedAsync(AgentProcedureKey key, long version, AgentProcedureHistory replacement,
            Func<CancellationToken, Task<bool>> check, CancellationToken ct)
        {
            BeforeCommit?.Invoke();
            return await check(ct) && await CompareExchangeAsync(key, version, replacement, ct);
        }
        public Task<AgentProcedureHistory?> GetAsync(AgentProcedureKey key, CancellationToken ct = default) => Task.FromResult(Current);
        public Task<IReadOnlyList<AgentProcedureHistory>> ListAsync(string profileId, string agentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> CompareExchangeAsync(AgentProcedureKey key, long version, AgentProcedureHistory replacement, CancellationToken ct = default)
        {
            if (RejectAcceptance && replacement.ActiveRevisionId is not null || version != (Current?.Version ?? 0)) return Task.FromResult(false);
            Current = replacement;
            return Task.FromResult(true);
        }
    }

    private sealed class Checkout : IDisposable
    {
        private readonly TestTempDirectory _folder = TestTempDirectory.Create("prepare-checkout");
        public readonly Store Store = new();
        public readonly TaskCommandBinding Binding;
        public readonly TaskProjectCommandRevision Command;
        public readonly CheckoutPreparation Job;
        public string Compatibility = "metadata/toolchain/v1";
        public int Planned, Dispatched;
        public Func<BackgroundShellInfo, BackgroundShellInfo> Change = value => value;
        public bool Crash;
        public Checkout()
        {
            var root = Directory.CreateDirectory(_folder.Combine("checkout")).FullName;
            TestGit.InitRepository(root);
            File.WriteAllText(Path.Combine(root, "source.txt"), "before");
            TestGit.RunChecked(root, "add", ".");
            TestGit.RunChecked(root, "commit", "-qm", "source");
            var identity = TaskCreationIdentity.Capture(root);
            Binding = new("task", Guid.NewGuid(), root, DateTime.UtcNow, root, null, null, identity);
            var candidate = new ProjectCommandCandidate(new string('A', 64), ProjectCommandPurpose.Test, "Node tests", "package.json", "declared",
                "node", ["--test", "--test-reporter=junit", "--test-reporter-destination={reportPath}"], ".", TimeSpan.FromSeconds(30),
                ProjectCommandExpectedEvidence.JUnit, "project");
            Command = new(candidate, 1, TaskProjectCommandDefinition.From(candidate)) { Scope = "scope", DirectoryIdentity = identity };
            Job = new(Store, CheckoutPreparationIdentity.Key("profile", Binding, "."));
        }
        public void Dispose() => _folder.Dispose();
        public Task<CheckoutPreparationResult> Run(long version, bool useOnlyCommand = false) => Job.RunAsync(Binding, version, Compatibility, [Command],
            (choices, _) =>
            {
                Planned++;
                return Task.FromResult(new CheckoutPreparationPlan([choices.Single().Id], StartingRoute.Lane, ActualRoute.Lane)
                    { StartingRoute = StartingRoute, ActualRoute = ActualRoute });
            },
            async (cmd, id, ct) =>
            {
                Dispatched++;
                if (Crash) throw new IOException("Interrupted after the intent was committed.");
                var source = await CodingTestEvidenceSource.TryCaptureAsync(Binding.WorkingDirectory, ct);
                var now = DateTime.UtcNow;
                return Change(new("shell1", Binding.TaskId, cmd.Candidate.DisplayName, cmd.Definition.Executable, Binding.WorkingDirectory,
                    BackgroundShellStatus.Exited, 0, now, now, 0)
                {
                    Kind = BackgroundShellKind.ProjectCommand, ProjectInvocation = id,
                    TestEvidence = new(id, CodingTestReportKind.JUnit, CodingTestRunStatus.Passed, "Passed", now, now)
                    {
                        Source = source, SourceAfter = source, RawReportSha256 = new string('B',64),
                        Counts = new(1, 1, 1, 0, 0, 0), Command = new(cmd.Definition.Executable, cmd.Definition.Arguments, Binding.WorkingDirectory, "environment")
                    }
                });
            }, _ => Task.CompletedTask, (_,_,_) => { }, default, useOnlyCommand);
    }

    [GitFact]
    public async Task Single_reviewed_test_is_deterministic_before_first_model_dispatch()
    {
        using var f = new Checkout();
        var result = await f.Run(0, useOnlyCommand: true);
        Assert.Equal(0, f.Planned);
        Assert.Null(result.ActualLane);
        Assert.Null(result.ActualRoute);
        Assert.Equal(1, result.Evidence.Counts!.Executed);
    }

    [GitFact]
    public async Task Shared_job_parameters_replay_repair_and_compatible_rollback()
    {
        using var f = new Checkout();
        var first = await f.Run(0);
        Assert.Equal(ActualRoute, first.ActualRoute);
        Assert.Equal(StartingRoute, first.StartingRoute);
        var revision = Assert.Single(f.Store.Current!.Revisions, r => r.Steps.Count != 0);
        Assert.Equal("/checkout", Assert.Single(revision.Steps.Single().Bindings).SourcePointer);
        Assert.DoesNotContain(f.Binding.WorkingDirectory, JsonSerializer.Serialize(revision.Steps));
        File.AppendAllText(Path.Combine(f.Binding.WorkingDirectory, "source.txt"), "changed");
        var replay = await f.Run(f.Store.Current.Version);
        Assert.Equal(first.RevisionId, replay.RevisionId);
        Assert.Null(replay.ActualRoute);
        Assert.Null(replay.StartingRoute);
        Assert.NotEqual(replay.Evidence.Source, first.Evidence.Source);
        Assert.Equal(1, f.Planned);
        var reopened = await new CheckoutPreparation(f.Store, CheckoutPreparationIdentity.Key("profile", f.Binding, "."))
            .ReadAsync(f.Compatibility, default);
        var learned = Assert.Single(reopened.Revisions, r => r.Id == first.RevisionId);
        Assert.Equal(ActualRoute, learned.ActualRoute);
        Assert.Equal(StartingRoute, learned.StartingRoute);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Run(0));
        var old = f.Compatibility;
        f.Compatibility = "changed toolchain";
        var repaired = await f.Run(f.Store.Current.Version);
        Assert.False(repaired.Replayed);
        Assert.NotEqual(first.RevisionId, repaired.RevisionId);
        Assert.Equal(2, f.Planned);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Job.RollbackAsync(f.Store.Current.Version, first.RevisionId, f.Compatibility, default));
        f.Compatibility = old;
        await f.Job.RollbackAsync(f.Store.Current.Version, first.RevisionId, f.Compatibility, default);
        Assert.Equal(first.RevisionId, (await f.Run(f.Store.Current.Version)).RevisionId);
    }

    [GitFact]
    public async Task Ordinary_source_edit_while_waiting_for_final_commit_prevents_promotion()
    {
        using var f = new Checkout();
        f.Store.BeforeCommit = () => File.AppendAllText(Path.Combine(f.Binding.WorkingDirectory, "source.txt"), "edited");
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Run(0));
        Assert.Null(f.Store.Current?.ActiveRevisionId);
        Assert.True((await f.Job.ReadAsync(f.Compatibility, default)).NeedsInspection);
    }

    [GitFact]
    public async Task Failed_dispatched_command_with_an_effect_cannot_be_repeated_as_a_fresh_start()
    {
        using var f = new Checkout();
        f.Change = shell =>
        {
            File.AppendAllText(Path.Combine(f.Binding.WorkingDirectory, "partial.txt"), "ran");
            return shell with { ExitCode = 1, TestEvidence = null };
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Run(0));
        var state = await f.Job.ReadAsync(f.Compatibility, default);
        Assert.True(state.NeedsInspection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Run(state.Version));
        Assert.Equal("ran", File.ReadAllText(Path.Combine(f.Binding.WorkingDirectory, "partial.txt")));
    }

    [GitFact]
    public async Task Unknown_dispatch_survives_restart_and_cannot_be_inspected_from_a_dead_worker_or_repeated()
    {
        using var f = new Checkout { Crash = true };
        await Assert.ThrowsAsync<IOException>(() => f.Run(0));
        var state = await f.Job.ReadAsync(f.Compatibility, default);
        Assert.True(state.NeedsInspection);
        Assert.Null(state.InspectionId);
        Assert.Equal("Test (package.json)", state.PendingCommand?.Label);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Job.InspectAsync(f.Binding, state.Version, f.Compatibility, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Run(state.Version));
        Assert.Equal(1, f.Dispatched);
        Assert.Equal(1, f.Planned);
    }

    [GitFact]
    public async Task Interrupted_promotion_reconciles_only_the_exact_durable_host_report_and_same_fresh_source()
    {
        using var f = new Checkout();
        f.Store.RejectAcceptance = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Run(0));
        f.Store.RejectAcceptance = false;
        var version = f.Store.Current!.Version;
        Assert.True((await f.Job.ReadAsync(f.Compatibility, default)).NeedsInspection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Job.InspectAsync(f.Binding, version - 1, f.Compatibility, default));
        File.AppendAllText(Path.Combine(f.Binding.WorkingDirectory, "source.txt"), "after");
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Job.InspectAsync(f.Binding, version, f.Compatibility, default));
        File.WriteAllText(Path.Combine(f.Binding.WorkingDirectory, "source.txt"), "before");
        await f.Job.InspectAsync(f.Binding, version, f.Compatibility, default);
        Assert.False((await f.Job.ReadAsync(f.Compatibility, default)).NeedsInspection);
        Assert.Equal(1, f.Dispatched);
    }

    [Theory]
    [InlineData("old-run")]
    [InlineData("another-owner")]
    [InlineData("wrong-cwd")]
    [InlineData("zero-tests")]
    [InlineData("stale-source")]
    [InlineData("wrong-command")]
    public async Task Alternate_host_must_supply_exact_fresh_evidence(string invalid)
    {
        using var f = new Checkout();
        f.Change = original => invalid switch
        {
            "old-run" => original with { TestEvidence = original.TestEvidence! with { RunId = Guid.NewGuid() } },
            "another-owner" => original with { Owner = "other task" },
            "wrong-cwd" => original with { WorkingDirectory = Path.GetTempPath() },
            "zero-tests" => original with { TestEvidence = original.TestEvidence! with { Counts = new(0,0,0,0,0,0) } },
            "stale-source" => original with { TestEvidence = original.TestEvidence! with { SourceAfter = null } },
            _ => original with { TestEvidence = original.TestEvidence! with { Command = original.TestEvidence.Command! with { Executable = "another" } } }
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Run(0));
        Assert.Null(f.Store.Current?.ActiveRevisionId);
    }

    [Theory]
    [InlineData("dotnet", "restore")]
    [InlineData("dotnet", "test|--|--no-restore")]
    [InlineData("npm", "install")]
    [InlineData("python", "-m|pip|install")]
    [InlineData("node", "-e|some code")]
    public void Setup_rejects_explicit_install_shell_and_test_runner_restore_arguments(string executable, string argv)
    {
        var candidate = new ProjectCommandCandidate("id", ProjectCommandPurpose.Test, "Test", "project", "", executable, argv.Split('|'), ".",
            TimeSpan.FromSeconds(30), ProjectCommandExpectedEvidence.JUnit, "hash");
        Assert.False(CheckoutPreparation.Eligible(new(candidate, 1, TaskProjectCommandDefinition.From(candidate))));
    }
}
