using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Projects;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed partial class TaskCommandControlTests
{
    [WindowsFact]
    public async Task Checkout_preparation_runs_real_reviewed_node_build_test_and_replays_after_reopen()
    {
        var (root, catalog, services, original) = await ProjectCommandsAsync(git: true);
        await using var provider = services;
        var node = EditorCommandResolver.FindOnPath("node", EditorEnvironment.Current()) ?? throw new InvalidOperationException("Node is required.");
        File.WriteAllText(Path.Combine(root, "package.json"), """{"scripts":{"build":"node build.cjs","test":"node --test"}}""");
        File.WriteAllText(Path.Combine(root, "build.cjs"), """const fs=require('node:fs'); fs.mkdirSync('dist',{recursive:true}); fs.copyFileSync('source.txt','dist/value.txt');""");
        File.WriteAllText(Path.Combine(root, "suite.test.cjs"), """require('node:test')('prepared artifact',()=>require('node:assert/strict').equal(require('node:fs').readFileSync('dist/value.txt','utf8'),require('node:fs').readFileSync('source.txt','utf8')));""");
        File.WriteAllText(Path.Combine(root, "source.txt"), "first");
        File.WriteAllText(Path.Combine(root, ".gitignore"), "/dist/\n");
        File.WriteAllText(Path.Combine(root, "package-lock.json"), """{"lockfileVersion":3}""");
        var selected = new List<string>();
        TaskCommandBinding firstOwner;
        CheckoutPreparationResult learned;
        await using (original)
        {
            firstOwner = await original.CommandControl!.ReadBindingAsync();
            var commands = Assert.IsAssignableFrom<ITaskProjectCommandControl>(original.CommandControl);
            foreach (var item in (await commands.DiscoverAsync(firstOwner)).Candidates)
            {
                var revision = await commands.LoadAsync(firstOwner, item);
                var build = item.Purpose == ProjectCommandPurpose.Build;
                await commands.SaveAsync(firstOwner, revision, revision.Definition with { Executable = node,
                    Arguments = build ? ["build.cjs"] : ["--test", "--test-reporter=junit",
                        "--test-reporter-destination=" + CodingAcceptanceCommand.ReportPathPlaceholder, "suite.test.cjs"],
                    ExpectedEvidence = build ? ProjectCommandExpectedEvidence.ProcessExit : ProjectCommandExpectedEvidence.JUnit });
                selected.Add(item.Id);
            }
            var menu = await original.ReadAgentPreparationAsync(root, ".", () => true, default);
            Assert.False(menu.HasCompatibleRevision);
            Assert.Equal(2, menu.Commands.Count);
            learned = await original.RunAgentPreparationAsync(root, ".", menu.Version, selected, () => true, default);
            Assert.False(learned.Replayed);
            Assert.Equal(1, learned.Evidence.Counts!.Executed);
        }
        await using var reopened = new ConversationRunner(services, original.ConversationId);
        await reopened.LoadHistoryAsync();
        var control = Assert.IsAssignableFrom<ITaskCheckoutPreparation>(reopened.CommandControl);
        var binding = await reopened.CommandControl!.ReadBindingAsync();
        Assert.NotEqual(firstOwner.OwnerGeneration, binding.OwnerGeneration);
        var state = await control.GetPreparationAsync(binding, ".");
        Assert.Equal(learned.RevisionId, state.ActiveRevisionId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.StartPreparationAsync(firstOwner, ".", state.Version));
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.StartPreparationAsync(binding, ".", 0));
        File.WriteAllText(Path.Combine(root, "source.txt"), "second");
        // There is deliberately no model transport in this service graph. The named UI entry point must use the revision.
        var runId = await control.StartPreparationAsync(binding, ".", state.Version);
        CheckoutPreparationActivity? activity;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        do
        {
            await Task.Delay(50, timeout.Token);
            activity = await control.GetPreparationActivityAsync(binding, timeout.Token);
        } while (activity?.Phase is "checking" or "running" or "planning");
        Assert.Equal(runId, activity?.RunId);
        Assert.Equal("passed", activity!.Phase);
        Assert.True(activity.Result!.Replayed);
        Assert.Equal(learned.RevisionId, activity.Result.RevisionId);
        Assert.NotEqual(learned.Evidence.RunId, activity.Result.Evidence.RunId);
        Assert.NotEqual(learned.Evidence.Source, activity.Result.Evidence.Source);
        Assert.Equal("second", File.ReadAllText(Path.Combine(root, "dist", "value.txt")));
        File.AppendAllText(Path.Combine(root, "package-lock.json"), "\n");
        state = await control.GetPreparationAsync(binding, ".");
        Assert.False(Assert.Single(state.Revisions).Compatible);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.RollbackPreparationAsync(binding, ".", state.Version, learned.RevisionId));
        File.WriteAllText(Path.Combine(root, "package-lock.json"), """{"lockfileVersion":3}""");
        await control.RollbackPreparationAsync(binding, ".", state.Version, learned.RevisionId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.RollbackPreparationAsync(binding, ".", state.Version, learned.RevisionId));
        using (reopened.BeginTaskMaintenance()) await catalog.DeleteAsync(binding.TaskId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.StartPreparationAsync(binding, ".", state.Version));
        await reopened.DisposeAsync();
        await catalog.FinishDeletedTaskCleanupAsync(binding.TaskId, provider);
        Assert.False(Directory.Exists(Path.Combine(Paths.SessionsDirectory, binding.TaskId + ".setup-procedures")));
    }
}
