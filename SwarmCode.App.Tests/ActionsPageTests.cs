using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Services;
using SwarmCode.App.Tests.Components;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Tests;
using SwarmCore.Coding.Actions;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class ActionsPageTests
{
    [Fact]
    public async Task Build_in_chat_frames_project_action_for_open_repository_and_syncs_scope_with_tabs()
    {
        await using var scratch = TestTempDirectory.Create("code-actions-page");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        var repoRoot = Directory.CreateDirectory(Path.Combine(scratch.Path, "SwarmMarshal")).FullName;
        await using var state = new AppState(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance, new EncryptedTestKeyStore());
        await state.OpenWorkspaceAsync(repoRoot);

        await using var context = new BunitContext();
        context.Services.AddSingleton(state);

        var view = context.Render<Actions>();
        view.WaitForAssertion(() => Assert.Contains("This project · SwarmMarshal", view.Markup));

        // Select the "This project" tab and type a plain command description without mentioning "action".
        await view.FindAll("button[role=tab]").Single(b => b.TextContent.Contains("This project")).ClickAsync();
        await view.Find("input.sc-input").InputAsync(new() { Value = "Build and sign Talavine and copy it to the applications directory" });
        await view.FindAll("button").Single(b => b.TextContent.Trim() == "Build in chat").ClickAsync();

        var queued = state.ConsumePendingActionPrompt();
        Assert.NotNull(queued);
        Assert.Contains("Create a reusable project Talavine Code Action for SwarmMarshal", queued);
        Assert.Contains(".swarmcode/actions/", queued);
        Assert.Contains("Build and sign Talavine and copy it to the applications directory", queued);
        Assert.Contains(CodingActionTools.SaveToolId, queued);
        Assert.Contains("scope: \"project\"", queued);
        Assert.Contains("NOT to just run this task directly in chat", queued);

        // Switching to the Global tab switches the form scope to Global as well.
        await view.FindAll("button[role=tab]").Single(b => b.TextContent.Contains("Global")).ClickAsync();
        await view.Find("input.sc-input").InputAsync(new() { Value = "Merge current branch into master and push" });
        await view.FindAll("button").Single(b => b.TextContent.Trim() == "Build in chat").ClickAsync();

        var globalQueued = state.ConsumePendingActionPrompt();
        Assert.NotNull(globalQueued);
        Assert.Contains("Create a reusable global Talavine Code Action", globalQueued);
        Assert.Contains("scope: \"global\"", globalQueued);
    }

    [Fact]
    public async Task Edit_with_ai_enters_edit_mode_and_frames_chat_handoff_for_that_action()
    {
        await using var scratch = TestTempDirectory.Create("code-actions-edit");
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

        var view = context.Render<Actions>();
        view.WaitForAssertion(() => Assert.Contains("Build & Sign Talavine", view.Find(".sc-page").TextContent));

        var projectRow = view.FindAll(".sc-action-row").Single(r => r.TextContent.Contains("Build & Sign Talavine"));
        await projectRow.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Edit with AI").ClickAsync();

        Assert.Contains("Editing project action: Build & Sign Talavine (/build-sign-talavine)", view.Find(".sc-page").TextContent);
        Assert.Contains("Update action", view.Find(".sc-page").TextContent);

        await view.Find("input.sc-input").InputAsync(new() { Value = "Also pin it to the left sidebar" });
        await view.FindAll("button").Single(b => b.TextContent.Trim() == "Build in chat").ClickAsync();

        var queued = state.ConsumePendingActionPrompt();
        Assert.NotNull(queued);
        Assert.Contains("Update the existing project Talavine Code Action \"Build & Sign Talavine\" (`build-sign-talavine`) for SwarmMarshal", queued);
        Assert.Contains("Also pin it to the left sidebar", queued);
        Assert.Contains(CodingActionTools.SaveToolId, queued);
    }
}
