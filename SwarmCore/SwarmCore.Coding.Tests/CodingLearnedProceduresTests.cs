using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Context;
using SwarmCore.Coding.Procedures;

namespace SwarmCore.Coding.Tests;

public sealed class CodingLearnedProceduresTests
{
    private sealed class InMemoryProcedureStore : IAgentProcedureStore
    {
        private readonly ConcurrentDictionary<AgentProcedureKey, AgentProcedureHistory> _entries = new();
        private readonly object _gate = new();

        public Task<AgentProcedureHistory?> GetAsync(AgentProcedureKey key, CancellationToken ct = default)
        {
            _entries.TryGetValue(key, out var history);
            return Task.FromResult(history);
        }

        public Task<IReadOnlyList<AgentProcedureHistory>> ListAsync(string profileId, string agentId, CancellationToken ct = default)
        {
            var list = _entries.Values
                .Where(h => string.Equals(h.Key.ProfileId, profileId, StringComparison.Ordinal)
                            && string.Equals(h.Key.AgentId, agentId, StringComparison.Ordinal))
                .ToArray();
            return Task.FromResult<IReadOnlyList<AgentProcedureHistory>>(list);
        }

        public Task<bool> CompareExchangeAsync(
            AgentProcedureKey key,
            long expectedVersion,
            AgentProcedureHistory replacement,
            CancellationToken ct = default)
        {
            lock (_gate)
            {
                var currentVersion = _entries.TryGetValue(key, out var existing) ? existing.Version : 0;
                if (currentVersion != expectedVersion) return Task.FromResult(false);
                _entries[key] = replacement;
                return Task.FromResult(true);
            }
        }
    }

    private static string CreateTempWorkspace()
    {
        var dir = Path.Combine(Path.GetTempPath(), "talavine-proc-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "src", "App.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(dir, "Root.sln"), "");
        return dir;
    }

