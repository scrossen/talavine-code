using SwarmCore.Abstractions.IO;
using SwarmCore.Coding.Agents;

namespace SwarmCode.Hosting;

/// <summary>Publishes a selected task workspace and fences later Git mutations to that catalog binding.</summary>
public sealed partial class TaskWorkspaceService(WorkspaceSessionCatalog sessions, SwarmCodeDataPaths paths)
{
    private string SnapshotScratchRoot => Path.Combine(paths.RootDirectory, "task-worktree-snapshots");
    private readonly Task _snapshotScratchRecovery = Task.Run(() =>
        ManagedScratch.Sweep(Path.Combine(paths.RootDirectory, "task-worktree-snapshots")));

    public async Task<TaskWorktreeChoices> ReadChoicesAsync(string projectPath, CancellationToken ct = default)
    {
        await _snapshotScratchRecovery.WaitAsync(ct).ConfigureAwait(false);
        var choices = await TaskWorktrees.ListAsync(projectPath, ct).ConfigureAwait(false);
        var retained = await sessions.ReconcileTaskWorktreesAsync(choices.CommonGitDirectory, null, ct).ConfigureAwait(false);
        return (await TaskWorktrees.ListAsync(projectPath, ct).ConfigureAwait(false)) with { RetainedWorktrees = retained };
    }

    public async Task<TaskWorktreeSnapshotPreview> PreviewSnapshotAsync(TaskWorktreeChoices choices, TaskBranch branch, CancellationToken ct = default)
    {
        await _snapshotScratchRecovery.WaitAsync(ct).ConfigureAwait(false);
        return await TaskWorktreeSnapshot.PreviewAsync(choices, branch, SnapshotScratchRoot, ct).ConfigureAwait(false);
    }

    public async Task<WorkspaceSessionInfo> CreateAsync(TaskWorktreeChoices choices, TaskBranch? branch, TaskCheckout? checkout,
        string? lane, string? model, bool userSelected, CancellationToken ct = default, TaskWorktreeSnapshotSelection? snapshot = null)
    {
        await _snapshotScratchRecovery.WaitAsync(ct).ConfigureAwait(false);
        if ((branch is null) == (checkout is null)) throw new ArgumentException("Choose a starting branch or an existing checkout.");
        if (snapshot is not null && branch is null) throw new ArgumentException("Include current changes when creating a new worktree.");
        var id = Guid.NewGuid().ToString("N");
        var binding = branch is not null
            ? await TaskWorktrees.PrepareNewAsync(choices, branch, paths.WorktreesDirectory, id, ct).ConfigureAwait(false)
            : await TaskWorktrees.BorrowAsync(choices, checkout!, ct).ConfigureAwait(false);
        using var captured = snapshot is not null
            ? await TaskWorktreeSnapshot.CaptureAsync(choices, branch!, snapshot, SnapshotScratchRoot, ct).ConfigureAwait(false) : null;
        if (captured is not null) binding = binding with { SnapshotOwner = TaskWorktreeSnapshotOwner.CurrentProcess() };
        TaskWorktreeSnapshot.Publication? publication = null;
        try
        {
            return await sessions.PublishTaskWorktreeAsync(id, choices.ProjectPath, lane, model, userSelected, binding,
                branch is null ? null : () => MaterializeAsync(branch), ct,
                captured is null ? null : () => publication!.VerifyAsync(ct)).ConfigureAwait(false);
        }
        catch (Exception publishError)
        {
            publication?.Dispose();
            publication = null;
            // A notification can fail after the catalog write. Verify publication before rolling back Git state.
            if (await sessions.GetAsync(id, CancellationToken.None).ConfigureAwait(false) is { } published) return published;
            try
            {
                var retained = await sessions.ReconcileTaskWorktreesAsync(binding.CommonGitDirectory, id, CancellationToken.None).ConfigureAwait(false);
                if (retained.Count > 0) throw new InvalidOperationException(string.Join(" ", retained));
            }
            catch (Exception cleanupError)
            {
                throw new InvalidOperationException($"The task could not be saved. Its checkout may still be at {binding.Worktree.Path}. {cleanupError.Message}", publishError);
            }
            throw;
        }
        finally { publication?.Dispose(); }

        async Task MaterializeAsync(TaskBranch selected)
        {
            if (captured is not null) await captured.VerifySourceAsync(choices, selected, ct).ConfigureAwait(false);
            await TaskWorktrees.MaterializeAsync(choices, selected, binding, ct).ConfigureAwait(false);
            if (captured is not null) publication = await captured.ApplyAsync(binding, ct).ConfigureAwait(false);
        }
    }

    public async Task<TaskWorktreeReview> ReviewAsync(string id, TaskWorktreeBinding expected, CancellationToken ct = default)
    {
        await CheckBindingAsync(id, expected, ct).ConfigureAwait(false);
        if (await sessions.ReconcileTaskIntegrationAsync(expected, ct).ConfigureAwait(false) is { } interrupted)
            throw new InvalidOperationException(interrupted);
        return await TaskWorktrees.ReviewAsync(expected, ct).ConfigureAwait(false);
    }

    public async Task<string> ReadWorkingRootAsync(string id, TaskWorktreeBinding expected, CancellationToken ct = default)
    {
        await CheckBindingAsync(id, expected, ct).ConfigureAwait(false);
        await TaskWorktrees.ValidateBindingAsync(expected, ct).ConfigureAwait(false);
        return expected.Worktree.WorkingRoot;
    }

    private async Task CheckBindingAsync(string id, TaskWorktreeBinding expected, CancellationToken ct)
    {
        if ((await sessions.GetAsync(id, ct).ConfigureAwait(false))?.TaskWorktree != expected)
            throw new InvalidOperationException("This task's workspace changed or the task was deleted.");
    }

    public Task IntegrateAsync(string id, TaskWorktreeBinding expected, TaskWorktreeReview reviewed, CancellationToken ct = default)
        => sessions.IntegrateTaskWorktreeAsync(id, expected, reviewed, Path.Combine(paths.RootDirectory, "task-worktree-scratch"), ct);

    public Task<AgentWorktreeCleanup> RemoveAsync(string id, TaskWorktreeBinding expected, CancellationToken ct = default)
        => sessions.RunTaskWorktreeActionAsync(id, expected, removing: true, () => TaskWorktrees.TryRemoveAsync(expected, ct), ct);
}
