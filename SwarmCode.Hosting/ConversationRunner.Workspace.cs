using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Tools;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    /// <summary>The workspace and read-only Git access for this session, from the runtime that owns its turns.</summary>
    public async Task<(CodingWorkspace? Workspace, WorkingTreeChangesReader? Changes)> ResolveWorkspaceFilesAsync(CancellationToken ct = default)
    {
        var changes = _services.GetService<WorkingTreeChangesReader>();
        try { return (await ResolveSessionWorkspaceAsync(ct).ConfigureAwait(false), changes); }
        catch (TaskWorktreeUnavailableException) { return (null, changes); }
    }

    /// <summary>Rechecks an explicit worktree before a mounted file view performs a fresh operation.</summary>
    public async Task ValidateTaskWorkspaceAsync(TaskWorktreeBinding expected, CancellationToken ct = default)
    {
        if ((await ResolveSessionWorkspaceAsync(ct).ConfigureAwait(false))?.TaskWorktree != expected)
            throw new TaskWorktreeUnavailableException("The task's recorded checkout changed. Reopen the task before continuing.");
    }

    private async Task<CodingWorkspace?> ResolveSessionWorkspaceAsync(CancellationToken ct)
    {
        using var scope = _services.CreateScope();
        var services = scope.ServiceProvider;
        var resolver = services.GetService<ICodingWorkspaceResolver>();
        return resolver is null ? null : await resolver.ResolveAsync(ConversationId, ct).ConfigureAwait(false);
    }

    private async Task<string?> CheckTaskUndoWorkspaceAsync(TurnChangesEntry entry, CancellationToken ct)
    {
        if (_services.GetService<WorkspaceSessionCatalog>() is not { } sessions
            || (await sessions.GetAsync(ConversationId, ct).ConfigureAwait(false))?.TaskWorktree is not { } binding) return null;
        try
        {
            await TaskWorktrees.ValidateBindingAsync(binding, ct).ConfigureAwait(false);
            return SameTaskPath(entry.RepositoryRoot, binding.Worktree.WorkingRoot) || SameTaskPath(entry.RepositoryRoot, binding.Worktree.Path)
                ? null : "This checkpoint belongs to a different working folder.";
        }
        catch (TaskWorktreeUnavailableException ex) { return ex.Message; }
    }

    private static bool SameTaskPath(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
