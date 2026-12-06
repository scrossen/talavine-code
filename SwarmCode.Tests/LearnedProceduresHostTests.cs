using SwarmCode.Hosting;
using SwarmCode.Hosting.Procedures;
using SwarmCode.Hosting.Projects;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Procedures;

namespace SwarmCode.Tests;

public sealed class LearnedProceduresHostTests
{
    [Fact]
    public async Task FileAppProcedureStoreAndHostExecutor_PersistVerifyReplayRollbackExitCodesAndTailBuffer()
    {
        var root = Path.Combine(Path.GetTempPath(), "talavine-proc-host-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(root, "repo");
        var storeDir = Path.Combine(root, "app-procedures");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(storeDir);

        try
        {
            var markerFile = Path.Combine(workspace, "hello.txt");
            await File.WriteAllTextAsync(markerFile, "ok");

            var dataPaths = new SwarmCodeDataPaths(storeDir);
            var store = new FileAppProcedureStore(dataPaths);
            var service = new CodingLearnedProcedureService(store);

            // 1. Learn v1 with real subprocess execution
            var defV1 = new CodingProcedureDefinition(
                Slug: "echo-check",
                Name: "Echo check",
                Description: "Verifies workspace-confined subprocess execution and disk persistence.",
                Steps:
                [
                    new CodingProcedureStepSpec(
                        Command: "echo procedure-{{tag}}",
                        RequiredOutputSubstring: "procedure-",
                        RequiredFiles: ["hello.txt"],
                        TimeoutSeconds: 30)
                ],
                DefaultParameters: new Dictionary<string, string> { ["tag"] = "alpha" });

            var learnedV1 = await service.LearnAndVerifyAsync(
                workspace, defV1, null, CodingProcedureHostExecutor.ExecuteAsync);
            Assert.True(learnedV1.Passed, learnedV1.Summary);
            Assert.Contains("procedure-alpha", learnedV1.Outcomes[0].OutputSnippet);

            // 2. Re-open store from disk in a fresh instance and replay with override
            var reloadedService = new CodingLearnedProcedureService(new FileAppProcedureStore(dataPaths));
            var replayed = await reloadedService.ReplayAsync(
                workspace,
                "echo-check",
                new Dictionary<string, string> { ["tag"] = "beta" },
                CodingProcedureHostExecutor.ExecuteAsync);
            Assert.True(replayed.Passed, replayed.Summary);
            Assert.True(replayed.IsReplay);
            Assert.Contains("procedure-beta", replayed.Outcomes[0].OutputSnippet);

            // 3. Re-learn v2 atomically and roll back to v1 on disk
            var defV2 = defV1 with
            {
                Steps = [new CodingProcedureStepSpec("echo v2-{{tag}}", RequiredOutputSubstring: "v2-", RequiredFiles: ["hello.txt"], TimeoutSeconds: 30)]
            };
            var learnedV2 = await reloadedService.LearnAndVerifyAsync(
                workspace, defV2, null, CodingProcedureHostExecutor.ExecuteAsync);
            Assert.True(learnedV2.Passed, learnedV2.Summary);
            Assert.Equal(2, learnedV2.Version);

            var rolledBack = await reloadedService.RollbackAsync(
                workspace, "echo-check", expectedVersion: 2, targetRevisionId: learnedV1.RevisionId!.Value);
            Assert.True(rolledBack);

            var replayedV1 = await reloadedService.ReplayAsync(
                workspace, "echo-check", new Dictionary<string, string> { ["tag"] = "gamma" }, CodingProcedureHostExecutor.ExecuteAsync);
            Assert.True(replayedV1.Passed, replayedV1.Summary);
            Assert.Contains("procedure-gamma", replayedV1.Outcomes[0].OutputSnippet);

            // 4. Exact non-zero exit code propagation on Windows (pwsh must NOT collapse exit 7 to exit 1)
            //    and nonexistent commands / trailing comments must NOT silently exit 0.
            var exitStep = new CodingProcedureStepSpec(
                Command: "exit 7 # trailing comment",
                ExpectedExitCode: 7,
                TimeoutSeconds: 20);
            var exitOutcome = await CodingProcedureHostExecutor.ExecuteAsync(exitStep, workspace);
            Assert.Equal(7, exitOutcome.ExitCode);
            Assert.True(exitOutcome.Passed);

            var missingCmdStep = new CodingProcedureStepSpec(
                Command: "NonExistentCmdXYZ_TalavineTest_999",
                ExpectedExitCode: 0,
                TimeoutSeconds: 20);
            var missingCmdOutcome = await CodingProcedureHostExecutor.ExecuteAsync(missingCmdStep, workspace);
            Assert.False(missingCmdOutcome.Passed);
            Assert.NotEqual(0, missingCmdOutcome.ExitCode);

            // 5. Rolling tail buffer preserves end-of-stream output even after >20 KB of stdout
            var noisyCmd = OperatingSystem.IsWindows()
                ? "1..400 | ForEach-Object { Write-Output ('padding-line-' + $_ + '-' + ('x' * 60)) }; Write-Output 'FINAL-TAIL-MARKER-OK'"
                : "i=0; while [ $i -lt 400 ]; do echo padding-line-$i-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx; i=$((i+1)); done; echo FINAL-TAIL-MARKER-OK";
            var tailStep = new CodingProcedureStepSpec(
                Command: noisyCmd,
                RequiredOutputSubstring: "FINAL-TAIL-MARKER-OK",
                TimeoutSeconds: 30);
            var tailOutcome = await CodingProcedureHostExecutor.ExecuteAsync(tailStep, workspace);
            Assert.True(tailOutcome.Passed, tailOutcome.OutputSnippet);
            Assert.Contains("FINAL-TAIL-MARKER-OK", tailOutcome.OutputSnippet);

            // 6. Corrupt unrelated JSON file in app-procedures/ does NOT break ListAsync,
            //    and failed CAS on a missing key does NOT create a stray file on disk.
            var procDir = Path.Combine(storeDir, "app-procedures");
            await File.WriteAllTextAsync(Path.Combine(procDir, "corrupt-unrelated.json"), "{ invalid json");
            var listed = await reloadedService.ListAsync(workspace);
            Assert.Single(listed);

            var beforeCount = Directory.GetFiles(procDir, "*.json").Length;
            var missingKey = new AgentProcedureKey("missing-profile", "missing-agent", "missing-task");
            var casFailed = await store.CompareExchangeAsync(
                missingKey,
                expectedVersion: 5,
                new AgentProcedureHistory(missingKey, 6, null, []));
            Assert.False(casFailed);
            Assert.Equal(beforeCount, Directory.GetFiles(procDir, "*.json").Length);

            // 7. Deleted precondition file fails cleanly with precondition_failed
            File.Delete(markerFile);
            var failed = await reloadedService.ReplayAsync(
                workspace, "echo-check", null, CodingProcedureHostExecutor.ExecuteAsync);
            Assert.False(failed.Passed);
            Assert.True(failed.NeedsRepair);
            Assert.Equal("precondition_failed", failed.FailureReason);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
