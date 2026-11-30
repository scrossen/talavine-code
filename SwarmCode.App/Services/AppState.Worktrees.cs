using SwarmCode.Hosting;
using SwarmCore.Coding.Agents;

namespace SwarmCode.App.Services;

public sealed partial class AppState
{
    private readonly TaskWorkspaceService _taskWorkspaces;

    public Task<TaskWorktreeChoices> ReadTaskWorktreeChoicesAsync(CancellationToken ct = default)
    {
        var root = HasProject ? RepositoryRoot : null;
        if (root is null) throw new InvalidOperationException("Open a Git project to start a worktree task.");
        return Task.Run(() => _taskWorkspaces.ReadChoicesAsync(root, ct), ct);
    }

    public async Task<WorkspaceSessionInfo> NewWorktreeTaskAsync(TaskWorktreeChoices choices, TaskBranch? branch,
        TaskCheckout? checkout, CancellationToken ct = default, TaskWorktreeSnapshotSelection? snapshot = null)
    {
        await _workspaceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var work = await _runtimeWork.EnterAsync(ct).ConfigureAwait(false);
            if (RepositoryRoot is not { } root || !SameRepository(root, choices.ProjectPath))
                throw new InvalidOperationException("The open project changed. Refresh the worktree choices.");
            var (lane, model, selected) = DefaultSessionModel();
            var session = await _taskWorkspaces.CreateAsync(choices, branch, checkout, lane, model, selected, ct, snapshot).ConfigureAwait(false);
            Preferences.Update(p => p.LastSessionId = session.Id);
            return session;
        }
        finally { _workspaceGate.Release(); }
    }

    public Task<TaskWorktreeSnapshotPreview> PreviewTaskWorktreeSnapshotAsync(TaskWorktreeChoices choices, TaskBranch branch, CancellationToken ct = default)
    {
        if (RepositoryRoot is not { } root || !SameRepository(root, choices.ProjectPath))
            throw new InvalidOperationException("The open project changed. Refresh the worktree choices.");
        return Task.Run(() => _taskWorkspaces.PreviewSnapshotAsync(choices, branch, ct), ct);
    }

    public Task<TaskWorktreeReview> ReviewTaskWorktreeAsync(string sessionId, TaskWorktreeBinding binding, CancellationToken ct = default)
        => Task.Run(() => _taskWorkspaces.ReviewAsync(sessionId, binding, ct), ct);

    public Task<string> ReadTaskWorkingRootAsync(string sessionId, TaskWorktreeBinding binding, CancellationToken ct = default)
        => Task.Run(() => _taskWorkspaces.ReadWorkingRootAsync(sessionId, binding, ct), ct);

    public Task IntegrateTaskWorktreeAsync(string sessionId, TaskWorktreeBinding binding, TaskWorktreeReview reviewed, CancellationToken ct = default)
        => RunIdleWorktreeActionAsync(sessionId, async () =>
        {
            await _taskWorkspaces.IntegrateAsync(sessionId, binding, reviewed, ct).ConfigureAwait(false);
            return true;
        }, ct);

    public Task<AgentWorktreeCleanup> RemoveTaskWorktreeAsync(string sessionId, TaskWorktreeBinding binding, CancellationToken ct = default)
        => RunIdleWorktreeActionAsync(sessionId, () => _taskWorkspaces.RemoveAsync(sessionId, binding, ct), ct);

    private async Task<T> RunIdleWorktreeActionAsync<T>(string sessionId, Func<Task<T>> action, CancellationToken ct)
    {
        await _workspaceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var work = _runtimeWork.TryBeginChange(_runtimeWork.Revision);
            if (work is null || HasActiveOrQueuedWork || ScheduledRuns.TryGetRunner(sessionId) is not null || !work.TryCommit())
                throw new InvalidOperationException("Wait for running and queued work to finish before changing this checkout.");
            return await action().ConfigureAwait(false);
        }
        finally { _workspaceGate.Release(); }
    }
}
