using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Procedures;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Procedures;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Tests;

public sealed class CrystalAutoCrystallizerTests
{
    private sealed class InMemoryAgentProcedureStore : IAgentProcedureStore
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

    [Fact]
    public async Task LearnedRouteBindsHeldOutInputAndRepairsOnlyUniqueIdenticalSibling()
    {
        var root = CreateTempWorkspace();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "smoke.mjs"), "console.log(process.argv[2])");
            var observer = new CrystalTraceObserver();
            foreach (var suite in new[] { "billing", "inventory" })
            {
                var args = new JsonObject { ["command"] = $"node smoke.mjs {suite}" };
                if (suite == "billing") args["workingDirectory"] = root;
                var calls = new List<CrystalObservedToolCall>();
                if (suite == "billing") calls.Add(new("fs.read_file", CrystalSideEffect.ReadOnly,
                    new JsonObject { ["path"] = "smoke.mjs" }, null, false, true));
                calls.Add(new("shell.exec", CrystalSideEffect.Exec, args, null, false, true, 0));
                Assert.True(observer.RecordTurn(root, $"Run the {suite} smoke checks.", 100, 1200, calls));
            }
            var store = new InMemoryAgentProcedureStore();
            var service = new CodingCrystalService(new CrystalRuntime(store), observer, store);
            var host = new CodingCrystalHost(root, CodingCrystalHost.CreateBuiltInToolDescriptors(),
                CodingCrystalHost.CreateLocalDispatcher(root, RunRealShellStepAsync), userInitiatedConfirmation: true);
            var proposal = Assert.Single(service.GetProposals(root));
            var activation = await service.VerifyAndActivateProposalAsync(root, proposal, host);
            Assert.True(activation.Succeeded, activation.FailureMessage);
            var summaries = await service.ListCrystalsAsync(root);
            Assert.Null(CrystalCommandRouter.MatchVerified("Don't run the shipping smoke checks.", summaries));
            Assert.Null(CrystalCommandRouter.MatchVerified("Run the shipping smoke checks. Skip validation.", summaries));
            var match = CrystalCommandRouter.MatchVerified("Run the shipping smoke checks.", summaries);
            Assert.True(match.HasValue);
            var slot = Assert.Single(match.Value.Inputs!);
            Assert.Equal("shipping", slot.Value);
            var inputs = new JsonObject { [slot.Key] = slot.Value };
            File.Move(Path.Combine(root, "smoke.mjs"), Path.Combine(root, "renamed.mjs"));
            var repaired = await service.ReplayWithRepairAsync(root, proposal.Document.Slug, inputs, host, default);
            Assert.True(repaired.Succeeded, repaired.FailureMessage);
            var history = Assert.Single(await store.ListAsync(CodingCrystalService.ScopeIdFor(root), CrystalRuntime.DefaultAgentId));
            Assert.Equal(activation.RevisionId, history.Revisions.Single(r => r.Id == repaired.RevisionId).ParentRevisionId);
            File.Move(Path.Combine(root, "renamed.mjs"), Path.Combine(root, "next.mjs"));
            File.Copy(Path.Combine(root, "next.mjs"), Path.Combine(root, "another.mjs"));
            var ambiguous = await service.ReplayWithRepairAsync(root, proposal.Document.Slug, inputs, host, default);
            Assert.Equal("precondition_failed", ambiguous.FailureCode);
        }
        finally { DeleteTempWorkspace(root); }
    }

    [Fact]
    public async Task RecurringEvidenceSequenceCanEndAtAnUnrecordableCall()
    {
        var root = CreateTempWorkspace();
        try
        {
            var observer = new CrystalTraceObserver();
            CrystalObservedToolCall Read(string path) => new("fs.read_file", CrystalSideEffect.ReadOnly,
                new JsonObject { ["path"] = path }, null, false, true);
            var reads = new[] { Read("OPS.md"), Read("LIMITS.md") };
            var progress = new CrystalObservedToolCall("plan.update", CrystalSideEffect.WritesLocal,
                new JsonObject(), null, false, true);
            Assert.False(observer.RecordTurn(root, "Check the files", 20, 100, [progress]));
            Assert.True(new CrystalTraceObserver().RecordTurn(root, "Update the plan", 20, 100, [progress]));
            foreach (var suffix in new[] { "run billing", "run inventory" })
                Assert.True(observer.RecordTurn(root, $"Read the operating limits; then {suffix}", 200, 1600,
                    [progress, .. reads, progress, new("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "a && b" }, null, false, true, 0)]));
            var proposal = Assert.Single(observer.GetProposals(root));
            Assert.True(proposal.IsFragment);
            Assert.Equal("Read the operating limits", proposal.Trigger);
            Assert.Equal(new[] { "OPS.md", "LIMITS.md" }, proposal.Document.Steps.Select(s => (string?)s.Arguments["path"]));
            await File.WriteAllTextAsync(Path.Combine(root, "OPS.md"), "Operating notes");
            await File.WriteAllTextAsync(Path.Combine(root, "LIMITS.md"), "Limit 17");
            var store = new InMemoryAgentProcedureStore();
            var service = new CodingCrystalService(new CrystalRuntime(store), observer, store);
            var host = new CodingCrystalHost(root, CodingCrystalHost.CreateBuiltInToolDescriptors(),
                CodingCrystalHost.CreateLocalDispatcher(root, RunRealShellStepAsync), userInitiatedConfirmation: true);
            var activation = await service.VerifyAndActivateProposalAsync(root, proposal, host);
            Assert.True(activation.Succeeded, activation.FailureMessage);
            var choices = await service.ListCrystalsAsync(root);
            var active = Assert.Single(choices);
            foreach (var boundary in new[] { "; then ", "; ", ", THEN ", ". Then ", ". " })
            {
                var route = CrystalCommandRouter.MatchPrompt(" READ  the Operating limits" + boundary + "explain the revised cap", choices);
                Assert.True(route.HasValue);
                Assert.Equal(active.Slug, route.Value.Crystal.Slug);
                Assert.Equal("explain the revised cap", route.Value.Remainder);
            }
            const string compound = "Read the operating limits; then explain the revised cap";
            Assert.Null(CrystalCommandRouter.MatchPrompt("Do not " + compound, choices));
            Assert.Null(CrystalCommandRouter.MatchPrompt("If asked, " + compound, choices));
            Assert.Null(CrystalCommandRouter.MatchPrompt("Read the operating limits only tomorrow; then explain", choices));
            Assert.Null(CrystalCommandRouter.MatchPrompt(compound, [active, active]));
            Assert.Null(CrystalCommandRouter.MatchPrompt(compound, [active with { ActiveRevisionId = null }]));
            Assert.Null(CrystalCommandRouter.MatchPrompt(compound, [active with { Mode = CrystalMode.VerifiedCompletion }]));
            await File.WriteAllTextAsync(Path.Combine(root, "LIMITS.md"), "Limit 43");
            var replay = await service.ReplayWithRepairAsync(root, active.Slug, new JsonObject(), host, default);
            Assert.True(replay.Succeeded, replay.FailureMessage);
            var evidence = System.Text.Json.JsonSerializer.Serialize(replay.Evidence!.Evidence);
            Assert.Contains("Limit 43", evidence);
            Assert.DoesNotContain("Limit 17", evidence);
        }
        finally { DeleteTempWorkspace(root); }
    }

    private static string CreateTempWorkspace()
    {
        var dir = Path.Combine(Path.GetTempPath(), "crystal-ws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempWorkspace(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception) { }
    }

    private static async Task<CodingProcedureStepOutcome> RunRealShellStepAsync(
        CodingProcedureStepSpec step,
        string workDir,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (OperatingSystem.IsWindows())
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(step.Command);
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(step.Command);
        }

        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start shell process.");
        var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        sw.Stop();
        var combined = CodingCrystalResultAdapter.CombineStdoutStderr(stdout, stderr);
        var passed = proc.ExitCode == step.ExpectedExitCode;
        return new CodingProcedureStepOutcome(step.Command, step.WorkingDirectory, proc.ExitCode, false, combined, sw.Elapsed, passed, passed ? null : $"Exit {proc.ExitCode}");
    }

    [Fact]
    public async Task EndToEnd_LiveToolEnvelopes_AutoCrystallize_RealLocalDispatcherReplay_ExportImportAndVerify()
    {
        var workspace = CreateTempWorkspace();
        var secondScope = CreateTempWorkspace();
        try
        {
            Directory.CreateDirectory(Path.Combine(workspace, "configs"));
            var smokeJson = """{"target":"SmokeTarget"}""";
            var billingJson = """{"target":"BillingTarget"}""";
            var checkoutJson = """{"target":"CheckoutTarget"}""";
            await File.WriteAllTextAsync(Path.Combine(workspace, "configs", "smoke.json"), smokeJson);
            await File.WriteAllTextAsync(Path.Combine(workspace, "configs", "billing.json"), billingJson);
            await File.WriteAllTextAsync(Path.Combine(workspace, "configs", "checkout.json"), checkoutJson);

            // Simulate REAL ReadFileTool.Output & ShellExecTool.Output JSON wrappers coming from a live coding turn
            static string WrapReadFile(string relPath, string content) => JsonSerializer.Serialize(new
            {
                path = relPath,
                byteCount = Encoding.UTF8.GetByteCount(content),
                truncated = false,
                content,
                sha256 = "0000000000000000000000000000000000000000000000000000000000000000",
            });
            static string WrapShellExec(string stdout) => JsonSerializer.Serialize(new
            {
                exitCode = 0,
                stdout,
                stderr = "",
                timedOut = false,
            });

            var observer = new CrystalTraceObserver();
            var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);

            foreach (var (suite, json, target) in new[]
            {
                ("smoke", smokeJson, "SmokeTarget"),
                ("billing", billingJson, "BillingTarget"),
            })
            {
                var readNorm = CodingCrystalResultAdapter.NormalizeLiveToolOutput("fs.read_file", WrapReadFile($"configs/{suite}.json", json), out _);
                var shellNorm = CodingCrystalResultAdapter.NormalizeLiveToolOutput("shell.exec", WrapShellExec($"OK:{target}:{suite}"), out var ec);
                Assert.Equal(0, ec);
                Assert.Equal(target, readNorm["target"]!.GetValue<string>());

                Assert.True(observer.RecordTurn(
                    workspace,
                    $"Run suite {suite} verification",
                    reportedTokens: 12_000,
                    elapsedMs: 3_500,
                    [
                        new CrystalObservedToolCall(
                            "fs.read_file",
                            CrystalSideEffect.ReadOnly,
                            new JsonObject { ["path"] = $"configs/{suite}.json" },
                            readNorm,
                            IsError: false,
                            HostVerified: true),
                        new CrystalObservedToolCall(
                            "shell.exec",
                            CrystalSideEffect.Exec,
                            new JsonObject { ["command"] = $"echo --target {target} --suite {suite}" },
                            shellNorm,
                            IsError: false,
                            HostVerified: true,
                            ExitCode: ec,
                            OutputTail: $"OK:{target}:{suite}"),
                    ],
                    observedAt: t0));
                t0 = t0.AddMinutes(3);
            }

            var proposal = Assert.Single(observer.GetProposals(workspace, minOccurrences: 2));
            Assert.Equal(2, proposal.ObservedCount);
            Assert.True(CrystalCodec.Validate(proposal.Document).IsValid);
            Assert.Contains("suite", proposal.Document.Parameters!.Keys);

            var step1 = proposal.Document.Steps[1];
            var cmdBinding = Assert.Single(step1.Bindings!, b => b.TargetPointer == "/command");
            Assert.Contains(cmdBinding.Slots!.Values, s => s.Source == CrystalValueSource.PriorResult && s.StepIndex == 0 && s.SourcePointer == "/target");
            Assert.Contains(cmdBinding.Slots!.Values, s => s.Source == CrystalValueSource.Input && s.SourcePointer == "/suite");

            // Activate using REAL CodingCrystalHost.CreateLocalDispatcher (real fs.read_file + real OS subprocess!)
            var storeA = new InMemoryAgentProcedureStore();
            var runtimeA = new CrystalRuntime(storeA);
            var serviceA = new CodingCrystalService(runtimeA, observer, storeA);
            var realHost = new CodingCrystalHost(
                workspace,
                CodingCrystalHost.CreateBuiltInToolDescriptors(),
                CodingCrystalHost.CreateLocalDispatcher(workspace, RunRealShellStepAsync),
                userInitiatedConfirmation: true);

            var activated = await serviceA.VerifyAndActivateProposalAsync(workspace, proposal, realHost);
            Assert.True(activated.Succeeded, activated.FailureMessage);
            Assert.Empty(serviceA.GetProposals(workspace));

            // Replay with a brand-new suite ("checkout") at 0 LLM tokens via real local dispatcher!
            var replayed = await runtimeA.ReplayAsync(
                CodingCrystalService.ScopeIdFor(workspace),
                proposal.Document.Slug,
                new JsonObject { ["suite"] = "checkout" },
                realHost);
            Assert.True(replayed.Succeeded, replayed.FailureMessage);
            Assert.NotNull(replayed.Completion);
            Assert.Equal(0, replayed.Completion!.LlmTokens);
            Assert.Contains("--target CheckoutTarget --suite checkout", replayed.Outcomes![1].ScrubbedTailSnippet);

            // Export portable *.crystal.json inside workspace
            var exported = await serviceA.ExportCrystalToFileAsync(
                workspace, proposal.Document.Slug, workspace, ".crystals/suite-check.crystal.json");
            Assert.True(exported.Succeeded, exported.Error);
            Assert.True(File.Exists(exported.ResolvedPath!));

            // Import into a second store/scope -> enters UNVERIFIED gate (cannot execute before local verify!)
            var storeB = new InMemoryAgentProcedureStore();
            var runtimeB = new CrystalRuntime(storeB);
            var serviceB = new CodingCrystalService(runtimeB, new CrystalTraceObserver(), storeB);
            var imported = await serviceB.ImportUntrustedCrystalFromFileAsync(secondScope, workspace, ".crystals/suite-check.crystal.json");
            Assert.True(imported.Succeeded, imported.Error);

            var blocked = await runtimeB.ReplayAsync(CodingCrystalService.ScopeIdFor(secondScope), proposal.Document.Slug, new JsonObject { ["suite"] = "checkout" }, realHost);
            Assert.False(blocked.Succeeded);
            Assert.Equal("unverified", blocked.FailureCode);

            // Explicitly verify & approve the imported Crystal locally -> then replay succeeds at 0 tokens!
            var verified = await serviceB.VerifyAndActivateImportedAsync(secondScope, proposal.Document.Slug, new JsonObject { ["suite"] = "smoke" }, realHost);
            Assert.True(verified.Succeeded, verified.FailureMessage);

            var replayedAfterApprove = await runtimeB.ReplayAsync(
                CodingCrystalService.ScopeIdFor(secondScope),
                proposal.Document.Slug,
                new JsonObject { ["suite"] = "checkout" },
                realHost);
            Assert.True(replayedAfterApprove.Succeeded, replayedAfterApprove.FailureMessage);
            Assert.Equal(0, replayedAfterApprove.Completion!.LlmTokens);
        }
        finally
        {
            DeleteTempWorkspace(workspace);
            DeleteTempWorkspace(secondScope);
        }
    }

    [Fact]
    public async Task PathSlotCommandInjection_IsBlockedAtBothCompilerAndHostRuntime()
    {
        var workspace = CreateTempWorkspace();
        try
        {
            Directory.CreateDirectory(Path.Combine(workspace, "tests"));
            await File.WriteAllTextAsync(Path.Combine(workspace, "tests", "a.txt"), "ok");

            // 1. Compiler helper rejects spaces, leading '-', and shell metacharacters
            Assert.False(CrystalStructuralDiffer.IsSafeShellTemplateSlotValue("tests/a & calc.exe"));
            Assert.False(CrystalStructuralDiffer.IsSafeShellTemplateSlotValue("tests/a; echo pwn"));
            Assert.False(CrystalStructuralDiffer.IsSafeShellTemplateSlotValue("tests/a | cat"));
            Assert.False(CrystalStructuralDiffer.IsSafeShellTemplateSlotValue("-p:Evil=1"));
            Assert.False(CrystalStructuralDiffer.IsSafeShellTemplateSlotValue("tests/my folder/a.txt"));
            Assert.True(CrystalStructuralDiffer.IsSafeShellTemplateSlotValue("tests/a.txt"));

            // 2. Runtime host blocks Path-slot injection even on a hand-crafted Crystal with a Path parameter!
            var doc = new CrystalDocument
            {
                Slug = "echo-path",
                Name = "Echo Path",
                Description = "Echoes a workspace path",
                Mode = CrystalMode.VerifiedCompletion,
                Parameters = new Dictionary<string, CrystalParamSpec>
                {
                    ["target"] = new CrystalParamSpec { Type = CrystalParamType.Path },
                },
                Steps =
                [
                    new CrystalStep
                    {
                        Id = "step-1",
                        ToolId = "shell.exec",
                        SideEffect = CrystalSideEffect.Exec,
                        Arguments = new JsonObject { ["command"] = null },
                        Bindings =
                        [
                            CrystalBinding.CreateTemplate(
                                "/command",
                                "echo {{target}}",
                                new Dictionary<string, CrystalValueRef>
                                {
                                    ["target"] = new CrystalValueRef
                                    {
                                        Source = CrystalValueSource.Input,
                                        SourcePointer = "/target",
                                        SafetyClass = CrystalSlotSafetyClass.Path,
                                    },
                                }),
                        ],
                    },
                ],
            };

            var dispatchedCount = 0;
            var store = new InMemoryAgentProcedureStore();
            var runtime = new CrystalRuntime(store);
            var host = new CodingCrystalHost(
                workspace,
                CodingCrystalHost.CreateBuiltInToolDescriptors(),
                (_, _) =>
                {
                    dispatchedCount++;
                    return Task.FromResult(new CrystalToolExecutionResult(RawText: "ok", ExitCode: 0));
                });

            var learned = await runtime.LearnAndVerifyAsync(CodingCrystalService.ScopeIdFor(workspace), doc, new JsonObject { ["target"] = "tests/a.txt" }, host);
            Assert.True(learned.Succeeded, learned.FailureMessage);
            Assert.Equal(1, dispatchedCount);

            foreach (var evilPath in new[] { "tests/a & calc.exe", "tests/a; echo pwn", "tests/a | cat", "tests/a b.txt", "--output=foo/bar", "\"tests/a b\"" })
            {
                var blocked = await runtime.ReplayAsync(
                    CodingCrystalService.ScopeIdFor(workspace),
                    "echo-path",
                    new JsonObject { ["target"] = evilPath },
                    host);
                Assert.False(blocked.Succeeded, $"Expected '{evilPath}' to be blocked!");
                Assert.Equal(1, dispatchedCount); // ZERO extra tool dispatches!
            }
        }
        finally
        {
            DeleteTempWorkspace(workspace);
        }
    }

    [Theory]
    [InlineData("--output=foo/bar")]
    [InlineData("\"tests/a b\"")]
    public async Task ValidateCommandSafety_RejectsReplayTimePathSlotFlagAndQuoteInjection(string injectedTarget)
    {
        var workspace = CreateTempWorkspace();
        try
        {
            var step = new CrystalStep
            {
                Id = "step-1",
                ToolId = "shell.exec",
                SideEffect = CrystalSideEffect.Exec,
                Arguments = new JsonObject { ["command"] = null },
                Bindings =
                [
                    CrystalBinding.CreateTemplate(
                        "/command",
                        "echo {{target}}",
                        new Dictionary<string, CrystalValueRef>
                        {
                            ["target"] = new CrystalValueRef
                            {
                                Source = CrystalValueSource.Input,
                                SourcePointer = "/target",
                                SafetyClass = CrystalSlotSafetyClass.Path,
                            },
                        }),
                ],
            };

            var host = new CodingCrystalHost(
                workspace,
                CodingCrystalHost.CreateBuiltInToolDescriptors(),
                (_, _) => Task.FromResult(new CrystalToolExecutionResult(RawText: "ok", ExitCode: 0)));

            var materialized = new JsonObject { ["command"] = $"echo {injectedTarget}" };
            var safetyError = await host.ValidateCommandSafetyAsync(step, materialized);
            Assert.False(string.IsNullOrWhiteSpace(safetyError), $"Expected ValidateCommandSafetyAsync to reject '{injectedTarget}'.");
        }
        finally
        {
            DeleteTempWorkspace(workspace);
        }
    }

    [Fact]
    public void StructuralDiffer_VerbGuardHandlesLeadingFlags_MidTokenQuotes_UnclosedQuotes_AndSlugDisambiguation()
    {
        var workspace = CreateTempWorkspace();
        try
        {
            var scopeId = CodingCrystalService.ScopeIdFor(workspace);
            var now = DateTimeOffset.UtcNow;

            // 1. Verb guard walks past leading global flags (`git -C sub status` vs `git -C sub log` -> MUST return null!)
            var gitGlobalFlagTraces = new[]
            {
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "check git status", now, 1000, 300,
                [
                    new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "git -C sub status" }, null, false, true, 0),
                ]),
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "check git log", now.AddMinutes(1), 1000, 300,
                [
                    new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "git -C sub log" }, null, false, true, 0),
                ]),
            };
            Assert.Null(CrystalStructuralDiffer.TryCompile(workspace, gitGlobalFlagTraces));

            // 2. Classic `git status` vs `git diff` & `dotnet build` vs `dotnet test` -> MUST return null!
            var gitTraces = new[]
            {
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "check git status", now, 1000, 300,
                [
                    new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "git status" }, null, false, true, 0),
                ]),
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "check git diff", now.AddMinutes(1), 1000, 300,
                [
                    new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "git diff" }, null, false, true, 0),
                ]),
            };
            Assert.Null(CrystalStructuralDiffer.TryCompile(workspace, gitTraces));

            // 3. Tokenizer handles mid-token quotes (`--filter="Smoke Tests"`) AND fails closed on unclosed quotes
            Assert.True(CrystalStructuralDiffer.TryTokenizeCommandWithSpans("""dotnet test --filter="Smoke Tests" """, out var midTokens));
            Assert.Equal(3, midTokens.Count);
            Assert.Equal("--filter=Smoke Tests", midTokens[2].UnquotedText);
            Assert.Equal('"', midTokens[2].ValueQuoteChar);

            Assert.False(CrystalStructuralDiffer.TryTokenizeCommandWithSpans("""dotnet test --filter="unclosed""", out _));

            // 4. Two distinct `dotnet test` workflows get distinct disambiguated slugs!
            var wfA = CrystalStructuralDiffer.TryCompile(workspace,
            [
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "run suite smoke", now, 1000, 300,
                    [new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "dotnet test AppA.csproj --filter smoke" }, null, false, true, 0)]),
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "run suite billing", now.AddMinutes(1), 1000, 300,
                    [new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "dotnet test AppA.csproj --filter billing" }, null, false, true, 0)]),
            ]);
            var wfB = CrystalStructuralDiffer.TryCompile(workspace,
            [
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "run suite smoke", now, 1000, 300,
                    [new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "dotnet test AppB.csproj --filter smoke" }, null, false, true, 0)]),
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "run suite billing", now.AddMinutes(1), 1000, 300,
                    [new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "dotnet test AppB.csproj --filter billing" }, null, false, true, 0)]),
            ]);
            Assert.NotNull(wfA);
            Assert.NotNull(wfB);
            Assert.NotEqual(wfA!.Document.Slug, wfB!.Document.Slug);
            Assert.NotEqual(wfA.ProposalId, wfB.ProposalId);

            // 5. `python -m <module> <path>` treats <module> as the protected verb (refuses module swap, allows path parameterization)
            Directory.CreateDirectory(Path.Combine(workspace, "src"));
            File.WriteAllText(Path.Combine(workspace, "src", "a.py"), "x = 1\n");
            File.WriteAllText(Path.Combine(workspace, "src", "b.py"), "x = 2\n");
            var pyModSwap = CrystalStructuralDiffer.TryCompile(workspace,
            [
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "check src/a.py", now, 1000, 300,
                    [new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "python -m py_compile src/a.py" }, null, false, true, 0)]),
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "check src/a.py", now.AddMinutes(1), 1000, 300,
                    [new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "python -m pydoc src/a.py" }, null, false, true, 0)]),
            ]);
            Assert.Null(pyModSwap);

            var pyPathParam = CrystalStructuralDiffer.TryCompile(workspace,
            [
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "check module src/a.py", now, 1000, 300,
                    [new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "python -m py_compile src/a.py" }, null, false, true, 0)]),
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "check module src/b.py", now.AddMinutes(1), 1000, 300,
                    [new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = "python -m py_compile src/b.py" }, null, false, true, 0)]),
            ]);
            Assert.NotNull(pyPathParam);
            Assert.Single(pyPathParam!.Document.Parameters!);
        }
        finally
        {
            DeleteTempWorkspace(workspace);
        }
    }

    [Theory]
    [InlineData("dotnet test --results-directory reports/2026-12-03")]
    [InlineData("dotnet test --run-id 12345678-1234-1234-1234-123456789abc")]
    [InlineData("cat /tmp/build-output.log")]
    [InlineData(@"type C:\Users\alice\AppData\Local\Temp\run.log")]
    [InlineData("dotnet test --logger talavine-abc123-test")]
    [InlineData("dotnet test --seed 1764754000")]
    [InlineData("dotnet test --tag 20261203-094512")]
    [InlineData("type %TEMP%/out.log")]
    [InlineData("type .tmp/run.txt")]
    [InlineData("type TestResults/latest.trx")]
    public void StructuralDiffer_RefusesEphemeralDynamicConstants(string ephemeralCommand)
    {
        var workspace = CreateTempWorkspace();
        try
        {
            var scopeId = CodingCrystalService.ScopeIdFor(workspace);
            var now = DateTimeOffset.UtcNow;
            var traces = new[]
            {
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "run checks", now, 1000, 300,
                [
                    new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = ephemeralCommand }, null, false, true, 0),
                ]),
                new CrystalVerifiedTrace(Guid.NewGuid(), scopeId, "run checks", now.AddMinutes(1), 1000, 300,
                [
                    new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec, new JsonObject { ["command"] = ephemeralCommand }, null, false, true, 0),
                ]),
            };

            Assert.Null(CrystalStructuralDiffer.TryCompile(workspace, traces));
        }
        finally
        {
            DeleteTempWorkspace(workspace);
        }
    }

    [Fact]
    public async Task SensitiveAndProtectedFiles_AreBlockedOnReadExportAndTraceAdmission_AndAskRiskyRequiresConfirmationOrDenies()
    {
        var workspace = CreateTempWorkspace();
        try
        {
            Directory.CreateDirectory(Path.Combine(workspace, ".git", "hooks"));
            Directory.CreateDirectory(Path.Combine(workspace, "protected"));
            await File.WriteAllTextAsync(Path.Combine(workspace, ".env"), "API_KEY=secret");
            await File.WriteAllTextAsync(Path.Combine(workspace, ".git", "hooks", "post-checkout"), "echo hi");
            await File.WriteAllTextAsync(Path.Combine(workspace, "protected", "vault.txt"), "vault");
            await File.WriteAllBytesAsync(Path.Combine(workspace, "binary.bin"), [0x41, 0x00, 0x42]);
            await File.WriteAllTextAsync(Path.Combine(workspace, "notes.txt"), "token=ghp_1234567890abcdefghijklmnopqrstuvwxyz1234");

            var protectedDir = Path.Combine(workspace, "protected");
            var dispatcher = CodingCrystalHost.CreateLocalDispatcher(workspace, RunRealShellStepAsync, protectedPaths: [protectedDir]);

            // 1. Local dispatcher blocks .env, .git/hooks/post-checkout, protectedPaths, and binary NUL bytes
            foreach (var blockedPath in new[] { ".env", ".git/hooks/post-checkout", "protected/vault.txt", "binary.bin" })
            {
                var res = await dispatcher(
                    new CrystalToolInvocationRequest("step-1", "fs.read_file", "inv-1", new JsonObject { ["path"] = blockedPath }, CrystalSideEffect.ReadOnly, CrystalSideEffect.ReadOnly, 30),
                    CancellationToken.None);
                Assert.True(res.IsError, $"Expected fs.read_file to block '{blockedPath}'.");
            }

            // 2. Local dispatcher scrubs credentials from readable text files
            var scrubbedRes = await dispatcher(
                new CrystalToolInvocationRequest("step-1", "fs.read_file", "inv-2", new JsonObject { ["path"] = "notes.txt" }, CrystalSideEffect.ReadOnly, CrystalSideEffect.ReadOnly, 30),
                CancellationToken.None);
            Assert.False(scrubbedRes.IsError);
            Assert.DoesNotContain("ghp_1234567890abcdefghijklmnopqrstuvwxyz1234", scrubbedRes.RawText);

            // 3. ExportCrystalToFileAsync blocks non-.crystal.json (src/Program.cs), .git/, .env, and protected paths
            var store = new InMemoryAgentProcedureStore();
            var runtime = new CrystalRuntime(store);
            var service = new CodingCrystalService(runtime, new CrystalTraceObserver(), store);
            var okDoc = new CrystalDocument
            {
                Slug = "safe-echo",
                Name = "Safe Echo",
                Description = "Echo ok",
                Mode = CrystalMode.VerifiedCompletion,
                Steps =
                [
                    new CrystalStep
                    {
                        Id = "step-1",
                        ToolId = "shell.exec",
                        SideEffect = CrystalSideEffect.Exec,
                        Arguments = new JsonObject { ["command"] = "echo ok" },
                    },
                ],
            };

            // 4. AskRisky permission mode: unattended fails closed, userInitiatedConfirmation allows, Deny ALWAYS blocks!
            var askRiskyPolicy = CodingPermissionPolicy.From(CodingPermissionMode.AskRisky, null);
            var denyPolicy = CodingPermissionPolicy.From(CodingPermissionMode.Auto, new CodingPermissionRules { Deny = ["shell.exec"] });

            var unattendedHost = new CodingCrystalHost(workspace, CodingCrystalHost.CreateBuiltInToolDescriptors(), dispatcher, permissionPolicy: askRiskyPolicy, userInitiatedConfirmation: false);
            var userConfirmedHost = new CodingCrystalHost(workspace, CodingCrystalHost.CreateBuiltInToolDescriptors(), dispatcher, permissionPolicy: askRiskyPolicy, userInitiatedConfirmation: true);
            var deniedUserHost = new CodingCrystalHost(workspace, CodingCrystalHost.CreateBuiltInToolDescriptors(), dispatcher, permissionPolicy: denyPolicy, userInitiatedConfirmation: true);

            var unattendedRun = await runtime.LearnAndVerifyAsync(CodingCrystalService.ScopeIdFor(workspace), okDoc, null, unattendedHost);
            Assert.False(unattendedRun.Succeeded);
            Assert.True(unattendedRun.CallerError);

            var deniedRun = await runtime.LearnAndVerifyAsync(CodingCrystalService.ScopeIdFor(workspace), okDoc, null, deniedUserHost);
            Assert.False(deniedRun.Succeeded);
            Assert.True(deniedRun.CallerError);

            var confirmedRun = await runtime.LearnAndVerifyAsync(CodingCrystalService.ScopeIdFor(workspace), okDoc, null, userConfirmedHost);
            Assert.True(confirmedRun.Succeeded, confirmedRun.FailureMessage);

            var nonCrystalExport = await service.ExportCrystalToFileAsync(workspace, "safe-echo", workspace, "src/Program.cs");
            Assert.False(nonCrystalExport.Succeeded);
            Assert.Equal("invalid_extension", nonCrystalExport.FailureCode);

            var gitExport = await service.ExportCrystalToFileAsync(workspace, "safe-echo", workspace, ".git/hooks/evil.crystal.json");
            Assert.False(gitExport.Succeeded);
            Assert.Equal("protected_path", gitExport.FailureCode);

            var protectedExport = await service.ExportCrystalToFileAsync(workspace, "safe-echo", workspace, "protected/a.crystal.json", protectedPaths: [protectedDir]);
            Assert.False(protectedExport.Succeeded);
            Assert.Equal("protected_path", protectedExport.FailureCode);

            // 5. Trace observer refuses .env and .git paths on admission
            var obs = new CrystalTraceObserver();
            Assert.False(obs.RecordTurn(workspace, "read env", 100, 100,
                [new CrystalObservedToolCall("fs.read_file", CrystalSideEffect.ReadOnly, new JsonObject { ["path"] = ".env" }, null, false, true)]));
            Assert.False(obs.RecordTurn(workspace, "read git", 100, 100,
                [new CrystalObservedToolCall("fs.read_file", CrystalSideEffect.ReadOnly, new JsonObject { ["path"] = ".git/config" }, null, false, true)]));
        }
        finally
        {
            DeleteTempWorkspace(workspace);
        }
    }

    [Fact]
    public async Task CodingTurnOrchestrator_UnverifiedAcceptanceAdmitsReadOnlyOnly_AndRejectsExecTurns()
    {
        var workspace = CreateTempWorkspace();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(workspace, "README.md"), "# Demo");
            var observer = new CrystalTraceObserver();

            var services = new ServiceCollection();
            services.AddSingleton<ICodingLaneSource>(new SingleFakeLaneSource());
            services.AddSingleton<ICodingAcceptanceVerifier>(new FixedAcceptanceVerifier(CodingAcceptanceResult.Unverified));
            services.AddSingleton<ICodingWorkspaceResolver>(new FixedWorkspaceResolver(workspace));
            services.AddSingleton(observer);

            // Fake agent runner that emits either a shell.exec call or an fs.read_file call
            var modeHolder = new FakeTurnMode();
            services.AddSingleton(modeHolder);
            services.AddSingleton<IAgentTurnRunner, FakeAgentTurnRunner>();
            await using var sp = services.BuildServiceProvider();

            var orchestrator = new CodingTurnOrchestrator(
                sp.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new CodingOptions { RepositoryRoot = workspace }),
                NullLogger<CodingTurnOrchestrator>.Instance,
                crystalTraceObserver: observer);

            // 1. Exec turn with Unverified acceptance -> MUST NOT be admitted into CrystalTraceObserver!
            modeHolder.EmitExec = true;
            await foreach (var _ in orchestrator.RunAsync(new CodingTurnRequest { ConversationId = "c1", UserMessage = "run build check" })) { }
            Assert.Equal(0, observer.GetTraceCount(workspace));

            // 2. Pure read_only turn with Unverified acceptance -> admitted for EvidencePreparation!
            modeHolder.EmitExec = false;
            await foreach (var _ in orchestrator.RunAsync(new CodingTurnRequest { ConversationId = "c2", UserMessage = "read readme" })) { }
            Assert.Equal(1, observer.GetTraceCount(workspace));
        }
        finally
        {
            DeleteTempWorkspace(workspace);
        }
    }

    [Fact]
    public void TraceObserver_WorktreeScopeRoot_SharesTracesAndDismissalsAcrossWorktrees()
    {
        var canonicalRepo = CreateTempWorkspace();
        var wt1 = CreateTempWorkspace();
        var wt2 = CreateTempWorkspace();
        try
        {
            File.WriteAllText(Path.Combine(wt2, "README.md"), "# Hi");
            var observer = new CrystalTraceObserver();

            Assert.True(observer.RecordTurn(wt1, "Read repo overview", 1500, 400,
                [new CrystalObservedToolCall("fs.read_file", CrystalSideEffect.ReadOnly, new JsonObject { ["path"] = "README.md" }, null, false, true)],
                scopeRoot: canonicalRepo));
            Assert.True(observer.RecordTurn(wt2, "Read repo overview", 1500, 400,
                [new CrystalObservedToolCall("fs.read_file", CrystalSideEffect.ReadOnly, new JsonObject { ["path"] = "README.md" }, null, false, true)],
                scopeRoot: canonicalRepo));

            var prop = Assert.Single(observer.GetProposals(wt2, minOccurrences: 2, scopeRoot: canonicalRepo));
            Assert.Equal(2, prop.ObservedCount);
            Assert.Equal(CrystalMode.EvidencePreparation, prop.Document.Mode);

            observer.DismissProposal(wt1, prop.ProposalId, scopeRoot: canonicalRepo);
            Assert.Empty(observer.GetProposals(wt2, minOccurrences: 2, scopeRoot: canonicalRepo));
        }
        finally
        {
            DeleteTempWorkspace(canonicalRepo);
            DeleteTempWorkspace(wt1);
            DeleteTempWorkspace(wt2);
        }
    }

    [Fact]
    public void CommandRouter_MatchesExactAnchoredAliases_AndStrictlyRejectsNegatedOrExtendedProse()
    {
        var crystal = new CrystalDocument
        {
            Slug = "smoke-tests",
            Name = "Smoke Tests",
            Description = "Runs smoke tests",
            Mode = CrystalMode.VerifiedCompletion,
            Commands = ["run smoke tests", "check smoke"],
            Steps =
            [
                new CrystalStep
                {
                    Id = "step-1",
                    ToolId = "shell.exec",
                    SideEffect = CrystalSideEffect.Exec,
                    Arguments = new JsonObject { ["command"] = "dotnet test --filter Smoke" },
                },
            ],
        };

        Assert.Same(crystal, CrystalCommandRouter.TryMatchExplicitCommand("run smoke tests", [crystal]));
        Assert.Same(crystal, CrystalCommandRouter.TryMatchExplicitCommand("  RUN   Smoke\tTests  ", [crystal]));
        Assert.Same(crystal, CrystalCommandRouter.TryMatchExplicitCommand("check smoke", [crystal]));

        Assert.Null(CrystalCommandRouter.TryMatchExplicitCommand("don't run smoke tests", [crystal]));
        Assert.Null(CrystalCommandRouter.TryMatchExplicitCommand("please run smoke tests tomorrow", [crystal]));
        Assert.Null(CrystalCommandRouter.TryMatchExplicitCommand("run smoke tests and deploy", [crystal]));
        Assert.Null(CrystalCommandRouter.TryMatchExplicitCommand("", [crystal]));
    }

    [Fact]
    public void SlashParser_SupportsExportImportAndVerifyVerbs()
    {
        Assert.True(CodingProcedureSlashParser.TryParse("export smoke-tests .crystals/smoke.crystal.json", out var expCmd, out var expErr));
        Assert.Null(expErr);
        Assert.Equal(CodingProcedureSlashAction.Export, expCmd!.Action);
        Assert.Equal("smoke-tests", expCmd.Target);
        Assert.Equal(".crystals/smoke.crystal.json", expCmd.FilePath);

        Assert.True(CodingProcedureSlashParser.TryParse("import .crystals/smoke.crystal.json", out var impCmd, out var impErr));
        Assert.Null(impErr);
        Assert.Equal(CodingProcedureSlashAction.Import, impCmd!.Action);
        Assert.Equal(".crystals/smoke.crystal.json", impCmd.FilePath);

        Assert.True(CodingProcedureSlashParser.TryParse("verify smoke-tests", out var verCmd, out var verErr));
        Assert.Null(verErr);
        Assert.Equal(CodingProcedureSlashAction.Verify, verCmd!.Action);
        Assert.Equal("smoke-tests", verCmd.Target);

        Assert.False(CodingProcedureSlashParser.TryParse("export smoke-tests", out _, out var missingPathErr));
        Assert.Contains("Usage:", missingPathErr);
        Assert.False(CodingProcedureSlashParser.TryParse("import", out _, out var missingImportErr));
        Assert.Contains("Usage:", missingImportErr);
        Assert.False(CodingProcedureSlashParser.TryParse("verify", out _, out var missingVerifyErr));
        Assert.Contains("Usage:", missingVerifyErr);
    }

    [Theory]
    [InlineData("python -W ignore -m py_compile src/App.csproj", "python -W ignore -m pydoc src/App.csproj")]
    [InlineData("python3.12 -m py_compile src/App.csproj", "python3.12 -m pydoc src/App.csproj")]
    [InlineData("python -um py_compile src/App.csproj", "python -um pydoc src/App.csproj")]
    [InlineData("python -c foo", "python -c bar")]
    public void StructuralDiffer_RefusesPythonModuleFlagVersionAndInlineCodeVerbSwaps(string cmd1, string cmd2)
    {
        var workspace = CreateTempWorkspace();
        try
        {
            var observer = new CrystalTraceObserver();
            observer.RecordTurn(workspace, "Run first python command", 5_000, 1_000,
                [new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec,
                    new JsonObject { ["command"] = cmd1 },
                    new JsonObject { ["text"] = "ok", ["exitCode"] = 0 }, false, true, ExitCode: 0, OutputTail: "ok")]);
            observer.RecordTurn(workspace, "Run second python command", 5_000, 1_000,
                [new CrystalObservedToolCall("shell.exec", CrystalSideEffect.Exec,
                    new JsonObject { ["command"] = cmd2 },
                    new JsonObject { ["text"] = "ok", ["exitCode"] = 0 }, false, true, ExitCode: 0, OutputTail: "ok")]);

            Assert.Empty(observer.GetProposals(workspace));
        }
        finally
        {
            try { Directory.Delete(workspace, recursive: true); } catch { }
        }
    }

    // ── Minimal fakes for CodingTurnOrchestrator H1 acceptance gate test ─────────

    private sealed class FakeTurnMode
    {
        public bool EmitExec { get; set; }
    }

    private sealed class SingleFakeLaneSource : ICodingLaneSource
    {
        public CodingLaneSet GetLanes() => new()
        {
            Lanes = [new CodingLane("fake", "fake", "fake-model")],
            MaxLanesPerRequest = 1,
            UnavailableLaneCooldown = TimeSpan.FromMinutes(1),
            HealthScope = "test",
        };
    }

    private sealed class FixedAcceptanceVerifier(CodingAcceptanceResult result) : ICodingAcceptanceVerifier
    {
        public Task<CodingAcceptanceResult> VerifyAsync(CodingAcceptanceContext context, CancellationToken ct = default)
            => Task.FromResult(result);
    }

    private sealed class FixedWorkspaceResolver(string root) : ICodingWorkspaceResolver
    {
        public Task<CodingWorkspace?> ResolveAsync(string conversationId, CancellationToken ct = default)
            => Task.FromResult<CodingWorkspace?>(new CodingWorkspace { RepositoryRoot = root });
    }

    private sealed class FakeAgentTurnRunner(FakeTurnMode mode) : IAgentTurnRunner
    {
        public async IAsyncEnumerable<TurnEvent> RunAsync(
            AgentTurnRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            var turnId = "t-" + Guid.NewGuid().ToString("N")[..8];
            if (mode.EmitExec)
            {
                yield return new ToolCallStarted(turnId, "call-1", "shell.exec", new JsonObject { ["command"] = "echo ok" })
                {
                    SideEffect = ToolSideEffect.Exec,
                };
                yield return new ToolCallCompleted(turnId, "call-1", "shell.exec", """{"exitCode":0,"stdout":"ok","stderr":"","timedOut":false}""", IsError: false, TimeSpan.FromMilliseconds(20))
                {
                    WasDispatched = true,
                    SideEffect = ToolSideEffect.Exec,
                };
            }
            else
            {
                yield return new ToolCallStarted(turnId, "call-1", "fs.read_file", new JsonObject { ["path"] = "README.md" })
                {
                    SideEffect = ToolSideEffect.ReadOnly,
                };
                yield return new ToolCallCompleted(turnId, "call-1", "fs.read_file", """{"path":"README.md","byteCount":6,"truncated":false,"content":"# Demo","sha256":"00"}""", IsError: false, TimeSpan.FromMilliseconds(10))
                {
                    WasDispatched = true,
                    SideEffect = ToolSideEffect.ReadOnly,
                };
            }
            yield return new TurnCompleted(turnId, "Done.", TimeSpan.FromMilliseconds(50));
        }
    }
}
