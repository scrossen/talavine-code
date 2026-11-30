using SwarmCore.Coding.Ide;

namespace SwarmCode.Hosting;

public sealed class IdeTaskCreation(WorkspaceSessionCatalog sessions, SwarmCodeDataPaths paths, IdeCompanionTasks tasks,
    Func<IdeCompanionTask, CancellationToken, Task> activate) : IIdeTaskCreation
{
    private readonly TaskWorkspaceService _workspaces = new(sessions, paths);
    public Task<TaskCreationPreview> PreviewAsync(string workspace, CancellationToken ct) => _workspaces.PreviewCreationAsync(workspace, ct);

    public async Task<IdeCompanionTask> CreateAsync(string workspace, Guid operationId, TaskCreationSelection selection, CancellationToken ct)
    {
        var saved = await _workspaces.CreateWithProfileDefaultsAsync(workspace, operationId, selection, ct).ConfigureAwait(false);
        var root = saved.TaskWorktree!.Worktree.WorkingRoot;
        var task = await tasks.FindAsync(root, saved.Id, ct).ConfigureAwait(false);
        if (task is null) throw new TaskCreationException("ownerUnavailable", "The saved task's checkout is unavailable. Retry this request after restoring it.");
        try
        {
            await activate(task, ct).ConfigureAwait(false);
            if (await tasks.FindAsync(root, saved.Id, ct).ConfigureAwait(false) is { IsLive: true } live && live.BindingId == task.BindingId)
                return live;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        { throw new TaskCreationException("ownerUnavailable", $"Task {saved.Id} was saved. Retry this request to open controls. {ex.Message}"); }
        throw new TaskCreationException("ownerUnavailable", $"Task {saved.Id} was saved. Retry this request to open its controls.");
    }

}
