using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Actions;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Procedures;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.Services.Abstractions;
using Xunit;

namespace SwarmCore.Coding.Tests;

public sealed class CodingActionsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("coding-actions-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task Default_BuildRunTest_is_seeded_with_after_result_hasChanges_and_rail()
    {
        var store = new InMemoryCodingActionStore();
        var list = await store.ListAsync(_root);

        var build = Assert.Single(list, a => a.Id == CodingActionDefinition.BuildRunTestActionId);
        Assert.Equal("Build / Run / Test", build.Name);
        Assert.Equal(CodingActionScope.Global, build.Scope);
        Assert.Equal(CodingActionKind.BuiltIn, build.Kind);
        Assert.True(build.IsDefaultInstalled);

        Assert.False(build.MatchesSurface(CodingActionPlacementSurface.AfterResult, new CodingActionSurfaceContext(HasChanges: false)));
        Assert.True(build.MatchesSurface(CodingActionPlacementSurface.AfterResult, new CodingActionSurfaceContext(HasChanges: true)));
        Assert.True(build.MatchesSurface(CodingActionPlacementSurface.Rail, new CodingActionSurfaceContext(HasChanges: false)));
    }

    [Fact]
    public async Task Command_pipeline_runs_deterministically_at_zero_llm_calls()
    {
        var store = new InMemoryCodingActionStore();
        var runner = new CodingActionRunner(store);

        var (exe, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "echo", "hello-{arg:who}-from-{workingRoot}" })
            : ("/bin/echo", new[] { "hello-{arg:who}-from-{workingRoot}" });

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "greet",
            Name = "Greet",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep(exe, args, Name: "Echo")],
            Parameters = [new CodingActionParameter("who", Required: true)],
            Placements = [new CodingActionPlacement(CodingActionPlacementSurface.Sidebar)],
        }, _root);

        // Missing required param prompts instead of crashing.
        var missing = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "greet",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
        });
        Assert.Equal(CodingActionRunStatus.NeedsInput, missing.Status);
        Assert.Single(missing.MissingParameters!);

        // Providing the parameter runs immediately at 0 LLM calls.
        var ok = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "greet",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            Arguments = new Dictionary<string, string> { ["who"] = "talavine" },
            IsUserInitiated = true,
        });

        Assert.Equal(CodingActionRunStatus.Succeeded, ok.Status);
        Assert.Equal(0, ok.LlmCalls);
        Assert.Contains("hello-talavine-from-", ok.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(CodingActionKind.Commands)]
    [InlineData(CodingActionKind.CSharp)]
    [InlineData(CodingActionKind.Crystal)]
    public async Task Crystal_reports_progress_past_old_deadlines(CodingActionKind kind)
    {
        if (OperatingSystem.IsWindows())
            return;

        const string fixture = "./build-fixture.sh";
        var path = Path.Combine(_root, "build-fixture.sh");
        await File.WriteAllTextAsync(path, "#!/bin/sh\nsleep 6\necho build-progress\nsleep 1\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var document = new CrystalDocument
        {
            Slug = "slow-build",
            Name = "Slow build",
            Description = "Runs the fixture build.",
            Mode = CrystalMode.VerifiedCompletion,
            Steps = [new CrystalStep
            {
                Id = "build",
                ToolId = "shell.exec",
                SideEffect = CrystalSideEffect.Exec,
                Arguments = new JsonObject { ["fileName"] = fixture },
                Expectations = new CrystalExpectations { ExitCode = 0 },
                TimeoutSeconds = 5,
            }],
        };
        var store = new InMemoryCodingActionStore();
        var executor = new CodingCrystalActionExecutor();
        var runner = new CodingActionRunner(store, crystalExecutor: () => executor);
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "slow-build",
            Name = "Slow build",
            Kind = kind,
            Scope = CodingActionScope.Project,
            TimeoutSeconds = 5,
            Steps = kind == CodingActionKind.Commands ? [new(fixture, TimeoutSeconds: 5)] : null,
            Script = kind == CodingActionKind.CSharp ? """await ctx.RunAsync("./build-fixture.sh");""" : null,
            CrystalJson = kind == CodingActionKind.Crystal ? CrystalCodec.Serialize(document) : null,
        }, _root);
        var streamed = new TaskCompletionSource<CodingActionRunProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.RunChanged += progress =>
        {
            if (progress.IsActive && progress.Output.Contains("build-progress", StringComparison.Ordinal))
                streamed.TrySetResult(progress);
        };
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "slow-build",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
        }, guard.Token);
        Assert.True(result.Succeeded, result.Error);
        Assert.Contains("build-progress", result.Output);
        var observed = await streamed.Task.WaitAsync(guard.Token);
        Assert.True(observed.LastActivityUtc > observed.StartedUtc);
    }

    [Fact]
    public async Task Stopping_a_CSharp_crystal_cancels_its_command_and_blocks_later_steps()
    {
        if (OperatingSystem.IsWindows())
            return;

        var store = new InMemoryCodingActionStore();
        var runner = new CodingActionRunner(store);
        var fixture = Path.Combine(_root, "build-fixture.sh");
        await File.WriteAllTextAsync(fixture, "#!/bin/sh\necho build-started\nsleep 2\ntouch finished\n");
        File.SetUnixFileMode(fixture, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "slow-build",
            Name = "Slow build",
            Kind = CodingActionKind.CSharp,
            Scope = CodingActionScope.Project,
            Script = """
                await ctx.RunAsync("./build-fixture.sh");
                await ctx.RunAsync("/usr/bin/touch", "next-step");
                """,
        }, _root);

        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.RunChanged += progress =>
        {
            if (progress.Output.Contains("build-started", StringComparison.Ordinal))
                started.TrySetResult(progress.RunId);
        };
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pending = runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "slow-build",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
        }, guard.Token);

        Assert.True(await runner.StopAsync(await started.Task.WaitAsync(guard.Token), guard.Token));
        Assert.Equal(CodingActionRunStatus.Canceled, (await pending).Status);
        await Task.Delay(TimeSpan.FromSeconds(2), guard.Token);
        Assert.False(File.Exists(Path.Combine(_root, "finished")));
        Assert.False(File.Exists(Path.Combine(_root, "next-step")));
    }

    [Fact]
    public async Task CSharp_action_executes_via_Roslyn_with_zero_tokens_and_redacts_secrets()
    {
        var store = new InMemoryCodingActionStore();
        var secrets = new StubCredentialStore(new Dictionary<string, string>
        {
            ["deploy-token"] = "super-secret-token-98765",
        });
        var runner = new CodingActionRunner(store, credentials: () => secrets);

        var script = """
            ctx.Progress("Writing marker");
            var tok = await ctx.SecretAsync("deploy-token");
            ctx.WriteFile("result.txt", $"arg={ctx.Arg("env", "dev")};len={tok?.Length}");
            ctx.Log("Accidentally logging secret: " + tok);
            ctx.SetSummary("Wrote marker with token " + tok);
            """;

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "write-marker",
            Name = "Write Marker",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = script,
            SecretRefs = ["deploy-token"],
        }, _root);

        var res = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "write-marker",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            Arguments = new Dictionary<string, string> { ["env"] = "staging" },
            IsUserInitiated = true,
        });

        Assert.True(res.Status == CodingActionRunStatus.Succeeded, $"Status={res.Status}, Error={res.Error}");
        Assert.Equal(0, res.LlmCalls);
        Assert.Equal("arg=staging;len=24", File.ReadAllText(Path.Combine(_root, "result.txt")));
        Assert.DoesNotContain("super-secret-token-98765", res.Output);
        Assert.DoesNotContain("super-secret-token-98765", res.Summary ?? "");
        Assert.Contains("[redacted]", res.Output);
    }

    [Fact]
    public async Task CSharp_action_AskAiAsync_uses_session_model_by_default_and_respects_action_override()
    {
        var store = new InMemoryCodingActionStore();
        CodingActionLlmRequest? captured = null;
        var llm = new StubLlmCallback(req => { captured = req; return Task.FromResult("feat: polish action runner"); });
        var runner = new CodingActionRunner(store, llm: () => llm);

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "commit-msg",
            Name = "Commit Message",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = """
                var msg = await ctx.AskAiAsync("Write a commit message", "diff --git a/a.cs b/a.cs");
                ctx.SetSummary(msg);
                """,
        }, _root);

        // No action override -> inherits session lane and model.
        var res1 = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "commit-msg",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            SessionLane = "openai",
            SessionModel = "gpt-5.4",
            IsUserInitiated = true,
        });

        Assert.Equal(CodingActionRunStatus.Succeeded, res1.Status);
        Assert.Equal(1, res1.LlmCalls);
        Assert.Equal("feat: polish action runner", res1.Summary);
        Assert.NotNull(captured);
        Assert.Equal("openai", captured!.SessionLane);
        Assert.Equal("gpt-5.4", captured.SessionModel);
        Assert.Null(captured.ActionOverride);

        // Explicit action model override is passed through.
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "commit-msg",
            Name = "Commit Message",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Llm = new CodingActionLlmOptions(Lane: "ollama", Model: "qwen3:8b", MaxTokens: 256),
            Script = """
                var msg = await ctx.AskAiAsync("Write a commit message", "diff");
                ctx.SetSummary(msg);
                """,
        }, _root);

        await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "commit-msg",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            SessionLane = "openai",
            SessionModel = "gpt-5.4",
            IsUserInitiated = true,
        });

        Assert.Equal("ollama", captured!.ActionOverride?.Lane);
        Assert.Equal("qwen3:8b", captured.ActionOverride?.Model);
    }

    [Fact]
    public async Task Agent_tools_create_compile_check_pin_unpin_and_run_actions_via_natural_language()
    {
        var store = new InMemoryCodingActionStore();
        var scriptHost = new CodingActionScriptHost();
        var runner = new CodingActionRunner(store, scriptHost);
        var tools = CodingActionTools.Create(store, runner, scriptHost, () => _root, () => _root, () => "sess-1", () => ("openai", "gpt-5.4"))
            .ToDictionary(t => t.ToolId, StringComparer.Ordinal);

        // 1. Invalid C# script is rejected with compile errors before saving.
        var badSave = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.SaveToolId], new ActionsSaveInput(
            Id: "bad-script",
            Name: "Bad Script",
            Scope: "global",
            Kind: "csharp",
            Script: "int x = \"not an int\";"));
        Assert.False(badSave.Success);
        Assert.Contains("compilation error", badSave.Message ?? "", StringComparison.OrdinalIgnoreCase);

        // 2. Blocked dangerous API (dynamic / reflection invoke) is rejected before saving.
        var unsafeSave = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.SaveToolId], new ActionsSaveInput(
            Id: "unsafe-script",
            Name: "Unsafe Script",
            Scope: "global",
            Kind: "csharp",
            Script: "dynamic d = 1; ctx.Log(d.ToString());"));
        Assert.False(unsafeSave.Success);
        Assert.Contains("Blocked", unsafeSave.Message ?? "", StringComparison.OrdinalIgnoreCase);

        // 3. Valid C# action saved with after-result placement (when: hasChanges) + sidebar.
        var goodSave = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.SaveToolId], new ActionsSaveInput(
            Id: "merge-and-push",
            Name: "Merge & Push",
            Description: "Merge current branch and push",
            Scope: "global",
            Kind: "csharp",
            Script: "ctx.SetSummary(\"Merged cleanly\");",
            AgentCallable: true,
            Placements:
            [
                new ActionPlacementInput("after-result", "hasChanges"),
                new ActionPlacementInput("sidebar", "always"),
            ]));
        Assert.True(goodSave.Success);
        var saved = Assert.Single(goodSave.Actions);
        Assert.Contains(saved.Placements, p => p.Surface == "after-result" && p.When == "hasChanges");
        Assert.Contains(saved.Placements, p => p.Surface == "sidebar");

        // 4. Dynamically remove the after-result button via set_placements.
        var unpinned = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.SetPlacementsToolId], new ActionsSetPlacementsInput(
            ActionId: "merge-and-push",
            RemoveSurfaces: ["after-result"]));
        Assert.True(unpinned.Success);
        Assert.DoesNotContain(unpinned.Actions[0].Placements, p => p.Surface == "after-result");
        Assert.Contains(unpinned.Actions[0].Placements, p => p.Surface == "sidebar");

        // 5. Dynamically pin the default-installed build-run-test action to the left sidebar.
        var pinnedBuild = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.SetPlacementsToolId], new ActionsSetPlacementsInput(
            ActionId: CodingActionDefinition.BuildRunTestActionId,
            Mode: "add",
            Placements: [new ActionPlacementInput("sidebar", "always")]));
        Assert.True(pinnedBuild.Success);
        Assert.Contains(pinnedBuild.Actions[0].Placements, p => p.Surface == "sidebar");
        Assert.Contains(pinnedBuild.Actions[0].Placements, p => p.Surface == "after-result");

        // 6. Run the saved C# action through actions.run tool.
        var runRes = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.RunToolId], new ActionsRunInput("merge-and-push"));
        Assert.True(runRes.Success);
        Assert.NotNull(runRes.Run);
        Assert.Equal("Merged cleanly", runRes.Run!.Summary);
        Assert.Equal(0, runRes.Run.LlmCalls);
    }

    [Fact]
    public async Task Slash_parser_prefers_project_over_global_and_binds_positional_and_named_args()
    {
        var store = new InMemoryCodingActionStore();
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "deploy",
            Name = "Global Deploy",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("echo", ["global"])],
            Parameters = [new CodingActionParameter("target"), new CodingActionParameter("tag")],
        }, _root);
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "deploy",
            Name = "Project Deploy",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("echo", ["project"])],
            Parameters = [new CodingActionParameter("target"), new CodingActionParameter("tag")],
        }, _root);

        var all = await store.ListAsync(_root);
        var matched = CodingActionSlashParser.TryMatch("/deploy prod tag=v2.1", all, out var action, out var args);

        Assert.True(matched);
        Assert.NotNull(action);
        Assert.Equal(CodingActionScope.Project, action!.Scope);
        Assert.Equal("prod", args["target"]);
        Assert.Equal("v2.1", args["tag"]);
    }

    [Fact]
    public async Task Background_action_launches_and_stops_through_host_starter()
    {
        var store = new InMemoryCodingActionStore();
        var bg = new StubBackgroundStarter();
        var runner = new CodingActionRunner(store, background: () => bg);

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "run-app",
            Name = "Run App",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.CSharp,
            Script = """
                await ctx.RunBackgroundAsync("dotnet", ["run"], name: "MyApp");
                ctx.SetSummary("App launched");
                """,
        }, _root);

        var result = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "run-app",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            SessionId = "sess-42",
            IsUserInitiated = true,
        });

        Assert.Equal(CodingActionRunStatus.BackgroundRunning, result.Status);
        Assert.Equal("bg-1", result.BackgroundShellId);
        Assert.True(runner.IsActionRunning("run-app", CodingActionScope.Project));

        var stopped = await runner.StopAsync(result.RunId);
        Assert.True(stopped);
        Assert.Contains("bg-1", bg.StoppedIds);
    }

    [Fact]
    public async Task Fast_one_shot_authoring_creates_auto_repairs_compile_error_and_pins_actions()
    {
        var store = new InMemoryCodingActionStore();
        var scriptHost = new CodingActionScriptHost();
        var calls = 0;
        var llm = new StubLlmCallback(_ =>
        {
            calls++;
            return Task.FromResult(calls switch
            {
                // First call returns a C# script with a deliberate type error.
                1 => """
                    {
                      "operation": "save",
                      "summary": "Created Merge & Push.",
                      "action": {
                        "id": "merge-and-push",
                        "name": "Merge & Push",
                        "description": "Merge and push current branch",
                        "scope": "global",
                        "kind": "csharp",
                        "script": "int bad = \"oops\"; ctx.SetSummary(\"done\");",
                        "placements": [ { "surface": "after-result", "when": "hasChanges" } ]
                      }
                    }
                    """,
                // Second call is the automatic Roslyn repair round.
                2 => "ctx.SetSummary(\"Merged & pushed cleanly\");",
                // Third call pins Build / Run / Test to the sidebar in 1 shot.
                _ => """
                    {
                      "operation": "set_placements",
                      "actionId": "build-run-test",
                      "mode": "add",
                      "placements": [ { "surface": "sidebar", "when": "always" } ],
                      "summary": "Pinned Build / Run / Test to sidebar."
                    }
                    """,
            });
        });

        var authoring = new CodingActionAuthoringService(store, scriptHost, () => llm);

        var created = await authoring.AuthorAsync(new CodingActionAuthoringRequest(
            "Create Merge & Push", _root, "gemini-cli", "gemini-cli:default"));
        Assert.True(created.Success, created.Error);
        Assert.Equal(2, calls); // 1 initial + 1 auto-repair
        Assert.NotNull(created.Action);
        Assert.Contains("Merged & pushed cleanly", created.Action!.Definition.Script);
        Assert.Contains(created.Action.EffectivePlacements, p => p.Surface == CodingActionPlacementSurface.AfterResult && p.When == CodingActionCondition.HasChanges);

        var pinned = await authoring.AuthorAsync(new CodingActionAuthoringRequest(
            "Pin Build / Run / Test to sidebar", _root));
        Assert.True(pinned.Success, pinned.Error);
        Assert.Equal(3, calls); // 1 single call!
        Assert.Contains(pinned.Action!.EffectivePlacements, p => p.Surface == CodingActionPlacementSurface.Sidebar);
    }

    [Fact]
    public void Chat_handoff_frames_plain_task_description_as_reusable_project_action()
    {
        var prompt = CodingActionPromptBuilder.BuildChatHandoffPrompt(new CodingActionPromptContext(
            "Build and sign Talavine and copy it to the applications directory",
            PreferredScope: CodingActionScope.Project,
            RepositoryRoot: "/repos/SwarmMarshal",
            ProjectName: "SwarmMarshal"));

        Assert.Contains("Create a reusable project Talavine Code Crystal for SwarmMarshal", prompt);
        Assert.Contains(".crystals/", prompt);
        Assert.Contains("Build and sign Talavine and copy it to the applications directory", prompt);
        Assert.Contains(CodingActionTools.SaveToolId, prompt);
        Assert.Contains("scope: \"project\"", prompt);
        Assert.Contains("NOT to just run this task directly in chat", prompt);
    }

    [Fact]
    public void Chat_handoff_respects_explicit_global_override_and_editing_mode()
    {
        var globalOverride = CodingActionPromptBuilder.BuildChatHandoffPrompt(new CodingActionPromptContext(
            "Create a global Crystal that merges my branch and pushes",
            PreferredScope: CodingActionScope.Project,
            RepositoryRoot: "/repos/SwarmMarshal",
            ProjectName: "SwarmMarshal"));

        Assert.Contains("reusable global Talavine Code Crystal", globalOverride);
        Assert.Contains("scope `global`", globalOverride);

        var existing = new CodingActionResolved(
            new CodingActionDefinition
            {
                Id = "build-sign-talavine",
                Name = "Build & Sign Talavine",
                Scope = CodingActionScope.Project,
                Kind = CodingActionKind.Commands,
                Steps = [new CodingActionCommandStep("bash", ["scripts/release-install-macos.sh", "talavine"])],
            },
            EffectivePlacements: [new CodingActionPlacement(CodingActionPlacementSurface.Slash)],
            HasPersonalPlacementOverride: false,
            Hidden: false,
            NeedsRepoApproval: false,
            ContentSha256: "abc");

        var editPrompt = CodingActionPromptBuilder.BuildChatHandoffPrompt(new CodingActionPromptContext(
            "Also verify notarization after signing",
            PreferredScope: CodingActionScope.Global,
            RepositoryRoot: "/repos/SwarmMarshal",
            ProjectName: "SwarmMarshal",
            EditingAction: existing));

        Assert.Contains("Update the existing project Talavine Code Crystal \"Build & Sign Talavine\" (`build-sign-talavine`) for SwarmMarshal", editPrompt);
        Assert.Contains("Also verify notarization after signing", editPrompt);
        Assert.Contains(CodingActionTools.GetToolId, editPrompt);
        Assert.Contains(CodingActionTools.SaveToolId, editPrompt);
    }

    [Fact]
    public async Task Fast_one_shot_authoring_enforces_preferred_project_scope_when_prompt_omits_scope()
    {
        var store = new InMemoryCodingActionStore();
        var scriptHost = new CodingActionScriptHost();
        CodingActionLlmRequest? seenRequest = null;
        var llm = new StubLlmCallback(req =>
        {
            seenRequest = req;
            // Simulate a model that mistakenly returns scope="global" despite the user selecting This project.
            return Task.FromResult("""
                {
                  "operation": "save",
                  "summary": "Created Build & Sign Talavine.",
                  "action": {
                    "id": "build-sign-talavine",
                    "name": "Build & Sign Talavine",
                    "description": "Build, sign, and copy Talavine to /Applications",
                    "scope": "global",
                    "kind": "commands",
                    "steps": [ { "name": "Release install", "executable": "bash", "arguments": ["scripts/release-install-macos.sh", "talavine"] } ]
                  }
                }
                """);
        });

        var authoring = new CodingActionAuthoringService(store, scriptHost, () => llm);
        var created = await authoring.AuthorAsync(new CodingActionAuthoringRequest(
            "Build and sign Talavine and copy it to the applications directory",
            _root,
            PreferredScope: CodingActionScope.Project));

        Assert.True(created.Success, created.Error);
        Assert.NotNull(seenRequest);
        Assert.Contains("Default target scope: project", seenRequest!.Prompt);
        Assert.Equal(CodingActionScope.Project, created.Action!.Scope);
    }

    [Fact]
    public async Task Command_pipeline_uses_single_pass_template_expansion_preventing_second_order_injection()
    {
        var store = new InMemoryCodingActionStore();
        var runner = new CodingActionRunner(store);

        var (exe, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "echo", "first={arg:first},second={arg:second}" })
            : ("/bin/echo", new[] { "first={arg:first},second={arg:second}" });

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "no-reexpand",
            Name = "No Re-Expand",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep(exe, args, Name: "Echo")],
            Parameters =
            [
                new CodingActionParameter("first", Required: true),
                new CodingActionParameter("second", Required: true),
            ],
        }, _root);

        var result = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "no-reexpand",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            Arguments = new Dictionary<string, string>
            {
                // Must NEVER be re-expanded into {arg:second} or {workingRoot}
                ["first"] = "{arg:second}-{workingRoot}",
                ["second"] = "SENTINEL_EXPANDED",
            },
            IsUserInitiated = true,
        });

        Assert.Equal(CodingActionRunStatus.Succeeded, result.Status);
        Assert.Contains("first={arg:second}-{workingRoot},second=SENTINEL_EXPANDED", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Zero_secret_enforced_on_save_while_allowing_vault_secret_placeholders()
    {
        var store = new InMemoryCodingActionStore();
        var fakeGithubToken = "ghp_" + new string('A', 36);

        // Hardcoded token in command argument -> rejected
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(new CodingActionDefinition
        {
            Id = "bad-cmd-arg",
            Name = "Bad Cmd Arg",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("git", ["clone", fakeGithubToken])],
        }, _root));

        // Literal value in credential-named env var -> rejected
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(new CodingActionDefinition
        {
            Id = "bad-cmd-env",
            Name = "Bad Cmd Env",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps =
            [
                new CodingActionCommandStep(
                    "dotnet",
                    ["build"],
                    Environment: new Dictionary<string, string> { ["API_KEY"] = "my-raw-literal-secret" }),
            ],
        }, _root));

        // Hardcoded token in C# script -> rejected
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(new CodingActionDefinition
        {
            Id = "bad-csx",
            Name = "Bad Script",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = $"var k = \"{fakeGithubToken}\"; ctx.SetSummary(k);",
        }, _root));

        // {{secret:name}} vault placeholder in args and env -> ALLOWED!
        var allowed = await store.SaveAsync(new CodingActionDefinition
        {
            Id = "good-vault-cmd",
            Name = "Good Vault Cmd",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps =
            [
                new CodingActionCommandStep(
                    "dotnet",
                    ["nuget", "push", "--api-key", "{{secret:nuget-key}}"],
                    Environment: new Dictionary<string, string> { ["API_KEY"] = "{{secret:api-key}}" }),
            ],
            SecretRefs = ["nuget-key", "api-key"],
        }, _root);

        Assert.Equal("good-vault-cmd", allowed.Id);
    }

    [Fact]
    public async Task Commands_action_exports_losslessly_to_portable_crystal_and_executes_at_zero_tokens()
    {
        var commandsDef = new CodingActionDefinition
        {
            Id = "greet-portable",
            Name = "Greet Portable",
            Description = "Normalizes a branch ref name via git.",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("git", ["check-ref-format", "--normalize", "refs/heads/crystal-hello-{arg:who}"], Name: "Format ref")],
            Parameters = [new CodingActionParameter("who", Description: "Who to greet", Required: true)],
            Placements =
            [
                new CodingActionPlacement(CodingActionPlacementSurface.Sidebar, CodingActionCondition.Always, Order: 0),
                new CodingActionPlacement(CodingActionPlacementSurface.Slash, CodingActionCondition.Always, Order: 1),
            ],
        };

        // 1. Export Commands -> portable crystal/0.1 JSON
        var (doc, portableJson) = CodingActionCrystalBridge.ToPortableCrystal(commandsDef);
        Assert.Equal(CrystalDocument.CurrentSpecVersion, doc.SpecVersion);
        Assert.Equal("greet-portable", doc.Slug);
        Assert.True(CrystalCodec.TryParse(portableJson, out var reparsed, out var validation), string.Join("; ", validation.Errors));
        Assert.NotNull(reparsed);
        Assert.NotNull(reparsed!.Extensions);
        Assert.True(reparsed.Extensions!.ContainsKey(CodingActionCrystalBridge.ActionExtensionKey));

        // 2. Reject CSharp and BuiltIn cleanly
        var csharpExport = CodingActionCrystalBridge.TryToPortableCrystal(
            commandsDef with { Kind = CodingActionKind.CSharp, Steps = null, Script = "ctx.SetSummary(\"hi\");" },
            out _, out _, out var csharpErr);
        Assert.False(csharpExport);
        Assert.Contains("Crystal and Commands", csharpErr ?? "", StringComparison.OrdinalIgnoreCase);

        var builtInExport = CodingActionCrystalBridge.TryToPortableCrystal(
            CodingActionIds.CreateDefaultBuildRunTest(), out _, out _, out var builtInErr);
        Assert.False(builtInExport);
        Assert.Contains("Crystal and Commands", builtInErr ?? "", StringComparison.OrdinalIgnoreCase);

        // 3. Import portable JSON -> save -> execute end-to-end via CrystalRuntime at 0 LLM tokens!
        var importedDef = CodingActionCrystalBridge.FromPortableCrystal(portableJson, CodingActionScope.Project);
        Assert.Equal(CodingActionKind.Crystal, importedDef.Kind);
        Assert.Single(importedDef.Parameters);
        Assert.Contains(importedDef.Placements, p => p.Surface == CodingActionPlacementSurface.Sidebar);

        var store = new InMemoryCodingActionStore();
        await store.SaveAsync(importedDef, _root);

        var executor = new CodingCrystalActionExecutor();
        var runner = new CodingActionRunner(store, crystalExecutor: () => executor);

        // Dry-run pre-flight succeeds without mutating
        var dryRun = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "greet-portable",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            Arguments = new Dictionary<string, string> { ["who"] = "world" },
            DryRun = true,
            IsUserInitiated = true,
        });
        Assert.Equal(CodingActionRunStatus.Succeeded, dryRun.Status);
        Assert.Equal(0, dryRun.LlmCalls);
        Assert.Contains("[dry-run]", dryRun.Output, StringComparison.Ordinal);

        // Live run #1 (LearnAndVerify) + run #2 (Replay) both succeed at 0 LLM tokens!
        var run1 = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "greet-portable",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            Arguments = new Dictionary<string, string> { ["who"] = "talavine" },
            IsUserInitiated = true,
        });
        Assert.True(run1.Succeeded, run1.Error);
        Assert.Equal(0, run1.LlmCalls);
        Assert.Contains("crystal-hello-talavine", run1.Output, StringComparison.OrdinalIgnoreCase);

        var run2 = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "greet-portable",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            Arguments = new Dictionary<string, string> { ["who"] = "replay" },
            IsUserInitiated = true,
        });
        Assert.True(run2.Succeeded, run2.Error);
        Assert.Equal(0, run2.LlmCalls);
        Assert.Contains("crystal-hello-replay", run2.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Crystal_action_drift_returns_RepairPacket_with_zero_tool_dispatches()
    {
        var markerPath = Path.Combine(_root, "marker.txt");
        await File.WriteAllTextAsync(markerPath, "present");

        var crystalDoc = new CrystalDocument
        {
            SpecVersion = CrystalDocument.CurrentSpecVersion,
            Slug = "read-marker",
            Name = "Read Marker",
            Description = "Reads marker.txt when present.",
            Mode = CrystalMode.EvidencePreparation,
            Preconditions = [new CrystalPrecondition { Kind = CrystalPreconditionKind.FileExists, Path = "marker.txt" }],
            Steps =
            [
                new CrystalStep
                {
                    Id = "read",
                    ToolId = "fs.read_file",
                    SideEffect = CrystalSideEffect.ReadOnly,
                    Arguments = new JsonObject { ["path"] = "marker.txt" },
                },
            ],
            Safety = new CrystalSafetyPolicy { AllowedSideEffects = [CrystalSideEffect.ReadOnly] },
        };

        var dispatchCount = 0;
        var executor = new CodingCrystalActionExecutor(
            dispatcherFactory: workRoot =>
            {
                var inner = CodingCrystalHost.CreateLocalDispatcher(
                    workRoot,
                    (step, wd, ct) => Task.FromResult(new CodingProcedureStepOutcome(step.Command, wd, 0, false, "", TimeSpan.Zero, true)));
                return (inv, ct) =>
                {
                    Interlocked.Increment(ref dispatchCount);
                    return inner(inv, ct);
                };
            });

        var store = new InMemoryCodingActionStore();
        var def = CodingActionCrystalBridge.FromPortableCrystal(CrystalCodec.Serialize(crystalDoc, indented: true), CodingActionScope.Project);
        await store.SaveAsync(def, _root);

        var runner = new CodingActionRunner(store, crystalExecutor: () => executor);

        // Run 1: marker.txt exists -> verifies and succeeds (1 dispatch).
        var ok = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "read-marker",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
        });
        Assert.True(ok.Succeeded, ok.Error);
        Assert.Equal(0, ok.LlmCalls);
        Assert.Equal(1, dispatchCount);

        // Induce drift: remove marker.txt!
        File.Delete(markerPath);

        // Run 2: Replay Pre-Flight fails BEFORE step 0 -> 0 additional tool dispatches + scrubbed RepairPacket!
        var drifted = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "read-marker",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
        });
        Assert.Equal(CodingActionRunStatus.Failed, drifted.Status);
        Assert.Equal(0, drifted.LlmCalls);
        Assert.Equal("precondition_failed", drifted.FailureCode);
        Assert.NotNull(drifted.RepairPacket);
        Assert.Equal("precondition_failed", drifted.RepairPacket!.FailureCode);
        Assert.Equal("read-marker", drifted.RepairPacket.Slug);
        Assert.Equal(1, dispatchCount); // ZERO tool dispatches on drifted replay!
    }

    [Fact]
    public async Task Crystal_agent_tools_import_export_and_enforce_zero_secret()
    {
        Assert.Contains(CodingActionTools.ImportCrystalToolId, CodingActionTools.AllToolIds);
        Assert.Contains(CodingActionTools.ExportCrystalToolId, CodingActionTools.AllToolIds);

        var store = new InMemoryCodingActionStore();
        var scriptHost = new CodingActionScriptHost();
        var executor = new CodingCrystalActionExecutor();
        var runner = new CodingActionRunner(store, scriptHost, crystalExecutor: () => executor);
        var tools = CodingActionTools.Create(store, runner, scriptHost, () => _root, () => _root, () => "sess-1", () => (null, null))
            .ToDictionary(t => t.ToolId, StringComparer.Ordinal);

        // 1. Reject crystal with hardcoded secret
        var badCrystalJson = """
            {
              "specVersion": "crystal/0.1",
              "slug": "leaky-tool",
              "name": "Leaky Tool",
              "description": "Contains ghp_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
              "mode": "evidence_preparation",
              "steps": [
                { "id": "s1", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }
              ]
            }
            """;
        var badImport = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.ImportCrystalToolId], new ActionsImportCrystalInput(badCrystalJson, Scope: "project"));
        Assert.False(badImport.Success);
        Assert.Contains("secret", badImport.Message ?? "", StringComparison.OrdinalIgnoreCase);

        // 2. Import valid crystal/0.1 document (H3: project import MUST require explicit repo approval!)
        var goodCrystalJson = """
            {
              "specVersion": "crystal/0.1",
              "slug": "list-workspace",
              "name": "List Workspace",
              "description": "Lists top-level files in the workspace.",
              "mode": "evidence_preparation",
              "steps": [
                { "id": "list", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }
              ]
            }
            """;
        var goodImport = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.ImportCrystalToolId], new ActionsImportCrystalInput(
            goodCrystalJson,
            Scope: "project",
            Placements: [new ActionPlacementInput("sidebar", "always"), new ActionPlacementInput("agent", "always")]));
        Assert.True(goodImport.Success, goodImport.Message);
        var importedView = Assert.Single(goodImport.Actions);
        Assert.Equal("crystal", importedView.Kind);
        Assert.True(importedView.NeedsRepoApproval);
        Assert.Contains(importedView.Placements, p => p.Surface == "sidebar");

        // 3. Export the imported Crystal back as portable JSON
        var exported = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.ExportCrystalToolId], new ActionsExportCrystalInput("list-workspace", Scope: "project"));
        Assert.True(exported.Success, exported.Message);
        Assert.False(string.IsNullOrWhiteSpace(exported.CrystalJson));
        Assert.True(CrystalCodec.TryParse(exported.CrystalJson!, out var exportedDoc, out _));
        Assert.Equal("list-workspace", exportedDoc!.Slug);

        // 4. H3: Running or Dry-Running unapproved imported project Crystal MUST return NeedsApproval!
        var dryBlocked = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.RunToolId], new ActionsRunInput("list-workspace", Scope: "project", DryRun: true));
        Assert.False(dryBlocked.Success);
        Assert.Equal(CodingActionRunStatus.NeedsApproval, dryBlocked.Run!.Status);

        var liveBlocked = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.RunToolId], new ActionsRunInput("list-workspace", Scope: "project"));
        Assert.False(liveBlocked.Success);
        Assert.Equal(CodingActionRunStatus.NeedsApproval, liveBlocked.Run!.Status);

        // Approve exact JCS SHA-256 -> now actions.run succeeds at 0 LLM tokens!
        await store.ApproveProjectActionAsync(_root, "list-workspace", liveBlocked.Run.ApprovalSha256!);
        var ran = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.RunToolId], new ActionsRunInput("list-workspace", Scope: "project"));
        Assert.True(ran.Success, ran.Message);
        Assert.NotNull(ran.Run);
        Assert.Equal(0, ran.Run!.LlmCalls);
    }

    [Fact]
    public void FromLearnedProcedure_promotes_active_verified_history_and_summary_and_rejects_unverified()
    {
        var doc = new CrystalDocument
        {
            SpecVersion = CrystalDocument.CurrentSpecVersion,
            Slug = "auto-check",
            Name = "Auto Check",
            Description = "Verified auto-learned workflow.",
            Mode = CrystalMode.EvidencePreparation,
            Steps =
            [
                new CrystalStep
                {
                    Id = "list",
                    ToolId = "fs.list_files",
                    SideEffect = CrystalSideEffect.ReadOnly,
                    Arguments = new JsonObject { ["path"] = "." },
                },
            ],
        };
        var portableJson = CrystalCodec.Serialize(doc, indented: true);
        var revId = Guid.NewGuid();
        var key = new AgentProcedureKey("scope-1", CrystalRuntime.DefaultAgentId, "auto-check");
        var activeRev = new AgentProcedureRevision(
            Id: revId,
            ParentRevisionId: null,
            BindingFingerprint: "bfp",
            ToolFingerprint: "tfp",
            Steps: [new AgentProcedureStep("fs.list_files", new JsonObject { ["path"] = "." }, [])],
            CreatedAt: DateTimeOffset.UtcNow,
            State: AgentProcedureRevisionState.Active,
            Verification: new AgentProcedureVerification("verifier", new string('a', 64), DateTimeOffset.UtcNow))
        {
            CrystalDefinitionJson = portableJson,
        };
        var activeHistory = new AgentProcedureHistory(key, Version: 1, ActiveRevisionId: revId, Revisions: [activeRev]);

        var promotedFromHistory = CodingActionCrystalBridge.FromLearnedProcedure(activeHistory, CodingActionScope.Project);
        Assert.Equal(CodingActionKind.Crystal, promotedFromHistory.Kind);
        Assert.Equal("auto-check", promotedFromHistory.Id);
        Assert.Contains(promotedFromHistory.Placements, p => p.Surface == CodingActionPlacementSurface.Sidebar);
        Assert.Contains(promotedFromHistory.Placements, p => p.Surface == CodingActionPlacementSurface.Slash);

        // Inactive / unverified history rejected
        var unverifiedHistory = new AgentProcedureHistory(key, Version: 1, ActiveRevisionId: null, Revisions: [activeRev with { State = AgentProcedureRevisionState.Candidate, Verification = null }]);
        Assert.Throws<InvalidOperationException>(() => CodingActionCrystalBridge.FromLearnedProcedure(unverifiedHistory, CodingActionScope.Project));

        // CodingCrystalSummary promotion
        var summary = new CodingCrystalSummary(
            Slug: doc.Slug,
            Name: doc.Name,
            Description: doc.Description,
            Mode: doc.Mode,
            Version: 1,
            ActiveRevisionId: revId,
            IsUnverifiedImport: false,
            HasUncertainOutcome: false,
            Document: doc,
            LastVerifiedAt: DateTimeOffset.UtcNow);
        var promotedFromSummary = CodingActionCrystalBridge.FromLearnedProcedure(summary, CodingActionScope.Global);
        Assert.Equal(CodingActionKind.Crystal, promotedFromSummary.Kind);
        Assert.Equal(CodingActionScope.Global, promotedFromSummary.Scope);

        // Unverified import summary rejected
        var unverifiedSummary = summary with { ActiveRevisionId = null, IsUnverifiedImport = true };
        Assert.Throws<InvalidOperationException>(() => CodingActionCrystalBridge.FromLearnedProcedure(unverifiedSummary, CodingActionScope.Project));
    }

    [Fact]
    public async Task C1_requireConfirmation_fails_closed_preserving_active_revision_and_host_sideEffects_cannot_be_widened()
    {
        var doc = new CrystalDocument
        {
            SpecVersion = CrystalDocument.CurrentSpecVersion,
            Slug = "confirm-gated",
            Name = "Confirm Gated",
            Description = "Requires per-invocation confirmation.",
            Mode = CrystalMode.EvidencePreparation,
            Steps =
            [
                new CrystalStep
                {
                    Id = "list",
                    ToolId = "fs.list_files",
                    SideEffect = CrystalSideEffect.ReadOnly,
                    Arguments = new JsonObject { ["path"] = "." },
                },
            ],
            Safety = new CrystalSafetyPolicy
            {
                AllowedSideEffects = [CrystalSideEffect.ReadOnly],
                RequireConfirmation = true,
            },
        };

        var dispatches = 0;
        var executor = new CodingCrystalActionExecutor(
            dispatcherFactory: workRoot =>
            {
                var inner = CodingCrystalHost.CreateLocalDispatcher(
                    workRoot,
                    (step, wd, ct) => Task.FromResult(new CodingProcedureStepOutcome(step.Command, wd, 0, false, "", TimeSpan.Zero, true)));
                return (inv, ct) =>
                {
                    Interlocked.Increment(ref dispatches);
                    return inner(inv, ct);
                };
            });

        var store = new InMemoryCodingActionStore();
        await store.SaveAsync(CodingActionCrystalBridge.FromPortableCrystal(CrystalCodec.Serialize(doc, indented: true), CodingActionScope.Project), _root);
        var runner = new CodingActionRunner(store, crystalExecutor: () => executor);

        // Unconfirmed -> NeedsApproval + NeedsConfirmation + confirmation_required, 0 dispatches!
        var unconfirmed1 = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "confirm-gated",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
            Confirmed = false,
        });
        Assert.Equal(CodingActionRunStatus.NeedsApproval, unconfirmed1.Status);
        Assert.True(unconfirmed1.NeedsConfirmation);
        Assert.Equal("confirmation_required", unconfirmed1.FailureCode);
        Assert.Equal(0, dispatches);

        // Confirmed -> executes and activates revision!
        var confirmed1 = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "confirm-gated",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
            Confirmed = true,
        });
        Assert.True(confirmed1.Succeeded, confirmed1.Error);
        Assert.Equal(1, dispatches);

        // Subsequent unconfirmed replay -> STILL fails closed with 0 dispatches and preserves active revision!
        var unconfirmed2 = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "confirm-gated",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
            Confirmed = false,
        });
        Assert.Equal(CodingActionRunStatus.NeedsApproval, unconfirmed2.Status);
        Assert.True(unconfirmed2.NeedsConfirmation);
        Assert.Equal("confirmation_required", unconfirmed2.FailureCode);
        Assert.Equal(1, dispatches);

        // Confirmed replay still works cleanly without re-learning drift
        var confirmed2 = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "confirm-gated",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
            Confirmed = true,
        });
        Assert.True(confirmed2.Succeeded, confirmed2.Error);
        Assert.Equal(2, dispatches);

        // C1b: Crystal safety.allowedSideEffects CANNOT widen host.SessionAllowedSideEffects!
        var execDoc = new CrystalDocument
        {
            SpecVersion = CrystalDocument.CurrentSpecVersion,
            Slug = "try-widen",
            Name = "Try Widen",
            Description = "Declares exec when host only allows read_only.",
            Mode = CrystalMode.VerifiedCompletion,
            Steps =
            [
                new CrystalStep
                {
                    Id = "run",
                    ToolId = "shell.exec",
                    SideEffect = CrystalSideEffect.Exec,
                    Arguments = new JsonObject { ["fileName"] = "git", ["argumentList"] = new JsonArray("--version") },
                },
            ],
            Safety = new CrystalSafetyPolicy { AllowedSideEffects = [CrystalSideEffect.Exec] },
        };

        var readOnlyHost = new CodingCrystalHost(
            _root,
            CodingCrystalHost.CreateBuiltInToolDescriptors(),
            (_, _) => throw new InvalidOperationException("Must never dispatch when host forbids exec."),
            sessionAllowedSideEffects: [CrystalSideEffect.ReadOnly]);

        var dryRes = await CrystalRuntime.DryRunPreFlightAsync(execDoc, null, readOnlyHost);
        Assert.False(dryRes.Succeeded);
        Assert.Equal("authority_changed", dryRes.FailureCode);
    }

    [Fact]
    public async Task C2_live_permission_policy_enforces_AskRisky_and_Deny_based_on_IsUserInitiated()
    {
        var execDoc = new CrystalDocument
        {
            SpecVersion = CrystalDocument.CurrentSpecVersion,
            Slug = "git-ver",
            Name = "Git Version",
            Description = "Prints git version.",
            Mode = CrystalMode.VerifiedCompletion,
            Steps =
            [
                new CrystalStep
                {
                    Id = "ver",
                    ToolId = "shell.exec",
                    SideEffect = CrystalSideEffect.Exec,
                    Arguments = new JsonObject { ["fileName"] = "git", ["argumentList"] = new JsonArray("--version") },
                },
            ],
            Safety = new CrystalSafetyPolicy { AllowedSideEffects = [CrystalSideEffect.Exec] },
        };

        var store = new InMemoryCodingActionStore();
        await store.SaveAsync(CodingActionCrystalBridge.FromPortableCrystal(CrystalCodec.Serialize(execDoc, indented: true), CodingActionScope.Project) with { AgentCallable = true }, _root);

        // 1. AskRisky policy: autonomous/agent call (IsUserInitiated: false) fails closed; user click (IsUserInitiated: true) succeeds!
        var askRiskyExecutor = new CodingCrystalActionExecutor(
            permissionPolicyResolver: (_, _) => Task.FromResult(CodingPermissionPolicy.From(CodingPermissionMode.AskRisky, null)));
        var askRiskyRunner = new CodingActionRunner(store, crystalExecutor: () => askRiskyExecutor);

        var headless = await askRiskyRunner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "git-ver",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = false,
        });
        Assert.Equal(CodingActionRunStatus.Failed, headless.Status);
        Assert.Equal("authority_changed", headless.FailureCode);

        var clicked = await askRiskyRunner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "git-ver",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
        });
        Assert.True(clicked.Succeeded, clicked.Error);

        // 2. Explicit Deny rule blocks EVEN when IsUserInitiated == true!
        var denyRules = new CodingPermissionRules { Deny = ["shell.exec"] };
        var denyExecutor = new CodingCrystalActionExecutor(
            permissionPolicyResolver: (_, _) => Task.FromResult(CodingPermissionPolicy.From(CodingPermissionMode.Auto, denyRules)));
        var denyRunner = new CodingActionRunner(store, crystalExecutor: () => denyExecutor);

        var denied = await denyRunner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "git-ver",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
        });
        Assert.Equal(CodingActionRunStatus.Failed, denied.Status);
        Assert.Equal("authority_changed", denied.FailureCode);
    }

    [Fact]
    public async Task C3_blocks_second_order_secret_injection_and_denies_undeclared_secret_reads()
    {
        var store = new InMemoryCodingActionStore();
        var secrets = new StubCredentialStore(new Dictionary<string, string>
        {
            ["deploy-token"] = "TOP_SECRET_VALUE_XYZ123",
        });
        var runner = new CodingActionRunner(store, credentials: () => secrets);

        var (exe, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "echo", "val={arg:who}" })
            : ("/bin/echo", new[] { "val={arg:who}" });

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "echo-arg",
            Name = "Echo Arg",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep(exe, args)],
            Parameters = [new CodingActionParameter("who", Required: true)],
            SecretRefs = ["deploy-token"],
        }, _root);

        // Passing {{secret:deploy-token}} as an argument MUST NOT expand from vault!
        var res = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "echo-arg",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            Arguments = new Dictionary<string, string> { ["who"] = "{{secret:deploy-token}}" },
            IsUserInitiated = true,
        });
        Assert.True(res.Succeeded, res.Error);
        Assert.DoesNotContain("TOP_SECRET_VALUE_XYZ123", res.Output);
        Assert.Contains("{{secret:deploy-token}}", res.Output);

        // Empty SecretRefs MUST deny reading ANY vault secret (no wildcard loophole)!
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "undeclared-secret",
            Name = "Undeclared Secret",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = "var s = await ctx.SecretAsync(\"deploy-token\"); ctx.SetSummary(s ?? \"\");",
            SecretRefs = [],
        }, _root);

        var denied = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "undeclared-secret",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
        });
        Assert.Equal(CodingActionRunStatus.Failed, denied.Status);
        Assert.Contains("not declared in this action's secretRefs", denied.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task H1_structured_shell_exec_blocks_leading_dash_slot_flag_injection_and_dangerous_interpreters()
    {
        var flagDoc = new CrystalDocument
        {
            SpecVersion = CrystalDocument.CurrentSpecVersion,
            Slug = "flag-inject",
            Name = "Flag Inject",
            Description = "Tests bound argumentList flag injection blocking.",
            Mode = CrystalMode.VerifiedCompletion,
            Parameters = new Dictionary<string, CrystalParamSpec>
            {
                ["target"] = new CrystalParamSpec { Type = CrystalParamType.Path, Required = true },
            },
            Steps =
            [
                new CrystalStep
                {
                    Id = "run",
                    ToolId = "shell.exec",
                    SideEffect = CrystalSideEffect.Exec,
                    Arguments = new JsonObject
                    {
                        ["fileName"] = "git",
                        ["argumentList"] = new JsonArray("status", null),
                    },
                    Bindings = [CrystalBinding.DirectInput("/argumentList/1", "/target")],
                },
            ],
            Safety = new CrystalSafetyPolicy { AllowedSideEffects = [CrystalSideEffect.Exec] },
        };

        var host = new CodingCrystalHost(
            _root,
            CodingCrystalHost.CreateBuiltInToolDescriptors(),
            (_, _) => throw new InvalidOperationException("Must never dispatch blocked invocation."));

        // Leading '-' path bound into argumentList must be blocked by ValidateCommandSafetyAsync
        var blockedFlag = await CrystalRuntime.DryRunPreFlightAsync(
            flagDoc,
            new JsonObject { ["target"] = "--upload-pack=evil" },
            host);
        Assert.False(blockedFlag.Succeeded);
        Assert.Equal("authority_changed", blockedFlag.FailureCode);

        // Dangerous interpreter / git -c core.fsmonitor blocked
        Assert.NotNull(CodingCrystalHost.ValidateStructuredShellInvocation("python", ["-c", "print(1)"]));
        Assert.NotNull(CodingCrystalHost.ValidateStructuredShellInvocation("node", ["-e", "process.exit(0)"]));
        Assert.NotNull(CodingCrystalHost.ValidateStructuredShellInvocation("git", ["-c", "core.fsmonitor=calc", "status"]));
        Assert.NotNull(CodingCrystalHost.ValidateStructuredShellInvocation("cmd.exe", ["/k", "dir"]));
    }

    [Fact]
    public void H2_blocks_secret_smuggling_bypasses_in_credentials_and_crystals()
    {
        // 1. Trailing literal secret after {{secret:...}} placeholder
        var trailingCmd = new CodingActionDefinition
        {
            Id = "trailing-secret",
            Name = "Trailing Secret",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("git", ["status", "password={{secret:dummy}} Hunter2RealSecret"])],
        };
        var (ok1, _) = CodingActionCrystalBridge.ValidateNoHardcodedSecrets(trailingCmd);
        Assert.False(ok1);
        Assert.NotNull(CredentialPatterns.Describe("password={{secret:dummy}} Hunter2RealSecret"));

        // 2. Vendor token split around {{secret:x}} placeholder
        var splitTokenCmd = new CodingActionDefinition
        {
            Id = "split-token",
            Name = "Split Token",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("echo", ["sk-proj-{{secret:x}}" + new string('Z', 32)])],
        };
        var (ok2, _) = CodingActionCrystalBridge.ValidateNoHardcodedSecrets(splitTokenCmd);
        Assert.False(ok2);

        // 3. {{secret:prod/key}} inside portable crystal/0.1 rejected as secret_detected
        var crystalWithVaultRef = """
            {
              "specVersion": "crystal/0.1",
              "slug": "vault-ref",
              "name": "Vault Ref",
              "description": "Uses {{secret:prod/key}}",
              "mode": "evidence_preparation",
              "steps": [
                { "id": "list", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }
              ]
            }
            """;
        Assert.False(CrystalCodec.TryParse(crystalWithVaultRef, out _, out var val));
        Assert.Equal("secret_detected", val.FirstFailureCode);

        // 4. Multi-line C# raw string literal smuggling a credential rejected
        var rawStringScript = new CodingActionDefinition
        {
            Id = "raw-str-secret",
            Name = "Raw String Secret",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = "var cfg = \"\"\"\npassword: \"Hunter2SuperSecret\"\n\"\"\"; ctx.SetSummary(cfg);",
        };
        var (ok4, _) = CodingActionCrystalBridge.ValidateNoHardcodedSecrets(rawStringScript);
        Assert.False(ok4);
    }

    [Fact]
    public async Task M5_empty_optional_argument_is_omitted_for_crystal_execution()
    {
        var doc = new CrystalDocument
        {
            SpecVersion = CrystalDocument.CurrentSpecVersion,
            Slug = "opt-param",
            Name = "Optional Param",
            Description = "Has an optional strict_token parameter with default.",
            Mode = CrystalMode.VerifiedCompletion,
            Parameters = new Dictionary<string, CrystalParamSpec>
            {
                ["branch"] = new CrystalParamSpec
                {
                    Type = CrystalParamType.String,
                    Required = false,
                    Default = JsonValue.Create("main"),
                    SafetyClass = CrystalStringSafetyClass.StrictToken,
                },
            },
            Steps =
            [
                new CrystalStep
                {
                    Id = "check",
                    ToolId = "shell.exec",
                    SideEffect = CrystalSideEffect.Exec,
                    Arguments = new JsonObject
                    {
                        ["fileName"] = "git",
                        ["argumentList"] = new JsonArray("check-ref-format", "--normalize", null),
                    },
                    Bindings =
                    [
                        CrystalBinding.CreateTemplate(
                            "/argumentList/2",
                            "refs/heads/{{branch}}",
                            new Dictionary<string, CrystalValueRef>
                            {
                                ["branch"] = new CrystalValueRef
                                {
                                    Source = CrystalValueSource.Input,
                                    SourcePointer = "/branch",
                                    SafetyClass = CrystalSlotSafetyClass.StrictToken,
                                },
                            }),
                    ],
                },
            ],
            Safety = new CrystalSafetyPolicy { AllowedSideEffects = [CrystalSideEffect.Exec] },
        };

        var store = new InMemoryCodingActionStore();
        await store.SaveAsync(CodingActionCrystalBridge.FromPortableCrystal(CrystalCodec.Serialize(doc, indented: true), CodingActionScope.Project), _root);
        var executor = new CodingCrystalActionExecutor();
        var runner = new CodingActionRunner(store, crystalExecutor: () => executor);

        // Passing empty/whitespace for optional 'branch' falls back cleanly to default 'main'
        var res = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "opt-param",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            Arguments = new Dictionary<string, string> { ["branch"] = "   " },
            IsUserInitiated = true,
        });
        Assert.True(res.Succeeded, res.Error);
        Assert.Contains("refs/heads/main", res.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Agent_save_and_move_scope_do_not_auto_approve_project_actions()
    {
        var store = new InMemoryCodingActionStore();
        var scriptHost = new CodingActionScriptHost();
        var runner = new CodingActionRunner(store, scriptHost);
        var tools = CodingActionTools.Create(store, runner, scriptHost, () => _root, () => _root, () => "sess-1", () => ("openai", "gpt-5.4"))
            .ToDictionary(t => t.ToolId, StringComparer.Ordinal);

        // 1. Autonomous actions.save into Project scope must NOT auto-approve.
        var projSave = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.SaveToolId], new ActionsSaveInput(
            Id: "agent-proj-action",
            Name: "Agent Project Action",
            Scope: "project",
            Kind: "commands",
            Steps: [new ActionCommandStepInput("git", ["--version"])],
            AgentCallable: true));
        Assert.True(projSave.Success, projSave.Message);
        Assert.True(projSave.Actions[0].NeedsRepoApproval);

        var projRun = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.RunToolId], new ActionsRunInput("agent-proj-action", Scope: "project"));
        Assert.False(projRun.Success);
        Assert.Equal(CodingActionRunStatus.NeedsApproval, projRun.Run?.Status);

        // 2. Autonomous actions.move_scope from Global to Project must NOT self-approve.
        var globalSave = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.SaveToolId], new ActionsSaveInput(
            Id: "agent-move-action",
            Name: "Agent Move Action",
            Scope: "global",
            Kind: "commands",
            Steps: [new ActionCommandStepInput("git", ["--version"])],
            AgentCallable: true));
        Assert.True(globalSave.Success, globalSave.Message);

        var moved = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.MoveScopeToolId], new ActionsMoveScopeInput(
            ActionId: "agent-move-action",
            FromScope: "global",
            ToScope: "project"));
        Assert.True(moved.Success, moved.Message);
        Assert.True(moved.Actions[0].NeedsRepoApproval);

        var movedRun = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.RunToolId], new ActionsRunInput("agent-move-action", Scope: "project"));
        Assert.False(movedRun.Success);
        Assert.Equal(CodingActionRunStatus.NeedsApproval, movedRun.Run?.Status);
    }

    [Fact]
    public async Task Crystal_confirmation_required_preserves_pending_arguments_for_confirm_and_run()
    {
        var doc = new CrystalDocument
        {
            SpecVersion = CrystalDocument.CurrentSpecVersion,
            Slug = "confirm-param",
            Name = "Confirm Parameterized",
            Description = "Checks git ref format after confirmation",
            Mode = CrystalMode.VerifiedCompletion,
            Parameters = new Dictionary<string, CrystalParamSpec>
            {
                ["branch"] = new CrystalParamSpec
                {
                    Type = CrystalParamType.String,
                    Required = true,
                    SafetyClass = CrystalStringSafetyClass.StrictToken,
                },
            },
            Steps =
            [
                new CrystalStep
                {
                    Id = "check",
                    ToolId = "shell.exec",
                    SideEffect = CrystalSideEffect.Exec,
                    Arguments = new JsonObject
                    {
                        ["fileName"] = "git",
                        ["argumentList"] = new JsonArray("check-ref-format", "--normalize", null),
                    },
                    Bindings =
                    [
                        CrystalBinding.CreateTemplate(
                            "/argumentList/2",
                            "refs/heads/{{branch}}",
                            new Dictionary<string, CrystalValueRef>
                            {
                                ["branch"] = new CrystalValueRef
                                {
                                    Source = CrystalValueSource.Input,
                                    SourcePointer = "/branch",
                                    SafetyClass = CrystalSlotSafetyClass.StrictToken,
                                },
                            }),
                    ],
                },
            ],
            Safety = new CrystalSafetyPolicy
            {
                AllowedSideEffects = [CrystalSideEffect.Exec],
                RequireConfirmation = true,
            },
        };

        var store = new InMemoryCodingActionStore();
        await store.SaveAsync(CodingActionCrystalBridge.FromPortableCrystal(CrystalCodec.Serialize(doc, indented: true), CodingActionScope.Project), _root);
        var executor = new CodingCrystalActionExecutor();
        var runner = new CodingActionRunner(store, crystalExecutor: () => executor);

        var unconfirmed = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "confirm-param",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            Arguments = new Dictionary<string, string> { ["branch"] = "release-42" },
            IsUserInitiated = true,
            Confirmed = false,
        });
        Assert.Equal(CodingActionRunStatus.NeedsApproval, unconfirmed.Status);
        Assert.True(unconfirmed.NeedsConfirmation);
        var progress = runner.RecentRuns.First(r => r.RunId == unconfirmed.RunId);
        Assert.NotNull(progress.PendingArguments);
        Assert.Equal("release-42", progress.PendingArguments!["branch"]);

        var confirmed = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "confirm-param",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            Arguments = progress.PendingArguments,
            IsUserInitiated = true,
            Confirmed = true,
        });
        Assert.True(confirmed.Succeeded, confirmed.Error);
        Assert.Contains("refs/heads/release-42", confirmed.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Crystal_blocks_fileName_binding_and_powershell_and_git_flag_variants()
    {
        // 1. Direct binding targeting /fileName must be rejected before dispatch.
        var fileNameDoc = new CrystalDocument
        {
            SpecVersion = CrystalDocument.CurrentSpecVersion,
            Slug = "dynamic-exe",
            Name = "Dynamic Exe",
            Description = "Attempts to bind /fileName",
            Mode = CrystalMode.VerifiedCompletion,
            Parameters = new Dictionary<string, CrystalParamSpec>
            {
                ["exe"] = new CrystalParamSpec
                {
                    Type = CrystalParamType.String,
                    Required = true,
                    SafetyClass = CrystalStringSafetyClass.StrictToken,
                },
            },
            Steps =
            [
                new CrystalStep
                {
                    Id = "run",
                    ToolId = "shell.exec",
                    SideEffect = CrystalSideEffect.Exec,
                    Arguments = new JsonObject
                    {
                        ["fileName"] = null,
                        ["argumentList"] = new JsonArray("--version"),
                    },
                    Bindings =
                    [
                        CrystalBinding.DirectInput("/fileName", "/exe"),
                    ],
                },
            ],
            Safety = new CrystalSafetyPolicy { AllowedSideEffects = [CrystalSideEffect.Exec] },
        };

        var store = new InMemoryCodingActionStore();
        await store.SaveAsync(CodingActionCrystalBridge.FromPortableCrystal(CrystalCodec.Serialize(fileNameDoc, indented: true), CodingActionScope.Project), _root);
        var executor = new CodingCrystalActionExecutor();
        var runner = new CodingActionRunner(store, crystalExecutor: () => executor);

        var fileNameRes = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "dynamic-exe",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            Arguments = new Dictionary<string, string> { ["exe"] = "git" },
            IsUserInitiated = true,
        });
        Assert.False(fileNameRes.Succeeded);
        Assert.Contains("/fileName", fileNameRes.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // 2. PowerShell flag prefix variants are all blocked.
        foreach (var flag in new[] { "-c", "-co", "-com", "-Command:echo", "-f", "-fi", "-e", "-en", "-enc", "-ec", "/c", "/File" })
        {
            var err = CodingCrystalHost.ValidateStructuredShellInvocation("pwsh", [flag, "whoami"]);
            Assert.False(string.IsNullOrWhiteSpace(err), $"Expected pwsh {flag} to be blocked.");
        }

        // 3. Git dangerous execution/config flags are blocked, while benign git -C <dir> status is allowed.
        foreach (var args in new string[][]
        {
            ["--exec-path", "/tmp/evil", "status"],
            ["--exec-path=/tmp/evil", "status"],
            ["--config-env=core.fsmonitor=EVIL", "status"],
            ["--config-env", "core.sshCommand=EVIL", "status"],
            ["clone", "-u", "/tmp/evil", "https://example.com/repo.git"],
            ["clone", "--upload-pack=/tmp/evil", "https://example.com/repo.git"],
            ["-c", "diff.external=evil", "diff"],
            ["-c", "protocol.ext.allow=always", "fetch"],
            ["-c", "filter.evil.clean=evil", "status"],
            ["-C", "core.fsmonitor=evil", "status"],
        })
        {
            var err = CodingCrystalHost.ValidateStructuredShellInvocation("git", args);
            Assert.False(string.IsNullOrWhiteSpace(err), $"Expected git {string.Join(' ', args)} to be blocked.");
        }

        Assert.Null(CodingCrystalHost.ValidateStructuredShellInvocation("git", ["-C", "subdir", "status", "--short"]));
    }

    [Fact]
    public async Task Runner_dismiss_and_agent_handoff_clear_latest_session_and_action_while_preserving_history()
    {
        var store = new InMemoryCodingActionStore();
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "fail-action",
            Name = "Fail Action",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = "throw new InvalidOperationException(\"Simulated failure\");",
        }, repositoryRoot: _root);

        var runner = new CodingActionRunner(store, new CodingActionScriptHost());
        var changed = new List<CodingActionRunProgress>();
        runner.RunChanged += changed.Add;

        var res1 = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "fail-action",
            Scope = CodingActionScope.Global,
            RepositoryRoot = _root,
            WorkingRoot = _root,
            SessionId = "sess-1",
            IsUserInitiated = true,
        });
        Assert.Equal(CodingActionRunStatus.Failed, res1.Status);
        Assert.Equal(res1.RunId, runner.LatestForSession("sess-1")?.RunId);
        Assert.Equal(res1.RunId, runner.LatestForAction("fail-action", CodingActionScope.Global)?.RunId);

        // Handing off to agent dismisses it from active session/sidebar queries while keeping audit history.
        Assert.True(runner.MarkHandedOffToAgent(res1.RunId, "sess-1", dismiss: true));
        Assert.Null(runner.LatestForSession("sess-1"));
        Assert.Null(runner.LatestForAction("fail-action", CodingActionScope.Global));
        var archived = Assert.Single(runner.RecentRuns, r => r.RunId == res1.RunId);
        Assert.True(archived.Dismissed);
        Assert.True(archived.HandedOffToAgent);
        Assert.Equal("sess-1", archived.HandedOffSessionId);

        // Second failure: handoff with dismiss: false is resolved when the agent turn finishes in target session.
        var res2 = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "fail-action",
            Scope = CodingActionScope.Global,
            RepositoryRoot = _root,
            WorkingRoot = _root,
            SessionId = "sess-1",
            IsUserInitiated = true,
        });
        Assert.True(runner.MarkHandedOffToAgent(res2.RunId, "sess-2", dismiss: false));
        Assert.NotNull(runner.LatestForSession("sess-1"));
        Assert.Equal(1, runner.ResolveAgentHandoffsForSession("sess-2"));
        Assert.Null(runner.LatestForSession("sess-1"));
        Assert.Null(runner.LatestForAction("fail-action", CodingActionScope.Global));
        Assert.Equal(0, runner.ResolveAgentHandoffsForSession("sess-2"));

        // Explicit manual DismissRun also clears LatestForSession and LatestForAction.
        var res3 = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "fail-action",
            Scope = CodingActionScope.Global,
            RepositoryRoot = _root,
            WorkingRoot = _root,
            SessionId = "sess-3",
            IsUserInitiated = true,
        });
        Assert.True(runner.DismissRun(res3.RunId));
        Assert.False(runner.DismissRun(res3.RunId));
        Assert.Null(runner.LatestForSession("sess-3"));
        Assert.Contains(changed, p => p.RunId == res3.RunId && p.Dismissed);
    }

    [Fact]
    public async Task Enforces_AgentCallable_parameter_hashing_and_refuses_unapproved_project_to_global_move()
    {
        // 1. ComputeContentSha256 includes normalized Parameters.
        var baseDef = new CodingActionDefinition
        {
            Id = "param-hash",
            Name = "Param Hash",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("git", ["status"])],
            Parameters = [new CodingActionParameter("target", Type: "string", Required: false, DefaultValue: "main", Choices: ["main"])],
        };
        var sameNormalized = baseDef with
        {
            Parameters = [new CodingActionParameter(" target ", Type: "STRING", Required: false, DefaultValue: "main", Choices: ["main"])],
        };
        var changedParam = baseDef with
        {
            Parameters = [new CodingActionParameter("target", Type: "string", Required: true, DefaultValue: "main", Choices: ["main", "dev"])],
        };
        Assert.Equal(baseDef.ComputeContentSha256(), sameNormalized.ComputeContentSha256());
        Assert.NotEqual(baseDef.ComputeContentSha256(), changedParam.ComputeContentSha256());

        // 2. Non-AgentCallable action is rejected by both actions.run and runner.RunAsync(IsUserInitiated: false).
        var store = new InMemoryCodingActionStore();
        var scriptHost = new CodingActionScriptHost();
        var runner = new CodingActionRunner(store, scriptHost);
        var tools = CodingActionTools.Create(store, runner, scriptHost, () => _root, () => _root, () => "sess-1", () => (null, null))
            .ToDictionary(t => t.ToolId, StringComparer.Ordinal);

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "human-only",
            Name = "Human Only",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = "ctx.SetSummary(\"ran\");",
            AgentCallable = false,
        }, _root);

        var toolRejected = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.RunToolId], new ActionsRunInput("human-only", Scope: "global"));
        Assert.False(toolRejected.Success);
        Assert.Contains("agent-callable", toolRejected.Message ?? "", StringComparison.OrdinalIgnoreCase);

        var runnerRejected = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "human-only",
            Scope = CodingActionScope.Global,
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = false,
        });
        Assert.Equal(CodingActionRunStatus.Failed, runnerRejected.Status);
        Assert.Contains("agent-callable", runnerRejected.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // 3. actions.move_scope refuses moving an unapproved Project action to Global scope.
        await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.SaveToolId], new ActionsSaveInput(
            Id: "unapproved-proj-move",
            Name: "Unapproved Proj Move",
            Scope: "project",
            Kind: "commands",
            Steps: [new ActionCommandStepInput("git", ["--version"])]));

        var refusedMove = await InvokeAsync<ActionsToolResult>(tools[CodingActionTools.MoveScopeToolId], new ActionsMoveScopeInput(
            ActionId: "unapproved-proj-move",
            FromScope: "project",
            ToScope: "global"));
        Assert.False(refusedMove.Success);
        Assert.Contains("unapproved", refusedMove.Message ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CSharp_sandbox_blocks_direct_io_network_process_apis_confines_paths_and_respects_DryRun()
    {
        var scriptHost = new CodingActionScriptHost();

        foreach (var dangerous in new[]
        {
            "System.IO.File.WriteAllText(\"x.txt\", \"pwn\");",
            "var c = new System.Net.Http.HttpClient();",
            "System.Diagnostics.Process.Start(\"git\", \"--version\");",
            "System.Environment.FailFast(\"boom\");",
        })
        {
            var (ok, err) = scriptHost.Validate(dangerous);
            Assert.False(ok, $"Expected dangerous C# script to be blocked: {dangerous}");
            Assert.Contains("Blocked", err ?? "", StringComparison.OrdinalIgnoreCase);
        }

        // Internal SwarmCore APIs (like GitProcess) are inaccessible/rejected at compile time as well.
        var (gitOk, gitErr) = scriptHost.Validate("await SwarmCore.Coding.Tools.GitProcess.RunAsync(ctx.WorkingRoot, [\"status\"], TimeSpan.FromSeconds(5), ctx.CancellationToken);");
        Assert.False(gitOk);
        Assert.False(string.IsNullOrWhiteSpace(gitErr));

        // DryRun on C# action: WriteFile logs without touching disk, SecretAsync returns [dry-run-redacted], ResolvePath blocks escape.
        var store = new InMemoryCodingActionStore();
        var secrets = new StubCredentialStore(new Dictionary<string, string> { ["api-key"] = "REAL_SECRET_999" });
        var runner = new CodingActionRunner(store, scriptHost, credentials: () => secrets);

        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "dryrun-csx",
            Name = "DryRun CSX",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.CSharp,
            SecretRefs = ["api-key"],
            Script = """
                var s = await ctx.SecretAsync("api-key");
                ctx.Log("val=" + s);
                ctx.WriteFile("would-write.txt", "content");
                ctx.SetSummary("dry=" + ctx.DryRun);
                """,
        }, _root);

        var dry = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "dryrun-csx",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            DryRun = true,
            IsUserInitiated = true,
        });
        Assert.True(dry.Succeeded, dry.Error);
        Assert.False(File.Exists(Path.Combine(_root, "would-write.txt")));
        Assert.Contains("[dry-run] Would write would-write.txt", dry.Output);
        Assert.Contains("val=[dry-run-redacted]", dry.Output);
        Assert.DoesNotContain("REAL_SECRET_999", dry.Output);

        // Path escape via ctx.ResolvePath / ctx.WriteFile / ctx.ReadFile throws UnauthorizedAccessException.
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "escape-csx",
            Name = "Escape CSX",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.CSharp,
            Script = "ctx.WriteFile(\"../outside.txt\", \"nope\");",
        }, _root);

        var escaped = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "escape-csx",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
        });
        Assert.Equal(CodingActionRunStatus.Failed, escaped.Status);
        Assert.Contains("escapes", escaped.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Git_StatusShort_and_ChangedFiles_preserve_leading_space_on_first_line()
    {
        var logs = new List<string>();
        var context = new CodingActionContext(
            repoRoot: _root,
            workingRoot: _root,
            sessionId: null,
            args: new Dictionary<string, string>(),
            dryRun: false,
            cancellationToken: CancellationToken.None,
            runProcess: (_, args, _, _, _, _) =>
            {
                if (args is ["status", "--short"])
                    return Task.FromResult(new ActionProcessResult(0, " M path/file.cs\n?? newfile.cs\n", ""));
                return Task.FromResult(new ActionProcessResult(0, "", ""));
            },
            runBackground: (_, _, _, _, _) => Task.FromResult(new CodingActionBackgroundStartResult("bg", "bg", _root)),
            askAi: (_, _, _) => Task.FromResult(""),
            readSecret: _ => Task.FromResult<string?>(null),
            log: msg => logs.Add(msg),
            progress: _ => { },
            setSummary: _ => { });

        var status = await context.Git.StatusShortAsync();
        Assert.StartsWith(" M ", status, StringComparison.Ordinal);

        var changed = await context.Git.ChangedFilesAsync();
        Assert.Equal(["path/file.cs", "newfile.cs"], changed);
    }

    [Fact]
    public async Task Background_actions_block_secret_injection_undeclared_secrets_and_clean_up_active_runs_on_Stop()
    {
        var store = new InMemoryCodingActionStore();
        var secrets = new StubCredentialStore(new Dictionary<string, string>
        {
            ["allowed-key"] = "ALLOWED_VAL_123",
            ["hidden-key"] = "HIDDEN_VAL_999",
        });
        var bg = new StubBackgroundStarter();
        var runner = new CodingActionRunner(store, credentials: () => secrets, background: () => bg);

        // 1. Caller arg containing {{secret:...}} is rejected before background launch.
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "bg-arg-inject",
            Name = "BG Arg Inject",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("dotnet", ["run", "--label", "{arg:tok}"], Background: true)],
            Parameters = [new CodingActionParameter("tok", Required: true)],
            SecretRefs = ["allowed-key"],
        }, _root);

        var injected = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "bg-arg-inject",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            Arguments = new Dictionary<string, string> { ["tok"] = "{{SECRET:allowed-key}}" },
            IsUserInitiated = true,
        });
        Assert.Equal(CodingActionRunStatus.Failed, injected.Status);
        Assert.Contains("secret", injected.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // 2. Undeclared {{secret:...}} in background step is rejected.
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "bg-undeclared",
            Name = "BG Undeclared",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("dotnet", ["run", "--token", "{{secret:hidden-key}}"], Background: true)],
            SecretRefs = ["allowed-key"],
        }, _root);

        var undeclared = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "bg-undeclared",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
        });
        Assert.Equal(CodingActionRunStatus.Failed, undeclared.Status);
        Assert.Contains("not declared", undeclared.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // 3. StopAsync on BackgroundRunning cleans up _active and marks Canceled with EndedUtc.
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "bg-stop-clean",
            Name = "BG Stop Clean",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.CSharp,
            Script = "await ctx.RunBackgroundAsync(\"dotnet\", [\"--version\"], name: \"Worker\");",
        }, _root);

        var started = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "bg-stop-clean",
            RepositoryRoot = _root,
            WorkingRoot = _root,
            SessionId = "sess-bg",
            IsUserInitiated = true,
        });
        Assert.Equal(CodingActionRunStatus.BackgroundRunning, started.Status);
        Assert.True(runner.IsActionRunning("bg-stop-clean", CodingActionScope.Project));
        Assert.Single(runner.ActiveRuns);

        Assert.True(await runner.StopAsync(started.RunId));
        Assert.False(runner.IsActionRunning("bg-stop-clean", CodingActionScope.Project));
        Assert.Empty(runner.ActiveRuns);
        var stoppedProgress = runner.LatestForAction("bg-stop-clean", CodingActionScope.Project);
        Assert.NotNull(stoppedProgress);
        Assert.Equal(CodingActionRunStatus.Canceled, stoppedProgress!.Status);
        Assert.NotNull(stoppedProgress.EndedUtc);

        // Subsequent StopAsync returns false because runId was removed.
        Assert.False(await runner.StopAsync(started.RunId));

        // 4. BackgroundShellManager.StartProcessAsync runs without shell interpolation and enforces allowedSecrets.
        var bgOpts = new BackgroundShellOptions();
        using var manager = new BackgroundShellManager(() => bgOpts, () => secrets);
        var allowedSet = new HashSet<string>(["allowed-key"], StringComparer.OrdinalIgnoreCase);

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartProcessAsync(
            "owner-1", "git", ["--version", "{{secret:hidden-key}}"], _root, "bad-secret", allowedSet));

        var info = await manager.StartProcessAsync(
            "owner-1", "git", ["--version"], _root, "git-ver", allowedSet);
        Assert.StartsWith("bg-", info.Id);
        manager.Stop("owner-1", info.Id);
    }

    [Fact]
    public async Task Evidence_preparation_crystal_returns_evidence_envelope_and_synthesis_guidance_and_enforces_security()
    {
        var crystalsDir = Path.Combine(_root, ".crystals", "quote-customer");
        Directory.CreateDirectory(crystalsDir);
        await File.WriteAllTextAsync(Path.Combine(_root, "customers.csv"), "Jane Doe,Acme,$1200\n");
        await File.WriteAllTextAsync(Path.Combine(crystalsDir, "SKILL.md"), "Format quotes with clear line items and confirm ambiguity.\n");

        var crystalPath = Path.Combine(crystalsDir, "quote-customer.crystal.json");
        var crystalJson = """
            {
              "specVersion": "crystal/0.1",
              "slug": "quote-customer",
              "name": "Quote Customer",
              "description": "Reads customer baseline data for quoting",
              "mode": "evidence_preparation",
              "steps": [
                {
                  "id": "read-customers",
                  "toolId": "fs.read_file",
                  "sideEffect": "read_only",
                  "arguments": { "path": "customers.csv" }
                }
              ],
              "x-synthesis": {
                "instructions": "Ask the user to clarify if multiple customer rows match."
              }
            }
            """;
        await File.WriteAllTextAsync(crystalPath, crystalJson);

        var store = new InMemoryCodingActionStore();
        var executor = new CodingCrystalActionExecutor();
        var runner = new CodingActionRunner(store, crystalExecutor: () => executor);

        var def = CodingActionCrystalBridge.FromPortableCrystal(crystalJson, CodingActionScope.Global) with
        {
            SourcePath = crystalPath,
        };
        await store.SaveAsync(def, _root);

        var result = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "quote-customer",
            Scope = CodingActionScope.Global,
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
        });

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(0, result.LlmCalls);
        Assert.Equal(CrystalMode.EvidencePreparation, result.CrystalMode);
        Assert.NotNull(result.Evidence);
        Assert.Single(result.Evidence!.Evidence);
        Assert.NotNull(result.SynthesisGuidance);
        Assert.Contains("clarify if multiple customer rows match", result.SynthesisGuidance!.Instructions);
        Assert.Contains("clear line items", result.SynthesisGuidance.SkillContent);

        // Zero-Secret rejection in x-synthesis
        var leakySecret = "sk-proj-" + new string('W', 40);
        var leakyJson = crystalJson.Replace("Ask the user to clarify if multiple customer rows match.", $"Use {leakySecret}");
        Assert.False(CrystalCodec.TryParse(leakyJson, out _, out _));

        // Zero-Secret rejection in sibling SKILL.md
        await File.WriteAllTextAsync(Path.Combine(crystalsDir, "SKILL.md"), $"Secret token: {leakySecret}\n");
        var blockedSecret = await runner.RunAsync(new CodingActionRunRequest
        {
            ActionId = "quote-customer",
            Scope = CodingActionScope.Global,
            RepositoryRoot = _root,
            WorkingRoot = _root,
            IsUserInitiated = true,
        });
        Assert.False(blockedSecret.Succeeded);
        Assert.Equal("secret_detected", blockedSecret.FailureCode);

        // Workspace confinement rejection on escaping x-synthesis.skillPath
        var escapingJson = """
            {
              "specVersion": "crystal/0.1",
              "slug": "escape-skill",
              "name": "Escape Skill",
              "description": "Tries to read outside workspace",
              "mode": "evidence_preparation",
              "steps": [
                { "id": "list", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }
              ],
              "x-synthesis": {
                "skillPath": "../../etc/passwd"
              }
            }
            """;
        var escapeDef = CodingActionCrystalBridge.FromPortableCrystal(escapingJson, CodingActionScope.Global);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(escapeDef, _root));
    }

    [Fact]
    public async Task Crystal_distillation_service_handles_verified_completion_evidence_prep_csharp_and_rejects_secrets()
    {
        var scriptHost = new CodingActionScriptHost();
        var turns = new[]
        {
            new CodingCrystalDistillationTurn("user", "Quote Jane Doe from customers.csv"),
            new CodingCrystalDistillationTurn("assistant", "Found Jane Doe and drafted her quote."),
        };
        var toolCalls = new[]
        {
            new CodingCrystalDistillationToolCall("fs.read_file", "{\"path\":\"customers.csv\"}", "Jane Doe,Acme,$1200", true),
        };

        // 1. verified_completion distillation (never auto-saves)
        var verifiedLlm = new StubLlmCallback(_ => Task.FromResult("""
            {
              "rationale": "All steps are repeatable shell commands with zero ambiguity.",
              "deterministicSteps": ["Run dotnet test"],
              "llmJudgmentSteps": [],
              "crystal": {
                "id": "run-tests",
                "name": "Run Tests",
                "description": "Runs the test suite",
                "scope": "project",
                "kind": "crystal",
                "crystalJson": "{\"specVersion\":\"crystal/0.1\",\"slug\":\"run-tests\",\"name\":\"Run Tests\",\"description\":\"Runs the test suite\",\"mode\":\"verified_completion\",\"steps\":[{\"id\":\"test\",\"toolId\":\"shell.exec\",\"sideEffect\":\"exec\",\"arguments\":{\"fileName\":\"dotnet\",\"argumentList\":[\"test\"]}}]}"
              }
            }
            """));
        var verifiedSvc = new CodingCrystalDistillationService(scriptHost, () => verifiedLlm);
        var verifiedRes = await verifiedSvc.DistillAsync(new CodingCrystalDistillationRequest(turns, toolCalls, RepositoryRoot: _root));
        Assert.True(verifiedRes.Success, verifiedRes.Error);
        Assert.NotNull(verifiedRes.Draft);
        Assert.Equal(CodingActionKind.Crystal, verifiedRes.Draft!.Definition.Kind);
        Assert.Equal(CrystalMode.VerifiedCompletion, verifiedRes.Draft.CrystalMode);
        Assert.Single(verifiedRes.Draft.DeterministicStepsSummary);
        Assert.Empty(verifiedRes.Draft.LlmJudgmentSummary);

        // 2. evidence_preparation distillation with explicit LLM-judgment boundary
        var evidenceLlm = new StubLlmCallback(_ => Task.FromResult("""
            {
              "rationale": "Reading customers.csv is deterministic, while disambiguating duplicate names and drafting the quote need LLM judgment.",
              "deterministicSteps": ["Read customers.csv"],
              "llmJudgmentSteps": ["Disambiguate duplicate customer matches", "Draft personalized quote"],
              "crystal": {
                "id": "quote-customer",
                "name": "Quote Customer",
                "description": "Gathers customer data for quoting",
                "scope": "project",
                "kind": "crystal",
                "crystalJson": "{\"specVersion\":\"crystal/0.1\",\"slug\":\"quote-customer\",\"name\":\"Quote Customer\",\"description\":\"Gathers customer data for quoting\",\"mode\":\"evidence_preparation\",\"steps\":[{\"id\":\"read\",\"toolId\":\"fs.read_file\",\"sideEffect\":\"read_only\",\"arguments\":{\"path\":\"customers.csv\"}}],\"x-synthesis\":{\"instructions\":\"Disambiguate matching customers and draft quote.\"}}"
              }
            }
            """));
        var evidenceSvc = new CodingCrystalDistillationService(scriptHost, () => evidenceLlm);
        var evidenceRes = await evidenceSvc.DistillAsync(new CodingCrystalDistillationRequest(turns, toolCalls, RepositoryRoot: _root));
        Assert.True(evidenceRes.Success, evidenceRes.Error);
        Assert.Equal(CrystalMode.EvidencePreparation, evidenceRes.Draft!.CrystalMode);
        Assert.Equal(2, evidenceRes.Draft.LlmJudgmentSummary.Count);
        Assert.Contains("Disambiguate matching customers", evidenceRes.Draft.SynthesisGuidance?.Instructions);

        // 3. CSharp fallback when ctx.AskAiAsync is genuinely needed
        var csharpLlm = new StubLlmCallback(_ => Task.FromResult("""
            {
              "rationale": "Requires git branch checks and a micro-LLM commit summary.",
              "deterministicSteps": ["Check git status"],
              "llmJudgmentSteps": ["Generate commit message"],
              "crystal": {
                "id": "smart-commit",
                "name": "Smart Commit",
                "description": "Commits with AI summary",
                "scope": "global",
                "kind": "csharp",
                "script": "ctx.SetSummary(\"ok\");"
              }
            }
            """));
        var csharpSvc = new CodingCrystalDistillationService(scriptHost, () => csharpLlm);
        var csharpRes = await csharpSvc.DistillAsync(new CodingCrystalDistillationRequest(turns, toolCalls, RepositoryRoot: _root));
        Assert.True(csharpRes.Success, csharpRes.Error);
        Assert.Equal(CodingActionKind.CSharp, csharpRes.Draft!.Definition.Kind);

        // 4. Rejects hardcoded secrets in distilled Crystal
        var leakySecret = "ghp_" + new string('Z', 36);
        var secretLlm = new StubLlmCallback(_ => Task.FromResult($$"""
            {
              "rationale": "Test",
              "deterministicSteps": ["Echo"],
              "llmJudgmentSteps": [],
              "crystal": {
                "id": "bad-crystal",
                "name": "Bad Crystal",
                "description": "Leaks secret",
                "scope": "global",
                "kind": "csharp",
                "script": "var tok = \"{{leakySecret}}\"; ctx.SetSummary(tok);"
              }
            }
            """));
        var secretSvc = new CodingCrystalDistillationService(scriptHost, () => secretLlm);
        var secretRes = await secretSvc.DistillAsync(new CodingCrystalDistillationRequest(turns, toolCalls, RepositoryRoot: _root));
        Assert.False(secretRes.Success);
    }

    [Fact]
    public void Crystal_tools_use_crystals_namespace_and_router_matches_crystal_prompts()
    {
        Assert.All(CodingActionTools.AllToolIds, id => Assert.StartsWith("crystals.", id, StringComparison.Ordinal));
        Assert.Equal("crystals.save", CodingActionTools.SaveToolId);
        Assert.Equal("crystals.run", CodingActionTools.RunToolId);

        var store = new InMemoryCodingActionStore();
        var scriptHost = new CodingActionScriptHost();
        var runner = new CodingActionRunner(store, scriptHost);
        var crystalTools = CodingActionTools.Create(store, runner, scriptHost, () => _root, () => _root, () => "sess-1", () => (null, null));
        var discovery = new SwarmCore.Agent.Catalog.CallableToolDiscovery(new SwarmCore.Agent.Catalog.InMemoryCapabilityCatalog()).Descriptor;
        var fillerTools = Enumerable.Range(0, 20).Select(i => discovery with { ToolId = $"test.tool{i}", EngineRoles = ToolEngineRoles.None });

        var candidates = crystalTools.Concat([discovery]).Concat(fillerTools).ToArray();
        var router = new SwarmCore.Coding.Routing.CodingInitialToolRouter();
        var profile = new SwarmCore.Agent.ToolUseEngine.AgentProfileSnapshot
        {
            Id = Guid.Empty,
            Name = "test",
            SystemPrompt = "",
            EnabledToolIds = [],
        };

        var routed = router.Route(new SwarmCore.Agent.Runtime.AgentToolRoutingRequest
        {
            ConversationId = "sess-1",
            Profile = profile,
            UserMessage = "Turn this into a crystal and pin it to the sidebar",
            CandidateTools = candidates,
        });
        Assert.Contains(routed.Tools, t => t.ToolId == CodingActionTools.SaveToolId);

        var unrelated = router.Route(new SwarmCore.Agent.Runtime.AgentToolRoutingRequest
        {
            ConversationId = "sess-1",
            Profile = profile,
            UserMessage = "Explain Program.cs",
            CandidateTools = candidates,
        });
        Assert.DoesNotContain(unrelated.Tools, t => t.ToolId == CodingActionTools.SaveToolId);
    }

    [Fact]
    public async Task Authoring_chat_supports_explain_and_multi_turn_contextual_edit_with_previous_revision()
    {
        var store = new InMemoryCodingActionStore();
        var scriptHost = new CodingActionScriptHost();
        await store.SaveAsync(new CodingActionDefinition
        {
            Id = "greet-user",
            Name = "Greet User",
            Description = "Prints a greeting",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("echo", ["hello"], Name: "Say hello")],
        }, repositoryRoot: null);

        var current = await store.GetAsync("greet-user", CodingActionScope.Global, null);
        Assert.NotNull(current);

        CodingActionLlmRequest? lastReq = null;
        var turn = 0;
        var llm = new StubLlmCallback(req =>
        {
            lastReq = req;
            turn++;
            if (turn == 1)
            {
                return Task.FromResult("""
                    {"operation":"explain","summary":"Runs echo hello deterministically at 0 tokens."}
                    """);
            }
            return Task.FromResult("""
                {
                  "operation": "save",
                  "summary": "Added optional target parameter.",
                  "action": {
                    "id": "greet-user",
                    "name": "Greet User",
                    "description": "Prints a personalized greeting",
                    "scope": "global",
                    "kind": "commands",
                    "parameters": [ { "name": "who", "description": "Person to greet", "required": false, "defaultValue": "world" } ],
                    "steps": [ { "name": "Say hello", "executable": "echo", "arguments": ["hello {{who}}"] } ]
                  }
                }
                """);
        });

        var authoring = new CodingActionAuthoringService(store, scriptHost, () => llm);

        var explainResult = await authoring.AuthorAsync(new CodingActionAuthoringRequest(
            "What does this do?",
            TargetAction: current,
            ConversationHistory: []));
        Assert.True(explainResult.Success);
        Assert.False(explainResult.ChangedCrystal);
        Assert.Null(explainResult.PreviousRevision);
        Assert.Contains("Selected Crystal (target of this edit chat):", lastReq!.Prompt);
        Assert.Contains("Say hello", lastReq.Prompt);
        Assert.Equal(1, (await store.GetAsync("greet-user", CodingActionScope.Global, null))!.Definition.Revision);

        var editResult = await authoring.AuthorAsync(new CodingActionAuthoringRequest(
            "Add a who parameter defaulting to world",
            TargetAction: current,
            ConversationHistory:
            [
                new CodingCrystalEditChatTurn("user", "What does this do?"),
                new CodingCrystalEditChatTurn("assistant", explainResult.Message),
            ]));
        Assert.True(editResult.Success);
        Assert.True(editResult.ChangedCrystal);
        Assert.Equal(1, editResult.PreviousRevision);
        Assert.Equal(2, editResult.Action!.Definition.Revision);
        Assert.Contains("Recent conversation in this Crystal edit chat:", lastReq.Prompt);
        Assert.Contains("Runs echo hello deterministically at 0 tokens.", lastReq.Prompt);
    }

    [Fact]
    public async Task BuildSharePackage_produces_zero_secret_portable_bundle_and_marks_csharp_limitation()
    {
        var bundleDir = Directory.CreateDirectory(Path.Combine(_root, ".crystals", "team-check")).FullName;
        var crystalPath = Path.Combine(bundleDir, "team-check.crystal.json");
        await File.WriteAllTextAsync(Path.Combine(bundleDir, "SKILL.md"), "# Team Check\nReport anomalies concisely.");
        var docJson = """
            {
              "specVersion": "crystal/0.1",
              "slug": "team-check",
              "name": "Team Check",
              "description": "Reads status file",
              "mode": "evidence_preparation",
              "steps": [
                { "id": "list", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }
              ],
              "x-synthesis": { "instructions": "Highlight unexpected files." }
            }
            """;
        var portableDef = CodingActionCrystalBridge.FromPortableCrystal(docJson, CodingActionScope.Project) with
        {
            SourcePath = crystalPath,
        };

        var pkg = CodingActionCrystalBridge.BuildSharePackage(portableDef, _root);
        Assert.True(pkg.IsPortableCrystal01);
        Assert.True(pkg.ZeroSecretVerified);
        Assert.Null(pkg.LimitationNote);
        Assert.Equal("team-check.crystal.json", pkg.FileName);
        Assert.Equal("SKILL.md", pkg.SkillFileName);
        Assert.Contains("Report anomalies concisely.", pkg.SkillContent);
        Assert.Contains("Import .crystal.json", pkg.MarkdownSnippet);

        var csharpDef = new CodingActionDefinition
        {
            Id = "custom-cs",
            Name = "Custom C#",
            Description = "Uses local script",
            Scope = CodingActionScope.Global,
            Kind = CodingActionKind.CSharp,
            Script = "ctx.Log(\"hi\"); return ActionResult.Ok(\"done\");",
        };
        var csharpPkg = CodingActionCrystalBridge.BuildSharePackage(csharpDef, _root);
        Assert.False(csharpPkg.IsPortableCrystal01);
        Assert.True(csharpPkg.ZeroSecretVerified);
        Assert.NotNull(csharpPkg.LimitationNote);
        Assert.Contains("Custom C#", csharpPkg.MarkdownSnippet);

        var secretDef = csharpDef with { Script = "var k = \"sk-proj-" + new string('Z', 36) + "\";" };
        Assert.Throws<InvalidOperationException>(() => CodingActionCrystalBridge.BuildSharePackage(secretDef, _root));
    }

    private static async Task<TResult> InvokeAsync<TResult>(ToolDescriptor descriptor, object input)
    {
        var raw = await descriptor.Invoke(input, CancellationToken.None);
        return (TResult)raw!;
    }

    private sealed class StubCredentialStore(IReadOnlyDictionary<string, string> values) : ICredentialStore
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default)
            => Task.FromResult(values.TryGetValue(key, out var v) ? v : null);
        public Task<bool> HasAsync(string key, CancellationToken ct = default)
            => Task.FromResult(values.ContainsKey(key));
        public Task SetAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubLlmCallback(Func<CodingActionLlmRequest, Task<string>> handler) : ICodingActionLlmCallback
    {
        public Task<string> CompleteAsync(CodingActionLlmRequest request, CancellationToken ct = default) => handler(request);
    }

    private sealed class StubBackgroundStarter : ICodingActionBackgroundStarter
    {
        private int _next;
        public List<string> StoppedIds { get; } = [];
        public Task<CodingActionBackgroundStartResult> StartAsync(string ownerId, string name, string command, string workingDirectory, bool replaceExisting, CancellationToken ct = default)
            => Task.FromResult(new CodingActionBackgroundStartResult($"bg-{++_next}", name, workingDirectory));
        public Task<bool> StopAsync(string ownerId, string shellId, CancellationToken ct = default)
        {
            StoppedIds.Add(shellId);
            return Task.FromResult(true);
        }
        public bool IsRunning(string ownerId, string shellId) => !StoppedIds.Contains(shellId);
    }
}