    [Fact]
    public async Task LearnReplayPreconditionRepairAndRollback_EndToEndCycle()
    {
        var workspace = CreateTempWorkspace();
        try
        {
            var store = new InMemoryProcedureStore();
            var service = new CodingLearnedProcedureService(store);
            var executed = new List<string>();

            CodingProcedureStepExecutor okExecutor = (step, workDir, _) =>
            {
                executed.Add($"{step.Command} @{Path.GetFileName(workDir)}");
                return Task.FromResult(new CodingProcedureStepOutcome(
                    step.Command,
                    step.WorkingDirectory,
                    ExitCode: 0,
                    TimedOut: false,
                    OutputSnippet: "Passed! - Failed: 0, Passed: 12",
                    Elapsed: TimeSpan.FromMilliseconds(42),
                    Passed: true));
            };

            // 1. Learn & verify parameterized procedure v1
            var defV1 = new CodingProcedureDefinition(
                Slug: "unit-tests",
                Name: "Unit tests",
                Description: "Runs targeted unit tests",
                Steps:
                [
                    new CodingProcedureStepSpec(
                        Command: "dotnet test src/App.csproj --filter {{suite}}",
                        RequiredOutputSubstring: "Passed!",
                        RequiredFiles: ["src/App.csproj"])
                ],
                DefaultParameters: new Dictionary<string, string> { ["suite"] = "Smoke" });

            var learned = await service.LearnAndVerifyAsync(workspace, defV1, null, okExecutor);
            Assert.True(learned.Passed);
            Assert.False(learned.IsReplay);
            Assert.Equal(1, learned.Version);
            Assert.NotNull(learned.RevisionId);
            Assert.Single(executed);
            Assert.Contains("--filter Smoke", executed[0]);

            // 2. Deterministic replay with runtime parameter override (0 LLM calls)
            var replayed = await service.ReplayAsync(
                workspace,
                "unit-tests",
                new Dictionary<string, string> { ["suite"] = "Billing" },
                okExecutor);
            Assert.True(replayed.Passed);
            Assert.True(replayed.IsReplay);
            Assert.False(replayed.NeedsRepair);
            Assert.Contains("0 LLM tokens", replayed.Summary);
            Assert.Equal(2, executed.Count);
            Assert.Contains("--filter Billing", executed[1]);

            // 3. Precondition change: remove required file -> replay fails cleanly with fresh RepairPrompt
            File.Delete(Path.Combine(workspace, "src", "App.csproj"));
            var failedPrecondition = await service.ReplayAsync(workspace, "unit-tests", null, okExecutor);
            Assert.False(failedPrecondition.Passed);
            Assert.True(failedPrecondition.NeedsRepair);
            Assert.Equal("precondition_failed", failedPrecondition.FailureReason);
            Assert.NotNull(failedPrecondition.RepairPrompt);
            Assert.Contains("src/App.csproj", failedPrecondition.RepairPrompt);
            Assert.Equal(2, executed.Count); // Executor must NOT have been invoked when precondition fails

            // 4. Repair into a new revision pointing at the relocated file
            File.WriteAllText(Path.Combine(workspace, "src", "AppV2.csproj"), "<Project />");
            var defV2 = defV1 with
            {
                Steps =
                [
                    new CodingProcedureStepSpec(
                        Command: "dotnet test src/AppV2.csproj --filter {{suite}}",
                        RequiredOutputSubstring: "Passed!",
                        RequiredFiles: ["src/AppV2.csproj"])
                ]
            };
            var repaired = await service.LearnAndVerifyAsync(workspace, defV2, null, okExecutor);
            Assert.True(repaired.Passed);
            Assert.NotEqual(learned.RevisionId, repaired.RevisionId);

            // Replay v2 passes
            var replayedV2 = await service.ReplayAsync(workspace, "unit-tests", null, okExecutor);
            Assert.True(replayedV2.Passed);
            Assert.Contains("AppV2.csproj", executed[^1]);

            // 5. Inspect version history and roll back to v1
            var list = await service.ListAsync(workspace);
            var summary = Assert.Single(list);
            Assert.Equal(2, summary.Revisions.Count);
            Assert.Equal(repaired.RevisionId, summary.ActiveRevisionId);

            var rolledBack = await service.RollbackAsync(workspace, "unit-tests", summary.Version, learned.RevisionId!.Value);
            Assert.True(rolledBack);

            var afterRollback = Assert.Single(await service.ListAsync(workspace));
            Assert.Equal(learned.RevisionId, afterRollback.ActiveRevisionId);

            // Re-create v1 file and confirm rolled-back v1 replays cleanly
            File.WriteAllText(Path.Combine(workspace, "src", "App.csproj"), "<Project />");
            var replayedV1Again = await service.ReplayAsync(workspace, "unit-tests", null, okExecutor);
            Assert.True(replayedV1Again.Passed);
            Assert.Contains("App.csproj", executed[^1]);
        }
        finally
        {
            try { Directory.Delete(workspace, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AtomicRelearn_PreservesParentLineageAndSingleVersionBump_AndProtectsActiveOnFailure()
    {
        var workspace = CreateTempWorkspace();
        try
        {
            var store = new InMemoryProcedureStore();
            var service = new CodingLearnedProcedureService(store);

            CodingProcedureStepExecutor passExec = (s, _, _) => Task.FromResult(
                new CodingProcedureStepOutcome(s.Command, s.WorkingDirectory, 0, false, "OK", TimeSpan.FromMilliseconds(5), true));
            CodingProcedureStepExecutor failExec = (s, _, _) => Task.FromResult(
                new CodingProcedureStepOutcome(s.Command, s.WorkingDirectory, 1, false, "boom", TimeSpan.FromMilliseconds(5), false, "boom"));

            var def = new CodingProcedureDefinition("build-app", "Build app", "Builds app",
                [new CodingProcedureStepSpec("dotnet build src/App.csproj")]);
            var v1 = await service.LearnAndVerifyAsync(workspace, def, null, passExec);
            Assert.True(v1.Passed);
            Assert.Equal(1, v1.Version);

            // Attempting to re-learn with a failing step must NOT destroy v1
            var failedV2 = await service.LearnAndVerifyAsync(workspace, def, null, failExec);
            Assert.False(failedV2.Passed);
            Assert.True(failedV2.NeedsRepair);

            var list = Assert.Single(await service.ListAsync(workspace));
            Assert.Equal(v1.RevisionId, list.ActiveRevisionId);
            Assert.Equal(1, list.Version);

            // Re-learning with a passing step atomically supersedes v1, bumps version by +1 (to v2), and records ParentRevisionId = v1.RevisionId
            var v2 = await service.LearnAndVerifyAsync(workspace, def with { Description = "Updated" }, null, passExec);
            Assert.True(v2.Passed);
            Assert.Equal(2, v2.Version);
            Assert.NotEqual(v1.RevisionId, v2.RevisionId);
            var updated = Assert.Single(await service.ListAsync(workspace));
            Assert.Equal(v2.RevisionId, updated.ActiveRevisionId);
            var v2Rev = Assert.Single(updated.Revisions, r => r.RevisionId == v2.RevisionId);
            Assert.Equal(v1.RevisionId, v2Rev.ParentRevisionId);
            Assert.Contains(updated.Revisions, r => r.RevisionId == v1.RevisionId && r.State == AgentProcedureRevisionState.Superseded);

            // Stale expectedVersion rejected cleanly on Learn, Replay, and Rollback
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.LearnAndVerifyAsync(workspace, def, null, passExec, expectedVersion: 1));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.ReplayAsync(workspace, "build-app", null, passExec, expectedVersion: 1));
            Assert.False(await service.RollbackAsync(workspace, "build-app", expectedVersion: 1, v1.RevisionId!.Value));
        }
        finally
        {
            try { Directory.Delete(workspace, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Replay_TimeoutCreatesUncertainOutcomeBarrier_AndPreFlightBlocksMissingStep2ParamBeforeStep0()
    {
        var workspace = CreateTempWorkspace();
        try
        {
            var store = new InMemoryProcedureStore();
            var service = new CodingLearnedProcedureService(store);
            var calls = 0;

            CodingProcedureStepExecutor okExec = (s, _, _) =>
            {
                calls++;
                return Task.FromResult(new CodingProcedureStepOutcome(s.Command, s.WorkingDirectory, 0, false, "OK", TimeSpan.FromMilliseconds(5), true));
            };

            var multiDef = new CodingProcedureDefinition(
                "two-step", "Two step", "Two steps",
                [
                    new CodingProcedureStepSpec("dotnet build src/App.csproj"),
                    new CodingProcedureStepSpec("dotnet test src/App.csproj --filter {{suite}}")
                ]);

            var learned = await service.LearnAndVerifyAsync(
                workspace, multiDef, new Dictionary<string, string> { ["suite"] = "Smoke" }, okExec);
            Assert.True(learned.Passed);
            Assert.Equal(2, calls);

            // Missing {{suite}} on step 2 must fail BEFORE running step 0!
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.ReplayAsync(workspace, "two-step", runtimeParameters: null, okExec));
            Assert.Equal(2, calls); // Step 0 was NOT invoked

            // Timed-out step during replay must record outcome_uncertain barrier and prevent silent re-replay
            CodingProcedureStepExecutor timeoutExec = (s, _, _) => Task.FromResult(
                new CodingProcedureStepOutcome(s.Command, s.WorkingDirectory, -2, TimedOut: true, "Timed out", TimeSpan.FromSeconds(5), false, "Timed out"));

            var timedOut = await service.ReplayAsync(
                workspace, "two-step", new Dictionary<string, string> { ["suite"] = "Smoke" }, timeoutExec);
            Assert.False(timedOut.Passed);
            Assert.Equal("outcome_uncertain", timedOut.FailureReason);

            // Subsequent replay sees no active revision (outcome_uncertain)
            var blocked = await service.ReplayAsync(
                workspace, "two-step", new Dictionary<string, string> { ["suite"] = "Smoke" }, okExec);
            Assert.False(blocked.Passed);
            Assert.Equal("outcome_uncertain", blocked.FailureReason);

            // While outcome_uncertain barrier is active: ListAsync flags HasUncertainOutcome,
            // RollbackAsync returns false, and LearnAndVerifyAsync fails fast WITHOUT executing step 0!
            var blockedSummary = Assert.Single(await service.ListAsync(workspace));
            Assert.True(blockedSummary.HasUncertainOutcome);
            Assert.False(await service.RollbackAsync(workspace, "two-step", blockedSummary.Version, learned.RevisionId!.Value));
            var callsBeforeBlockedLearn = calls;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.LearnAndVerifyAsync(workspace, multiDef, new Dictionary<string, string> { ["suite"] = "Smoke" }, okExec));
            Assert.Equal(callsBeforeBlockedLearn, calls);

            // Host resolves uncertainty after inspection -> both RollbackAsync and LearnAndVerifyAsync now succeed!
            Assert.True(await service.ResolveUncertaintyAsync(
                workspace, "two-step", blockedSummary.Version, "Inspected workspace; safe to continue."));
            var unlockedSummary = Assert.Single(await service.ListAsync(workspace));
            Assert.False(unlockedSummary.HasUncertainOutcome);
            Assert.True(await service.RollbackAsync(workspace, "two-step", unlockedSummary.Version, learned.RevisionId!.Value));
            var recovered = await service.ReplayAsync(
                workspace, "two-step", new Dictionary<string, string> { ["suite"] = "Smoke" }, okExec);
            Assert.True(recovered.Passed);
        }
        finally
        {
            try { Directory.Delete(workspace, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Preconditions_MissingWorkingDir_StartFailureDiagnostic_AndHostAuthorizerEnforced()
    {
        var workspace = CreateTempWorkspace();
        var subDir = Path.Combine(workspace, "sub");
        Directory.CreateDirectory(subDir);
        try
        {
            var store = new InMemoryProcedureStore();
            var service = new CodingLearnedProcedureService(store);

            CodingProcedureStepExecutor okExec = (s, _, _) => Task.FromResult(
                new CodingProcedureStepOutcome(s.Command, s.WorkingDirectory, 0, false, "OK", TimeSpan.FromMilliseconds(5), true));

            var def = new CodingProcedureDefinition("sub-build", "Sub build", "Builds sub",
                [new CodingProcedureStepSpec("dotnet build", WorkingDirectory: "sub")]);

            // Host authorizer denial blocks execution before invoking executor
            var execCount = 0;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                service.LearnAndVerifyAsync(workspace, def, null, (s, w, ct) => { execCount++; return okExec(s, w, ct); },
                    authorizeStepAsync: (_, _, _) => Task.FromResult<string?>("Denied by policy")));
            Assert.Equal(0, execCount);

            // Learn succeeds when authorized
            var learned = await service.LearnAndVerifyAsync(workspace, def, null, okExec);
            Assert.True(learned.Passed);

            // Delete working directory -> triggers precondition_failed cleanly
            Directory.Delete(subDir, recursive: true);
            var missingDir = await service.ReplayAsync(workspace, "sub-build", null, okExec);
            Assert.False(missingDir.Passed);
            Assert.Equal("precondition_failed", missingDir.FailureReason);
            Assert.Contains("Working directory missing", missingDir.Summary);

            // Process failed to start (exit -1, Passed: false) preserves root cause and never passes even if ExpectedExitCode == -1
            var startFailDef = new CodingProcedureDefinition("start-fail", "Start fail", "Tests start failure",
                [new CodingProcedureStepSpec("echo hi", ExpectedExitCode: -1)]);
            var startFail = await service.LearnAndVerifyAsync(workspace, startFailDef, null,
                (s, _, _) => Task.FromResult(new CodingProcedureStepOutcome(
                    s.Command, null, -1, false, "Could not start shell process: Win32", TimeSpan.Zero, Passed: false, FailureMessage: "Could not start shell process: Win32")));
            Assert.False(startFail.Passed);
            Assert.Contains("Could not start shell process: Win32", startFail.Summary);
        }
        finally
        {
            try { Directory.Delete(workspace, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SafetyPolicy_BlocksBypassesPostMaterializationSecretsInjectionAndPathEscape()
    {
        var workspace = CreateTempWorkspace();
        try
        {
            // Direct and obfuscated unsafe external actions blocked
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("git push origin main"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("git.exe push origin main"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("git -C sub push origin main"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("git --git-dir=.git reset --hard"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("npm.cmd publish --access public"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("dotnet.exe nuget push pkg.nupkg"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("curl -X POST https://api.example.com/deploy -d '{}'"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("curl -d'{}' https://api.example.com"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("iwr https://api.example.com -Method Post"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("iex $payload"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("pwsh -EncodedCommand AAAA"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("Remove-Item -Force -Recurse C:\\"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("rm -r -f /"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("# comment only"));

            // Credentials & CLI secret flags blocked
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("dotnet test -e API_KEY=" + "sk-" + "1234567890abcdef1234567890"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("mytool --api-key supersecret123456"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateCommand("mytool --password hunter2secret"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateParameter("token", "ghp_1234567890abcdefghijklmnopqrstuvwxyz"));

            // Post-materialization safety & split-secret bypass blocked
            Assert.Throws<InvalidDataException>(() =>
                CodingProcedureSafetyPolicy.MaterializeCommand("git {{act}} origin main", new Dictionary<string, string> { ["act"] = "push" }));
            Assert.Throws<InvalidDataException>(() =>
                CodingProcedureSafetyPolicy.MaterializeCommand("echo {{a}}{{b}}", new Dictionary<string, string> { ["a"] = "ghp_1234567890", ["b"] = "abcdefghijklmnopqrstuvwxyz" }));

            // Shell/whitespace/flag/comment injection in parameters blocked
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateParameter("suite", "Smoke; whoami"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateParameter("suite", "$(id)"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateParameter("suite", "Smoke\t-p:Evil=1"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateParameter("suite", "Smoke -p:Evil=1"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateParameter("suite", "-p:Evil=1"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateParameter("suite", "Smoke#comment"));
            Assert.NotNull(CodingProcedureSafetyPolicy.ValidateParameter("path", "../escape"));

            // Valid parameter tokens allowed
            Assert.Null(CodingProcedureSafetyPolicy.ValidateParameter("suite", "Smoke.Unit_1"));
            Assert.Null(CodingProcedureSafetyPolicy.ValidateParameter("target", "src/App.csproj"));
            Assert.Null(CodingProcedureSafetyPolicy.ValidateParameter("tfm", "net11.0-windows"));

            // Path escapes blocked, while legitimate double-dot filenames allowed
            Assert.Null(CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspace, "../outside.txt"));
            Assert.Null(CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspace, "/etc/passwd"));
            Assert.NotNull(CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspace, "src/App.csproj"));
            Assert.NotNull(CodingProcedureSafetyPolicy.TryResolveConfinedPath(workspace, "src/range..test.cs"));

            // Safe local build/test commands allowed
            Assert.Null(CodingProcedureSafetyPolicy.ValidateCommand("dotnet test src/App.csproj --filter Smoke"));
        }
        finally
        {
            try { Directory.Delete(workspace, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ExtractCandidateFromWorkingSet_FiltersFailedUnsafeMultiLineCommentAndTruncated_AndFindsWindowsAndRootFiles()
    {
        var workspace = CreateTempWorkspace();
        try
        {
            var ws = new CodingWorkingSetStore();
            // WorkingSetStore retains the 6 most recent commands per conversation.
            ws.RecordToolOutcome("conv-1", workspace, "shell.exec",
                new JsonObject { ["command"] = "dotnet build src\\App.csproj" }, "Build succeeded", isError: false);
            ws.RecordToolOutcome("conv-1", workspace, "shell.exec",
                new JsonObject { ["command"] = "# comment line\ndotnet test src/App.csproj" }, "Passed!", isError: false);
            ws.RecordToolOutcome("conv-1", workspace, "shell.exec",
                new JsonObject { ["command"] = "dotnet test src/App.csproj" }, "Failed", isError: true);
            ws.RecordToolOutcome("conv-1", workspace, "shell.exec",
                new JsonObject { ["command"] = "git -C . push origin main" }, "pushed", isError: false);
            ws.RecordToolOutcome("conv-1", workspace, "shell.exec",
                new JsonObject { ["command"] = "dotnet test src/App.csproj --filter " + new string('x', 420) }, "Passed!", isError: false);
            ws.RecordToolOutcome("conv-1", workspace, "shell.exec",
                new JsonObject { ["command"] = "dotnet build Root.sln --no-restore" }, "Passed!", isError: false);

            var candidate = CodingLearnedProcedureService.ExtractCandidateFromWorkingSet(ws, "conv-1", workspace, "Build and Test");
            Assert.NotNull(candidate);
            Assert.Equal("build-and-test", candidate!.Slug);
            Assert.Equal(2, candidate.Steps.Count);
            Assert.Equal("dotnet build src\\App.csproj", candidate.Steps[0].Command);
            Assert.Equal("dotnet build Root.sln --no-restore", candidate.Steps[1].Command);
            Assert.Contains("src/App.csproj", candidate.Steps[0].RequiredFiles!);
            Assert.Contains("Root.sln", candidate.Steps[1].RequiredFiles!);
        }
        finally
        {
            try { Directory.Delete(workspace, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SlashParser_ParsesWhitespaceCommands_AndRejectsShortSlugsAndInjection()
    {
        Assert.True(CodingProcedureSlashParser.TryParse("", out var listCmd, out _));
        Assert.Equal(CodingProcedureSlashAction.List, listCmd!.Action);

        Assert.True(CodingProcedureSlashParser.TryParse("save\tContext Tests", out var saveCmd, out _));
        Assert.Equal(CodingProcedureSlashAction.Save, saveCmd!.Action);
        Assert.Equal("Context Tests", saveCmd.Target);

        Assert.True(CodingProcedureSlashParser.TryParse("run\tcontext-tests\tsuite=Smoke", out var runCmd, out _));
        Assert.Equal(CodingProcedureSlashAction.Run, runCmd!.Action);
        Assert.Equal("context-tests", runCmd.Target);
        Assert.Equal("Smoke", runCmd.Parameters["suite"]);

        var revId = Guid.NewGuid();
        Assert.True(CodingProcedureSlashParser.TryParse($"rollback context-tests {revId}", out var rbCmd, out _));
        Assert.Equal(CodingProcedureSlashAction.Rollback, rbCmd!.Action);
        Assert.Equal(revId, rbCmd.TargetRevisionId);

        Assert.True(CodingProcedureSlashParser.TryParse("unlock context-tests", out var unlockCmd, out _));
        Assert.Equal(CodingProcedureSlashAction.Unlock, unlockCmd!.Action);
        Assert.Equal("context-tests", unlockCmd.Target);

        // Short/symbol slugs rejected
        Assert.False(CodingProcedureSlashParser.TryParse("save !", out _, out _));
        Assert.False(CodingProcedureSlashParser.TryParse("run a", out _, out _));

        // Injection in parameter rejected
        Assert.False(CodingProcedureSlashParser.TryParse("run context-tests suite=Smoke;rm", out _, out var err));
        Assert.NotNull(err);
        Assert.False(CodingProcedureSlashParser.TryParse("run context-tests suite=-p:Evil=1", out _, out _));
    }
}
