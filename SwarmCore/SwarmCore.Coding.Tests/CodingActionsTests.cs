using System.Text.Json;
using SwarmCore.Agent.Catalog;
using SwarmCore.Coding.Actions;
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
        });

        Assert.Equal(CodingActionRunStatus.Succeeded, ok.Status);
        Assert.Equal(0, ok.LlmCalls);
        Assert.Contains("hello-talavine-from-", ok.Output, StringComparison.OrdinalIgnoreCase);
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
