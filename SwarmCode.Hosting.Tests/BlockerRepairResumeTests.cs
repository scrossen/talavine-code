using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.Hosting.Goals;
using SwarmCode.Hosting.Improvement;
using SwarmCode.Hosting.Scheduling;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Continual;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.SelfImprovement;

namespace SwarmCode.Hosting.Tests;

public sealed class BlockerRepairResumeTests : TempDirTest
{
    private static readonly CodingLane Lane = new("fixture", "Fixture", "fixture");
    private static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
        ?? Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? throw new InvalidOperationException("Test requires the configured SDK."), OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    private static async Task<(int Code, string Output)> Run(string cwd, string exe, params string[] args)
    {
        var info = new ProcessStartInfo(exe) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.Environment.Remove("MSBuildSDKsPath"); info.Environment.Remove("MSBuildExtensionsPath");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var p = Process.Start(info)!;
        var output = p.StandardOutput.ReadToEndAsync(); var error = p.StandardError.ReadToEndAsync();
        try
        {
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
            return (p.ExitCode, await output + await error);
        }
        finally
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await Task.WhenAll(output, error).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
    private static async Task Git(string root, params string[] args)
    { var result = await Run(root, "git", args); Assert.True(result.Code == 0, result.Output); }
    private static Task<(int Code, string Output)> VerifyFixture(string root) => Run(root, Dotnet, "run", "--project", "Fixture.csproj", "-v", "q");

    private async Task<string> Source()
    {
        var root = Path.Combine(Tmp, "source"); Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "SwarmCode.Hosting"));
        Directory.CreateDirectory(Path.Combine(root, "SwarmCore", "SwarmCore.Coding"));
        await File.WriteAllTextAsync(Path.Combine(root, "SwarmCode.Hosting", "SwarmCode.Hosting.csproj"), "<Project />");
        await File.WriteAllTextAsync(Path.Combine(root, "SwarmCore", "SwarmCore.Coding", "SwarmCore.Coding.csproj"), "<Project />");
        await File.WriteAllTextAsync(Path.Combine(root, ".gitignore"), "**/bin/\n**/obj/\n");
        await File.WriteAllTextAsync(Path.Combine(root, "Fixture.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>");
        await File.WriteAllTextAsync(Path.Combine(root, "Program.cs"), "if (Calculator.Add(2,3) != 5) return 7; System.Console.WriteLine(\"BLOCKER_REPAIR_PASS\"); return 0;");
        await File.WriteAllTextAsync(Path.Combine(root, "Calculator.cs"), "public static class Calculator { public static int Add(int a, int b) => a - b; }");
        await Git(root, "init", "-q", "-b", "main"); await Git(root, "config", "user.name", "Fixture"); await Git(root, "config", "user.email", "fixture@example.invalid");
        await Git(root, "config", "commit.gpgsign", "false");
        await Git(root, "add", "."); await Git(root, "commit", "-qm", "planted defect");
        return root;
    }

