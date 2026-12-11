using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Services;
using SwarmCode.App.Tests.Components;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Tests;
using SwarmCore.Coding.Actions;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class CrystalsPageTests
{
    [Fact]
    public async Task Approving_a_crystal_shows_progress_and_stop_before_it_finishes()
    {
        await using var scratch = TestTempDirectory.Create("code-crystal-progress");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var repoRoot = Directory.CreateDirectory(Path.Combine(scratch.Path, "Project")).FullName;
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await state.OpenWorkspaceAsync(repoRoot);
        await state.ActionStore.SaveAsync(new CodingActionDefinition
        {
            Id = "wait-for-build",
            Name = "Wait for build",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.CSharp,
            Script = """
                ctx.Progress("Waiting for build output");
                await Task.Delay(TimeSpan.FromSeconds(20), ctx.CancellationToken);
                """,
        }, repoRoot, autoApproveProject: false);

        await using var context = new BunitContext();
        context.Services.AddSingleton(state);
        var view = context.Render<Crystals>();
        view.WaitForAssertion(() => Assert.Contains("Wait for build", view.Find(".sc-page").TextContent));
        var row = view.FindAll(".sc-action-row").Single(element => element.TextContent.Contains("Wait for build"));
        await view.InvokeAsync(() => row.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Run").ClickAsync());

        var pending = view.InvokeAsync(() => view.Find("[data-crystal-approve-run]").ClickAsync());
        try
        {
            view.WaitForAssertion(() =>
            {
                var card = view.Find(".sc-action-run");
                Assert.Contains("Waiting for build output", card.TextContent);
                Assert.Contains("Last activity", card.TextContent);
            }, TimeSpan.FromSeconds(8));
            await view.InvokeAsync(() => view.Find(".sc-action-run button.sess-btn--danger").ClickAsync());
            await pending;
            Assert.Contains("Wait for build was stopped.", view.Markup);
        }
        finally
        {
            await state.ActionRunner.StopByActionAsync("wait-for-build");
            await pending;
        }
    }

    [Fact]
    public async Task Build_Crystal_inspects_open_project_and_keeps_global_chat_available()
    {
        await using var scratch = TestTempDirectory.Create("code-crystals-page");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var repoRoot = Directory.CreateDirectory(Path.Combine(scratch.Path, "SwarmMarshal")).FullName;
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await state.OpenWorkspaceAsync(repoRoot);

        await using var context = new BunitContext();
        context.Services.AddSingleton(state);

        var view = context.Render<Crystals>();
        view.WaitForAssertion(() => Assert.Contains("This project · SwarmMarshal", view.Markup));

        // Select the "This project" tab and type a plain command description without mentioning "crystal".
        await view.InvokeAsync(() => view.FindAll("button[role=tab]").Single(b => b.TextContent.Contains("This project")).ClickAsync());
        await view.InvokeAsync(() => view.Find("input.sc-input").InputAsync(new() { Value = "Build and sign Talavine and copy it to the applications directory" }));
        await view.InvokeAsync(() => view.FindAll("button").Single(b => b.TextContent.Trim() == "Build Crystal").ClickAsync());

        var queued = state.ConsumePendingActionPrompt();
        Assert.NotNull(queued);
        Assert.Contains("Create a reusable project Talavine Code Crystal for SwarmMarshal", queued);
        Assert.Contains(".crystals/", queued);
        Assert.Contains("Build and sign Talavine and copy it to the applications directory", queued);
        Assert.Contains(CodingActionTools.SaveToolId, queued);
        Assert.Contains("scope: \"project\"", queued);
        Assert.Contains("NOT to just run this task directly in chat", queued);
        Assert.Contains("Bind exact commands and output paths", queued);
        Assert.DoesNotContain(await state.ActionStore.ListAsync(repoRoot), crystal => crystal.Scope == CodingActionScope.Project);

        // Switching to the Global tab switches the form scope to Global as well.
        await view.InvokeAsync(() => view.FindAll("button[role=tab]").Single(b => b.TextContent.Contains("Global")).ClickAsync());
        await view.InvokeAsync(() => view.Find("input.sc-input").InputAsync(new() { Value = "Merge current branch into master and push" }));
        await view.InvokeAsync(() => view.FindAll("button").Single(b => b.TextContent.Trim() == "Build in chat").ClickAsync());

        var globalQueued = state.ConsumePendingActionPrompt();
        Assert.NotNull(globalQueued);
        Assert.Contains("Create a reusable global Talavine Code Crystal", globalQueued);
        Assert.Contains("scope: \"global\"", globalQueued);
    }

    [Fact]
    public async Task Edit_with_ai_enters_edit_mode_and_frames_chat_handoff_for_that_crystal()
    {
        await using var scratch = TestTempDirectory.Create("code-crystals-edit");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var repoRoot = Directory.CreateDirectory(Path.Combine(scratch.Path, "SwarmMarshal")).FullName;
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await state.OpenWorkspaceAsync(repoRoot);
        await state.ActionStore.SaveAsync(new CodingActionDefinition
        {
            Id = "build-sign-talavine",
            Name = "Build & Sign Talavine",
            Description = "Builds and signs Talavine",
            Scope = CodingActionScope.Project,
            Kind = CodingActionKind.Commands,
            Steps = [new CodingActionCommandStep("bash", ["scripts/release-install-macos.sh", "talavine"])],
        }, repoRoot);

        await using var context = new BunitContext();
        context.Services.AddSingleton(state);

        var view = context.Render<Crystals>();
        view.WaitForAssertion(() => Assert.Contains("Build & Sign Talavine", view.Find(".sc-page").TextContent));

        var projectRow = view.FindAll(".sc-action-row").Single(r => r.TextContent.Contains("Build & Sign Talavine"));
        await projectRow.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Edit with AI").ClickAsync();

        Assert.Contains("Editing project Crystal: Build & Sign Talavine (/build-sign-talavine)", view.Find(".sc-page").TextContent);
        Assert.Contains("Update Crystal", view.Find(".sc-page").TextContent);

        await view.Find("input.sc-input").InputAsync(new() { Value = "Also pin it to the left sidebar" });
        await view.FindAll("button").Single(b => b.TextContent.Trim() == "Update Crystal").ClickAsync();

        var queued = state.ConsumePendingActionPrompt();
        Assert.NotNull(queued);
        Assert.Contains("Update the existing project Talavine Code Crystal \"Build & Sign Talavine\" (`build-sign-talavine`) for SwarmMarshal", queued);
        Assert.Contains("Also pin it to the left sidebar", queued);
        Assert.Contains(CodingActionTools.SaveToolId, queued);
    }

    [Fact]
    public async Task Crystals_page_uses_crystals_route_only_and_disambiguates_doc_knowledge_crystals()
    {
        var routes = typeof(Crystals)
            .GetCustomAttributes(typeof(RouteAttribute), inherit: false)
            .Cast<RouteAttribute>()
            .Select(r => r.Template)
            .ToArray();

        Assert.Contains("/crystals", routes);
        Assert.DoesNotContain("/actions", routes);

        await using var scratch = TestTempDirectory.Create("code-crystals-route");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var repoRoot = Directory.CreateDirectory(Path.Combine(scratch.Path, "Repo")).FullName;
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await state.OpenWorkspaceAsync(repoRoot);

        await using var context = new BunitContext();
        context.Services.AddSingleton(state);

        var view = context.Render<Crystals>();
        view.WaitForAssertion(() =>
        {
            var docSection = view.Find("[data-md-crystals-section]");
            Assert.Contains("Doc / Knowledge Crystals", docSection.TextContent);
            Assert.Contains("markdown-crystal/0.2", docSection.TextContent);
        });
    }

    [Fact]
    public async Task Crystals_manager_reads_details_edits_with_chat_undoes_deletes_and_shares()
    {
        await using var scratch = TestTempDirectory.Create("code-crystals-manager");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var repoRoot = Directory.CreateDirectory(Path.Combine(scratch.Path, "ManagerRepo")).FullName;
        var crystalsDir = Directory.CreateDirectory(Path.Combine(repoRoot, ".crystals", "team-audit")).FullName;
        await File.WriteAllTextAsync(Path.Combine(crystalsDir, "SKILL.md"), "# Team Audit\nSummarize warnings concisely.");

        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await state.OpenWorkspaceAsync(repoRoot);

        var portableJson = """
            {
              "specVersion": "crystal/0.1",
              "slug": "team-audit",
              "name": "Team Audit",
              "description": "Audit repo status deterministically",
              "mode": "evidence_preparation",
              "parameters": {
                "target": { "type": "string", "description": "Branch or ref", "default": "main" }
              },
              "preconditions": [
                { "kind": "env_present", "name": "AUDIT_TOKEN" }
              ],
              "steps": [
                { "id": "list-files", "toolId": "fs.list_files", "sideEffect": "read_only", "arguments": { "path": "." } }
              ],
              "x-synthesis": { "instructions": "Flag missing files cleanly.", "skillPath": ".crystals/team-audit/SKILL.md" }
            }
            """;
        var imported = await state.ImportCrystalActionAsync(portableJson, CodingActionScope.Project);
        await state.ActionStore.SaveAsync(imported.Definition with { Name = "Team Audit v1" }, repoRoot);

        var chatTurn = 0;
        state.SetAuthoringLlmOverrideForTests(new FakeAuthoringLlm(req =>
        {
            chatTurn++;
            if (chatTurn == 1)
            {
                return Task.FromResult("""
                    {"operation":"explain","summary":"This crystal checks AUDIT_TOKEN and runs fs.list_files at 0 tokens."}
                    """);
            }
            return Task.FromResult("""
                {
                  "operation": "save",
                  "summary": "Renamed to Team Audit Updated.",
                  "action": {
                    "id": "team-audit",
                    "name": "Team Audit Updated",
                    "description": "Updated audit workflow",
                    "scope": "project",
                    "kind": "crystal",
                    "crystalJson": "{\"specVersion\":\"crystal/0.1\",\"slug\":\"team-audit\",\"name\":\"Team Audit Updated\",\"description\":\"Updated audit workflow\",\"mode\":\"verified_completion\",\"steps\":[{\"id\":\"list-files\",\"toolId\":\"fs.list_files\",\"sideEffect\":\"read_only\",\"arguments\":{\"path\":\".\"}}]}"
                  }
                }
                """);
        }));

        await using var context = new BunitContext();
        context.JSInterop.Setup<bool>("swarmcode.copyText", _ => true).SetResult(true);
        context.JSInterop.Setup<bool>("swarmcode.downloadTextFile", _ => true).SetResult(true);
        context.Services.AddSingleton(state);

        var view = context.Render<Crystals>();
        view.WaitForAssertion(() => Assert.Contains("Team Audit", view.Find("[data-crystal-detail]").TextContent));

        // 1. Read view displays parameters, preconditions, steps, and sibling SKILL.md
        var row = view.Find("[data-crystal-row='team-audit']");
        await view.InvokeAsync(() => row.QuerySelector(".sc-action-row__select")!.Click());
        view.WaitForAssertion(() =>
        {
            var reader = view.Find("[data-crystal-reader]").TextContent;
            Assert.Contains("target", reader);
            Assert.Contains("AUDIT_TOKEN", reader);
            Assert.Contains("list-files", reader);
            Assert.Contains("Summarize warnings concisely.", reader);
        });

        // 2. Edit with chat: ask question (no revision change) then apply edit + undo
        await view.InvokeAsync(() => view.Find("button[data-crystal-tab='chat']").Click());
        await view.InvokeAsync(() => view.Find("textarea[data-crystal-chat-input]").InputAsync(new() { Value = "Explain how this works" }));
        await view.InvokeAsync(() => view.Find("button[data-crystal-chat-send]").ClickAsync());
        view.WaitForAssertion(() => Assert.Contains("runs fs.list_files at 0 tokens", view.Find("[data-crystal-chat-messages]").TextContent));

        await view.InvokeAsync(() => view.Find("textarea[data-crystal-chat-input]").InputAsync(new() { Value = "Rename to Team Audit Updated" }));
        await view.InvokeAsync(() => view.Find("button[data-crystal-chat-send]").ClickAsync());
        view.WaitForAssertion(() =>
        {
            Assert.Contains("Team Audit Updated", view.Find("[data-crystal-detail]").TextContent);
            Assert.Contains("Saved rev", view.Find("[data-crystal-chat-messages]").TextContent);
        });

        await view.InvokeAsync(() => view.Find("button[data-crystal-chat-undo]").ClickAsync());
        view.WaitForAssertion(() => Assert.Contains("Team Audit v1", view.Find("[data-crystal-detail]").TextContent));

        // 3. Share tab: Zero-Secret badge, Copy JSON, Download .crystal.json, Copy Markdown, Move scope
        await view.InvokeAsync(() => view.Find("button[data-crystal-tab='share']").ClickAsync());
        view.WaitForAssertion(() =>
        {
            Assert.NotNull(view.Find("[data-crystal-share-zero-secret]"));
            Assert.Contains("team-audit", view.Find("[data-actions-export-json]").TextContent);
        });

        await view.InvokeAsync(() => view.Find("button[data-crystal-share-copy-json]").ClickAsync());
        await view.InvokeAsync(() => view.Find("button[data-crystal-share-download]").ClickAsync());
        await view.InvokeAsync(() => view.Find("button[data-crystal-share-copy-markdown]").ClickAsync());
        Assert.Equal(2, context.JSInterop.Invocations["swarmcode.copyText"].Count);
        Assert.Single(context.JSInterop.Invocations["swarmcode.downloadTextFile"]);

        // 4. Delete requires two-step inline confirmation (Cancel preserves, Confirm removes)
        await view.InvokeAsync(() => view.Find("button[data-crystal-delete-btn]").Click());
        Assert.NotNull(view.Find("[data-crystal-delete-confirm]"));
        await view.InvokeAsync(() => view.Find("button[data-crystal-delete-cancel-btn]").Click());
        Assert.Empty(view.FindAll("[data-crystal-delete-confirm]"));
        Assert.NotNull(await state.GetActionAsync("team-audit", CodingActionScope.Project));

        await view.InvokeAsync(() => view.Find("button[data-crystal-delete-btn]").Click());
        await view.InvokeAsync(() => view.Find("button[data-crystal-delete-confirm-btn]").ClickAsync());
        view.WaitForAssertion(() => Assert.Empty(view.FindAll("[data-crystal-row='team-audit']")));
        Assert.Null(await state.GetActionAsync("team-audit", CodingActionScope.Project));
    }

    private sealed class FakeAuthoringLlm(Func<CodingActionLlmRequest, Task<string>> handler) : ICodingActionLlmCallback
    {
        public Task<string> CompleteAsync(CodingActionLlmRequest request, CancellationToken ct = default) => handler(request);
    }
}
