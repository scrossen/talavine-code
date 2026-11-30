using Microsoft.Extensions.Options;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;

namespace SwarmCode.Hosting;

/// <summary>
/// A session's turns work in its own root (an isolated agent's worktree) or the workspace's repository. A host-level
/// override (<see cref="Improvement.SessionWorkspaceOverrides"/>, set for a self-improvement cycle's session) wins and
/// may carry acceptance checks for that conversation alone.
/// </summary>
public sealed class SessionCodingWorkspaceResolver(WorkspaceSessionCatalog sessions, IOptions<CodingOptions> options,
    Improvement.SessionWorkspaceOverrides? overrides = null) : ICodingWorkspaceResolver
{
    public async Task<CodingWorkspace?> ResolveAsync(string conversationId, CancellationToken ct = default)
    {
        if (overrides?.TryGet(conversationId) is { } overridden) return overridden;
        var session = await sessions.ObserveAsync(conversationId, ct).ConfigureAwait(false);
        if (session?.TaskWorktree is { } binding) await TaskWorktrees.ValidateBindingAsync(binding, ct).ConfigureAwait(false);
        var workingRoot = session?.TaskWorktree?.Worktree.WorkingRoot ?? session?.WorkingRoot ?? session?.RepositoryRoot ?? options.Value.RepositoryRoot;
        if (await sessions.ObservePendingIntegrationAsync(workingRoot, ct).ConfigureAwait(false))
            throw new TaskWorktreeUnavailableException("This checkout has an interrupted worktree integration. Review the destination before continuing.");
        return new CodingWorkspace
        {
            RepositoryRoot = workingRoot,
            TaskWorktree = session?.TaskWorktree,
        };
    }
}
