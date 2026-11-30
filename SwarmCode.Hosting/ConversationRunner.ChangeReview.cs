using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Review;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    public Task<GitChangeReview> ReadChangeReviewAsync(string path, string? originalPath, CancellationToken ct = default)
        => Task.Run(async () =>
        {
            var (_, _, workspace, review) = await ResolveChangeReviewAsync(ct).ConfigureAwait(false);
            return await review.ReadAsync(workspace, path, originalPath, ct).ConfigureAwait(false);
        }, ct);

    public Task<GitReviewOutcome> ApplyChangeReviewAsync(GitReviewCommand command, CancellationToken ct = default)
        => Task.Run(async () =>
        {
            using var owner = BindTaskOwner();
            if (owner is null) throw new InvalidOperationException("Open this task as the execution owner before changing its files.");
            using var admission = RuntimeWork is null ? null : await RuntimeWork.EnterAsync(ct).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed || AwaitingSavedHistory || HasActiveOrQueuedWork)
                    throw new InvalidOperationException("Wait for this task's running or queued work before applying a reviewed change.");
                _undoing = true;
            }
            try
            {
                var (catalog, session, workspace, review) = await ResolveChangeReviewAsync(ct).ConfigureAwait(false);
                if (workspace.TaskWorktree != session.TaskWorktree) throw new InvalidOperationException("This workspace cannot apply changes to the saved task worktree.");
                return await catalog.RunSessionWorkspaceActionAsync(session, workspace.FullRoot,
                    () => review.ApplyAsync(workspace, command, ct), ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate) _undoing = false;
                Changed?.Invoke();
                StartNextQueued();
            }
        }, ct);

    private async Task<(WorkspaceSessionCatalog Catalog, WorkspaceSessionInfo Session, CodingWorkspace Workspace, GitChangeReviewService Review)>
        ResolveChangeReviewAsync(CancellationToken ct)
    {
        lock (_gate) { if (_disposed) throw new InvalidOperationException("Open this task before reviewing changes."); }
        var catalog = _services.GetService<WorkspaceSessionCatalog>() ?? throw new InvalidOperationException("Change review is unavailable in this host.");
        var paths = _services.GetService<SwarmCodeDataPaths>() ?? throw new InvalidOperationException("The task's review folder is unavailable.");
        var session = await catalog.ObserveAsync(ConversationId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("This task was deleted.");
        var workspace = await ResolveSessionWorkspaceAsync(ct).ConfigureAwait(false);
        var current = await catalog.ObserveAsync(ConversationId, ct).ConfigureAwait(false);
        if (workspace is null || current is null || current.CreatedUtc != session.CreatedUtc || current.RepositoryRoot != session.RepositoryRoot
            || current.WorkingRoot != session.WorkingRoot || current.TaskWorktree != session.TaskWorktree || !MatchesReviewWorkspace(session, workspace))
            throw new TaskWorktreeUnavailableException("The task's working folder changed or is unavailable.");
        return (catalog, session, workspace, new GitChangeReviewService(Path.Combine(paths.RootDirectory, "change-review")));
    }

    private bool MatchesReviewWorkspace(WorkspaceSessionInfo session, CodingWorkspace workspace)
    {
        var assigned = _services.GetService<Improvement.SessionWorkspaceOverrides>()?.TryGet(ConversationId);
        var root = assigned?.FullRoot ?? session.TaskWorktree?.Worktree.WorkingRoot ?? session.WorkingRoot ?? session.RepositoryRoot;
        return SameTaskPath(workspace.FullRoot, root) && workspace.TaskWorktree == (assigned is null ? session.TaskWorktree : assigned.TaskWorktree);
    }
}
