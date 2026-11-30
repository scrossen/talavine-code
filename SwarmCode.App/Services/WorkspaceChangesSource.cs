using SwarmCore.Chat.Components;
using SwarmCore.Coding.Tools;

namespace SwarmCode.App.Services;

/// <summary>
/// The shared <see cref="ChangesPanel"/>'s data for one session, including an isolated agent's worktree.
/// </summary>
public sealed class WorkspaceChangesSource(WorkingTreeChangesReader? reader, string? workspaceRoot,
    Func<CancellationToken, Task>? validateWorkspace = null) : IChangesSource
{
    private WorkingTreeChangesReader Reader => reader
        ?? throw new InvalidOperationException("git.status is not available.");

    public async Task<ChangesSnapshot> GetStatusAsync(CancellationToken ct)
    {
        var root = RequireWorkspaceRoot();
        if (validateWorkspace is not null) await validateWorkspace(ct).ConfigureAwait(false);
        var status = await Reader.GetStatusAsync(root, ct).ConfigureAwait(false);
        return ToSnapshot(status);
    }

    public async Task<ChangesDiff?> GetDiffAsync(ChangedFile file, CancellationToken ct)
    {
        var root = RequireWorkspaceRoot();
        if (validateWorkspace is not null) await validateWorkspace(ct).ConfigureAwait(false);
        var diff = await Reader.GetFileDiffAsync(root, file.Path, file.Status, ct).ConfigureAwait(false);
        return new ChangesDiff(diff.Diff, diff.Truncated);
    }

    private string RequireWorkspaceRoot()
        => workspaceRoot is not null && Directory.Exists(workspaceRoot)
            ? workspaceRoot
            : throw new DirectoryNotFoundException(workspaceRoot is null
                ? "The session's working folder is unavailable."
                : $"The session's working folder is unavailable: {workspaceRoot}");

    /// <summary>The panel's model of a <c>git.status</c> result.</summary>
    public static ChangesSnapshot ToSnapshot(GitStatusTool.Output status)
        => status.Error is not null
            ? ChangesSnapshot.Failed(status.Error)
            : new ChangesSnapshot(status.Branch, status.Upstream, status.Ahead, status.Behind,
            status.Entries.Select(e => new ChangedFile(e.Path, e.Status, e.OriginalPath)).ToList());
}