    private sealed class ParkOnly(ICodingGoalStore store) : ICodingGoalBlockerObserver
    {
        public async Task ObserveAsync(ContinualObjectiveSnapshot goal, CancellationToken ct = default)
        {
            if (goal.Status == ContinualObjectiveStatus.RetryScheduled && CodingBlockerPolicy.FromReceipts(goal, DateTimeOffset.UtcNow) is { Repairable: true } blocker)
                await store.TryParkForRepairAsync(goal.Id, goal.Version,
                    blocker with { GoalId = goal.Id, WorkIntentDigest = GoalRepairLink.Intent(goal, true) }, DateTimeOffset.UtcNow, ct);
        }
    }
    private sealed class Installed(string source, string installedFile) : ISelfImprovementInstalledFixVerifier
    {
        public string? PinnedHash;
        public async Task<string?> VerifyAsync(SelfImprovementItem item, CancellationToken ct = default)
        {
            if (PinnedHash is null || !File.Exists(installedFile) || item.Commit != await SelfImprovementGit.HeadAsync(source, ct)) return null;
            return Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(installedFile, ct))) == PinnedHash ? "Exact independently built fixture artifact installed." : null;
        }
    }
    private sealed class Acceptance(string source) : IContinualObjectiveAcceptanceService
    {
        public async Task<ContinualAcceptanceVerdict> EvaluateAsync(ContinualAcceptanceRequest request, CancellationToken ct = default)
            => (await VerifyFixture(source)).Code == 0 ? ContinualAcceptanceVerdict.Delivered : new(ContinualAcceptanceOutcome.Retry, "Fixture behavior still fails.");
    }
    private sealed class Script(IServiceProvider services, string source, string counter, bool repairing, bool pass = true) : ICodingTurnOrchestrator
    {
        public int Calls;
        public int FailFirstChecks;
        public IReadOnlyList<CodingLane> Lanes => [Lane];
        public CodingLane? ResolveLane(string? name) => Lane;
        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls); yield return new CodingLaneSelected("t", Lane, 1);
            if (repairing)
            {
                using var scope = services.CreateScope();
                var workspace = (await scope.ServiceProvider.GetRequiredService<ICodingWorkspaceResolver>().ResolveAsync(request.ConversationId, ct))!;
                var verifier = scope.ServiceProvider.GetRequiredService<ICodingAcceptanceVerifier>();
                var context = new CodingAcceptanceContext(request.ConversationId, workspace.FullRoot, request.UserMessage, "fixture", Lane) { Commands = workspace.AcceptanceChecks };
                Assert.Equal(CodingAcceptanceStatus.Failed, (await verifier.VerifyAsync(context, ct)).Status);
                Interlocked.Increment(ref FailFirstChecks);
                await File.WriteAllTextAsync(Path.Combine(workspace.FullRoot, "Calculator.cs"), "public static class Calculator { public static int Add(int a, int b) => " + (pass ? "a + b" : "a * b") + "; }", ct);
                yield return new ToolCallStarted("t", "repair", "code.edit_file", new() { ["path"] = "Calculator.cs" });
                yield return new ToolCallCompleted("t", "repair", "code.edit_file", "edited", false, TimeSpan.Zero) { SideEffect = ToolSideEffect.WritesLocal, LocalProcessCompleted = true };
                yield return new TurnCompleted("t", "Fixture repaired.", TimeSpan.Zero);
                yield return new CodingAcceptanceEvaluated("t", await verifier.VerifyAsync(context, ct));
                yield break;
            }
            if ((await VerifyFixture(source)).Code != 0)
            {
                // One real completed local effect before the blocker. Resume must retain it, not execute it again.
                await File.AppendAllTextAsync(counter, "once\n", ct);
                yield return new ToolCallStarted("t", "one-effect", "fixture.write", new()) { SideEffect = ToolSideEffect.WritesLocal };
                yield return new ToolCallCompleted("t", "one-effect", "fixture.write", "saved", false, TimeSpan.Zero) { SideEffect = ToolSideEffect.WritesLocal, LocalProcessCompleted = true };
                for (var i = 0; i < 3; i++)
                {
                    var id = "failure" + i;
                    yield return new ToolCallStarted("t", id, "contract.validate", new()) { SideEffect = ToolSideEffect.ReadOnly };
                    yield return new ToolCallCompleted("t", id, "contract.validate", i == 2 ? "tool recovery exhausted: validation contract" : "{\"success\":false,\"error\":\"invalid contract\",\"refused\":false}", true, TimeSpan.Zero) { SideEffect = ToolSideEffect.ReadOnly, WasDispatched = i < 2 };
                }
                yield return new TurnCompleted("t", "Blocked on the fixture contract.", TimeSpan.Zero);
            }
            else
            {
                yield return new ToolCallStarted("t", "fresh-proof", "fixture.verify", new()) { SideEffect = ToolSideEffect.ReadOnly };
                yield return new ToolCallCompleted("t", "fresh-proof", "fixture.verify", "BLOCKER_REPAIR_PASS: Calculator.Add(2,3)=5; completed action counter remains one.", false, TimeSpan.Zero) { SideEffect = ToolSideEffect.ReadOnly };
                yield return new TurnCompleted("t", "Fixture passes; saved action preserved.", TimeSpan.Zero);
            }
        }
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("supervisor")]
    [InlineData("pause")]
    [InlineData("failed-check")]
    public async Task Canonical_blocker_runs_existing_worker_verifies_real_code_and_resumes_exact_goal_after_restart(string mode)
    {
        var source = await Source(); var project = Path.Combine(Tmp, "project"); Directory.CreateDirectory(project);
        var counter = Path.Combine(project, "completed.txt"); var installedFile = Path.Combine(Tmp, "installed-fixture.dll");
        var installed = new Installed(source, installedFile);
        var options = new SelfImprovementOptions { RepositoryRoot = source, AutoApplyGoalRepairs = true, MergeVerifiedFixes = true,
            AllowNativeLanes = false, UserIdleAfter = TimeSpan.Zero, CycleTimeout = TimeSpan.FromMinutes(2),
            Checks = [new() { Name = "compile and verify fixture", FileName = Dotnet, Arguments = ["run", "--project", "Fixture.csproj", "-v", "q"], RequiredOutput = "BLOCKER_REPAIR_PASS", TimeoutSeconds = 60 }] };
        var backlog = new JsonFileSelfImprovementBacklog(Paths.SelfImprovementDirectory);
        var sessions = new WorkspaceSessionCatalog(Paths); var preferences = new AppPreferencesStore(Paths);
        var overrides = new SessionWorkspaceOverrides();
        Script? goalScript = null; Script? repairScript = null;
        var suppressInitialCapture = true;
        SwarmCodeHostOptions Configuration(string root, bool repair) => new()
        {
            RepositoryRoot = root, DataPaths = Paths, SelfImprovement = true,
            ConfigureServices = services =>
            {
                services.AddSingleton(sessions); services.AddSingleton(preferences); services.AddSingleton(overrides);
                if (mode == "supervisor" && !repair && suppressInitialCapture)
                {
                    services.AddSingleton<ICodingGoalBlockerObserver>(sp => new ParkOnly(sp.GetRequiredService<ICodingGoalStore>()));
                    services.AddSingleton(sp => new GoalSelfImprovementCoordinator(new(backlog, () => options), sp.GetRequiredService<ICodingGoalStore>(), installed, paused: () => suppressInitialCapture));
                }
                services.AddSingleton<ISelfImprovementBacklog>(backlog); services.AddSingleton<ISelfImprovementInstalledFixVerifier>(installed);
                services.AddSingleton(new SelfImprovementReporter(backlog, () => options));
                services.AddSingleton<ICodingTurnOrchestrator>(sp => repair ? repairScript = new Script(sp, source, counter, true, mode != "failed-check") : goalScript = new Script(sp, source, counter, false));
                services.AddSingleton(sp => new CodingGoalOrchestrator(sp.GetRequiredService<ICodingTurnOrchestrator>(), sp.GetRequiredService<ICodingGoalStore>(), new Acceptance(source),
                    policy: sp.GetRequiredService<ICodingGoalRequestPolicy>(), blockers: sp.GetRequiredService<ICodingGoalBlockerObserver>()));
            },
        };
        var session = await sessions.CreateAsync(project, "Original goal", "fixture");
        Guid goalId;
        await using (var first = await WorkspaceHost.CreateAsync(Configuration(project, false)))
        {
            var runner = (await first.Services.GetRequiredService<SwarmCode.Hosting.Agents.IConversationRunnerSource>().GetRunnerAsync(session.Id))!;
            var finished = NextFinish(runner);
            Assert.True(await runner.StartGoalAsync("Verify the fixture and preserve prior completed actions.", "fixture"));
            await finished.WaitAsync(TimeSpan.FromSeconds(45));
            goalId = runner.Goal!.Id;
            Assert.Equal(ContinualObjectiveStatus.Uncertain, runner.Goal.Status);
            Assert.Equal(1, goalScript!.Calls);
        }
        suppressInitialCapture = false;
        if (mode == "supervisor")
        {
            Assert.Empty(await backlog.ListAsync());
            var cold = new FileCodingGoalStore(Paths); var saved = (await cold.GetAsync(goalId))!;
            var scope = new Supervision.SupervisionStore(Paths);
            await scope.ControlAsync(0, SwarmCore.Coding.Supervision.SupervisionMode.Active,
                [new(goalId, saved.ConversationId, SwarmCore.Coding.Supervision.SupervisionPolicy.Intent(saved))]);
            var coldSupervisor = new SwarmCore.Coding.Supervision.GoalSupervisor(scope, cold, (_, _, _) => Task.FromResult(false),
                async token => { await new GoalSelfImprovementCoordinator(new(backlog, () => options), cold, installed).ObserveAsync(saved, token); });
            await coldSupervisor.TickAsync(); // real canonical capture after the original host is gone
        }
        var item = Assert.Single(await backlog.ListAsync());
        Assert.Equal(goalId, item.GoalRepair!.GoalId); Assert.NotNull(item.Blocker);
        Assert.DoesNotContain("invalid contract", item.Details); // raw bodies stay in the origin receipts
        var original = (await new FileCodingGoalStore(Paths).GetAsync(goalId))!;
        Assert.Single(await File.ReadAllLinesAsync(counter));
        Assert.Equal(1, original.AttemptCount);
        await using var workspaces = new ScheduledRunWorkspaces((_, _, _) => Task.FromResult<ConversationRunner?>(null), (root, ct) => WorkspaceHost.CreateAsync(Configuration(root, true), ct: ct));
        var cycle = new SwarmCodeSelfImprovementCycleHost(sessions, preferences, workspaces, overrides, Paths, () => options);
        await using (var worker = new SelfImprovementWorker(backlog, cycle, new SelfImprovementIdleGate(() => options), () => options))
        {
            var started = await worker.RunNowAsync(item.Id); Assert.True(started.Started, started.Message);
            await Until(() => !worker.IsRunning, 90);
        }
        item = (await backlog.GetAsync(item.Id))!;
        Assert.True(repairScript!.FailFirstChecks == 1, item.Note + "\n" + item.Evidence);
        if (mode == "failed-check")
        {
            Assert.Equal(SelfImprovementStage.Queued, item.Stage); Assert.Null(item.Commit);
            Assert.Contains("a - b", await File.ReadAllTextAsync(Path.Combine(source, "Calculator.cs")));
            Assert.Null(await new GoalSelfImprovementCoordinator(new(backlog, () => options), new FileCodingGoalStore(Paths), installed).ResumeAfterVerifiedFixAsync(goalId));
            return;
        }
        Assert.Equal(SelfImprovementStage.Merged, item.Stage); Assert.NotNull(item.Commit);
        Assert.Equal(0, (await VerifyFixture(source)).Code); // independent check of committed source
        var artifact = Path.Combine(source, "bin", "Debug", "net11.0", "Fixture.dll");
        Assert.True(File.Exists(artifact));
        var coordinator = new GoalSelfImprovementCoordinator(new(backlog, () => options), new FileCodingGoalStore(Paths), installed);
        Assert.Null(await coordinator.ResumeAfterVerifiedFixAsync(goalId)); // branch merge alone cannot resume
        File.Copy(artifact, installedFile); installed.PinnedHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(artifact)));
        var store = new FileCodingGoalStore(Paths);
        if (mode == "pause") Assert.True(await store.ControlAsync(goalId, original.Version, CodingGoalControl.Pause, DateTimeOffset.UtcNow));
        await using var restarted = await WorkspaceHost.CreateAsync(Configuration(project, false));
        var sourceRunners = restarted.Services.GetRequiredService<SwarmCode.Hosting.Agents.IConversationRunnerSource>();
        Assert.Null(sourceRunners.TryGetRunner(session.Id)); // no chat has been opened after restart
        var continued = false;
        if (mode == "supervisor")
        {
            var supervision = new Supervision.SupervisionStore(Paths);
            var binding = new SwarmCore.Coding.Supervision.SupervisedGoal(goalId, session.Id, SwarmCore.Coding.Supervision.SupervisionPolicy.Intent(original));
            await supervision.ControlAsync((await supervision.ReadAsync()).Generation, SwarmCore.Coding.Supervision.SupervisionMode.Active, [binding]);
            var supervisor = new SwarmCore.Coding.Supervision.GoalSupervisor(supervision, store,
                async (g, generation, token) => (await sourceRunners.GetRunnerAsync(g.ConversationId, token)) is { } runner
                    && (runner.IsGoalRunning || await runner.TryContinueUnderSupervisionAsync(g, generation, token)),
                async token => { continued = await restarted.Services.GetRequiredService<GoalSelfImprovementCoordinator>()
                    .ContinueInstalledAsync(goalId, sourceRunners.GetRunnerAsync, token); });
            await supervisor.TickAsync(); // independent checkpoint; no selected chat or worker event
        }
        else continued = await restarted.Services.GetRequiredService<GoalSelfImprovementCoordinator>().ContinueInstalledAsync(goalId, sourceRunners.GetRunnerAsync);
        if (mode == "pause")
        {
            Assert.False(continued); Assert.Null(sourceRunners.TryGetRunner(session.Id));
            Assert.Equal(ContinualObjectiveStatus.Paused, (await store.GetAsync(goalId))!.Status);
        }
        else
        {
            Assert.True(continued);
            await Until(() => sourceRunners.TryGetRunner(session.Id)?.Goal?.Status == ContinualObjectiveStatus.Completed, 20, () => JsonSerializer.Serialize(sourceRunners.TryGetRunner(session.Id)?.Goal));
            var after = (await store.GetAsync(goalId))!;
            Assert.Equal(goalId, after.Id); Assert.Equal(original.ObjectiveText, after.ObjectiveText);
            Assert.Equal(JsonSerializer.Serialize(original.Authority), JsonSerializer.Serialize(after.Authority));
            Assert.Equal(2, after.AttemptCount);
            Assert.Equal(1, goalScript!.Calls);
            Assert.Contains(after.Receipts, r => r.ToolCallId == "one-effect" && r.Result == "saved");
            Assert.False(await coordinator.ContinueInstalledAsync(goalId, sourceRunners.GetRunnerAsync));
        }
        Assert.Single(await File.ReadAllLinesAsync(counter));
        Assert.Single(await backlog.ListAsync());
    }
    private static Task<TurnResult> NextFinish(ConversationRunner runner)
    {
        var signal = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Finished(TurnResult r) { runner.TurnFinished -= Finished; signal.TrySetResult(r); }
        runner.TurnFinished += Finished; return signal.Task;
    }
    private static async Task Until(Func<bool> ready, int seconds, Func<string>? diagnostic = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(25);
        Assert.True(ready(), diagnostic?.Invoke() ?? "The blocker/repair/resume condition did not arrive.");
    }
}
