using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Ide;

namespace SwarmCode.Hosting;

public sealed partial class WorkspaceSessionCatalog
{
    internal Task<WorkspaceSessionInfo> PublishCheckedTaskAsync(string id, string root, string? lane, string? model,
        bool selected, CheckedTaskPublication creation, CancellationToken ct)
        => CreateCoreAsync(root, null, lane, ct, model, null, null, null, selected, id, null, null, creation: creation);

    internal Task<WorkspaceSessionInfo> PublishTaskWorktreeAsync(string id, string projectPath, string? lane, string? model,
        bool userSelected, TaskWorktreeBinding binding, Func<Task>? materialize, CancellationToken ct,
        Func<Task>? verifyBeforePublication = null)
        => CreateCoreAsync(projectPath, null, lane, ct, model, null, binding.Worktree.WorkingRoot, null, userSelected, id, binding, materialize, verifyBeforePublication);

    internal async Task RecoverTaskSnapshotFenceAsync(string id, CancellationToken ct)
    {
        if ((await GetAsync(id, ct).ConfigureAwait(false))?.TaskWorktree?.SnapshotOwner is null) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await AcquireLeaseAsync(ct).ConfigureAwait(false);
            var doc = await ReadOrQuarantineUnderLeaseAsync(ct).ConfigureAwait(false);
            if (doc.Sessions.FirstOrDefault(session => session.Id == id)?.TaskWorktree is { } binding)
                await TaskWorktrees.RecoverSnapshotFenceAsync(binding, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal Task<T> RunTaskWorktreeActionAsync<T>(string id, TaskWorktreeBinding expected, bool removing,
        Func<Task<T>> action, CancellationToken ct)
        => RunWorkspaceActionAsync(id, expected, removing, action, ct);

    internal Task<T> RunSessionWorkspaceActionAsync<T>(WorkspaceSessionInfo expected, string effectiveRoot, Func<Task<T>> action, CancellationToken ct)
        => RunWorkspaceActionAsync(expected.Id, expected.TaskWorktree, removing: false, action, ct, expected, effectiveRoot);

    private async Task<T> RunWorkspaceActionAsync<T>(string id, TaskWorktreeBinding? expectedBinding, bool removing,
        Func<Task<T>> action, CancellationToken ct, WorkspaceSessionInfo? expected = null, string? effectiveRoot = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await AcquireLeaseAsync(ct).ConfigureAwait(false);
            var doc = await ReadOrQuarantineUnderLeaseAsync(ct).ConfigureAwait(false);
            var current = doc.Sessions.FirstOrDefault(session => session.Id == id);
            if (current is null || current.TaskWorktree != expectedBinding
                || (expected is not null && (current.CreatedUtc != expected.CreatedUtc || current.RepositoryRoot != expected.RepositoryRoot
                    || current.WorkingRoot != expected.WorkingRoot)))
                throw new InvalidOperationException("This task's workspace changed or the task was deleted.");
            if (doc.PendingTaskIntegrations.Any(item => item.TaskId == id
                || (expectedBinding is not null && SamePath(item.Binding.DestinationPath, expectedBinding.DestinationPath))
                || (effectiveRoot is not null && IsWithinCheckout(effectiveRoot, item.Binding.DestinationPath))))
                throw new InvalidOperationException("The destination has an interrupted integration. Compare the worktree before retrying.");
            if (removing && expectedBinding is not null && doc.Sessions.Any(session => session.Id != id && ReferencesWorktree(session, expectedBinding)))
                throw new InvalidOperationException("Other sessions still use this worktree. Their files were kept.");
            return await action().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal async Task IntegrateTaskWorktreeAsync(string id, TaskWorktreeBinding expected, TaskWorktreeReview reviewed,
        string scratchRoot, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await AcquireLeaseAsync(ct).ConfigureAwait(false);
            var doc = await ReadOrQuarantineUnderLeaseAsync(ct).ConfigureAwait(false);
            if (doc.Sessions.FirstOrDefault(session => session.Id == id)?.TaskWorktree != expected)
                throw new InvalidOperationException("This task's workspace changed or the task was deleted.");
            if (doc.PendingTaskIntegrations.Any(item => SamePath(item.Binding.DestinationPath, expected.DestinationPath)))
                throw new InvalidOperationException("The destination has an interrupted integration. Compare the worktree before retrying.");
            if (doc.PendingTaskIntegrations.Count >= 32) throw new InvalidOperationException("Review the interrupted integrations before starting another.");

            var intent = new PendingTaskIntegration(id, expected, reviewed with { Changes = "" }, Guid.NewGuid().ToString("N"));
            doc.PendingTaskIntegrations.Add(intent);
            await SaveUnderLeaseAsync(doc, ct, remember: false).ConfigureAwait(false);
            try { await TaskWorktrees.IntegrateAsync(expected, reviewed, scratchRoot, intent.OperationId, ct).ConfigureAwait(false); }
            catch (TaskWorktreeIntegrationException) { throw; }
            catch (Exception)
            {
                doc.PendingTaskIntegrations.Remove(intent);
                await SaveUnderLeaseAsync(doc, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            doc.PendingTaskIntegrations.Remove(intent);
            await SaveUnderLeaseAsync(doc, CancellationToken.None).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal async Task<string?> ReconcileTaskIntegrationAsync(TaskWorktreeBinding binding, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await AcquireLeaseAsync(ct).ConfigureAwait(false);
            var doc = await ReadOrQuarantineUnderLeaseAsync(ct).ConfigureAwait(false);
            var pending = doc.PendingTaskIntegrations.FirstOrDefault(item => SamePath(item.Binding.DestinationPath, binding.DestinationPath));
            if (pending is null) return null;
            try
            {
                if (await TaskWorktrees.IntegrationIsSettledAsync(pending.Binding, pending.Reviewed, pending.OperationId, ct).ConfigureAwait(false))
                {
                    doc.PendingTaskIntegrations.Remove(pending);
                    await SaveUnderLeaseAsync(doc, ct).ConfigureAwait(false);
                    return null;
                }
            }
            catch (InvalidOperationException) { /* Unable to prove whether the interrupted checkout is safe. */ }
            return await TaskWorktrees.DescribeIntegrationRecoveryAsync(pending.Binding, pending.Reviewed, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> HasPendingTaskIntegrationAsync(string workingRoot, CancellationToken ct)
        => (await LoadAsync(ct).ConfigureAwait(false)).PendingTaskIntegrations
            .Any(item => IsWithinCheckout(workingRoot, item.Binding.DestinationPath));

    internal async Task<IReadOnlyList<string>> ReconcileTaskWorktreesAsync(string commonGitDirectory, string? onlyTaskId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await AcquireLeaseAsync(ct).ConfigureAwait(false);
            var doc = await ReadOrQuarantineUnderLeaseAsync(ct).ConfigureAwait(false);
            var retained = new List<string>();
            var count = doc.PendingTaskWorktrees.Count;
            foreach (var item in doc.PendingTaskWorktrees.ToArray())
            {
                var binding = item.Binding;
                if (!SamePath(commonGitDirectory, binding.CommonGitDirectory) || (onlyTaskId is not null && item.TaskId != onlyTaskId)) continue;
                if (item.CreationFingerprint is not null)
                {
                    retained.Add($"Kept {binding.Worktree.Path}. Retry the original task creation to reconcile it.");
                    continue;
                }
                if (doc.Sessions.Any(session => ReferencesWorktree(session, binding)))
                {
                    retained.Add($"Kept {binding.Worktree.Path}. Another session uses it.");
                    continue;
                }
                try
                {
                    await TaskWorktrees.DiscardUnpublishedAsync(binding, ct).ConfigureAwait(false);
                    doc.PendingTaskWorktrees.Remove(item);
                }
                catch (InvalidOperationException ex) { retained.Add($"Kept {binding.Worktree.Path}. {ex.Message}"); }
            }
            if (count != doc.PendingTaskWorktrees.Count) await SaveUnderLeaseAsync(doc, ct).ConfigureAwait(false);
            return retained;
        }
        finally { _gate.Release(); }
    }

    private static bool ReferencesWorktree(WorkspaceSessionInfo session, TaskWorktreeBinding task)
        => IsWithinCheckout(session.RepositoryRoot, task.Worktree.Path)
            || (session.WorkingRoot is { } root && IsWithinCheckout(root, task.Worktree.Path))
            || (session.TaskWorktree is { } other && IsWithinCheckout(other.DestinationPath, task.Worktree.Path));

    private static bool IsWithinCheckout(string path, string root)
        => EditorPathPolicy.IsUnder(path, root) || EditorPathPolicy.IsUnder(
            SwarmCore.Missions.SandboxPathResolver.ResolvePhysicalPath(path),
            SwarmCore.Missions.SandboxPathResolver.ResolvePhysicalPath(root));

    private static bool SamePath(string left, string right)
        => string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
