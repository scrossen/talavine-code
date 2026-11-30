using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Ide;

namespace SwarmCode.Hosting;

/// <summary>Provides the editor with allowlisted task metadata without opening, restoring, or changing a task.</summary>
public sealed class IdeCompanionTasks(WorkspaceSessionCatalog sessions, SwarmCodeDataPaths paths,
    Func<string, ConversationRunner?> tryGetRunner) : IIdeCompanionTasks
{
    private readonly FileConversationJobStore _jobs = new(paths);

    public string ProfileId { get; } = Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(PhysicalPathIdentity.Resolve(paths.RootDirectory))));

    public async Task<IReadOnlyList<IdeCompanionTask>> ListAsync(string workspace, CancellationToken ct)
    {
        if (Normalize(workspace, allowManaged: true) is not { } folder) return [];
        var result = new List<IdeCompanionTask>();
        foreach (var session in await sessions.ObserveListAsync(ct: ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var task = await ReadAsync(session, folder, ct).ConfigureAwait(false);
            if (task is null) continue;
            result.Add(task);
            if (result.Count == IdeCompanionServer.TaskLimit) break;
        }
        return result;
    }

    public async Task<IdeCompanionTask?> FindAsync(string workspace, string taskId, CancellationToken ct)
    {
        if (!StorageIds.IsValid(taskId) || Normalize(workspace, allowManaged: true) is not { } folder) return null;
        var session = await sessions.ObserveAsync(taskId, ct).ConfigureAwait(false);
        return session is null ? null : await ReadAsync(session, folder, ct).ConfigureAwait(false);
    }

    private async Task<IdeCompanionTask?> ReadAsync(WorkspaceSessionInfo session, string folder, CancellationToken ct)
    {
        try
        {
            var runner = tryGetRunner(session.Id);
            var managed = session.TaskWorktree is { Ownership: TaskWorktreeOwnership.Managed };
            CodingWorkspace? workspace;
            if (runner is null)
            {
                // Filter by the recorded working root first. Only matching tasks need worktree verification.
                var recorded = session.TaskWorktree?.Worktree.WorkingRoot ?? session.WorkingRoot ?? session.RepositoryRoot;
                if (!string.Equals(Normalize(recorded, managed), folder, StringComparison.Ordinal)) return null;
                var resolver = new SessionCodingWorkspaceResolver(sessions, Options.Create(new CodingOptions { RepositoryRoot = session.RepositoryRoot }));
                workspace = await resolver.ResolveAsync(session.Id, ct).ConfigureAwait(false);
            }
            else
            {
                (workspace, _) = await runner.ResolveWorkspaceFilesAsync(ct).ConfigureAwait(false);
            }
            if (workspace is null || !string.Equals(Normalize(workspace.FullRoot, managed), folder, StringComparison.Ordinal))
                return null;
            if (managed && (workspace.TaskWorktree != session.TaskWorktree
                || Normalize(paths.WorktreesDirectory, allowManaged: true) is not { } worktrees
                || !folder.StartsWith(worktrees + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                return null;
            // A removed or rebound session stops matching even when its old checkout still exists.
            var current = await sessions.ObserveAsync(session.Id, ct).ConfigureAwait(false);
            if (current is null || current.CreatedUtc != session.CreatedUtc || current.RepositoryRoot != session.RepositoryRoot
                || current.WorkingRoot != session.WorkingRoot || current.TaskWorktree != session.TaskWorktree
                || !ReferenceEquals(runner, tryGetRunner(session.Id)))
                return null;
            var state = runner?.JobState ?? ReadSavedState(session.Id);
            var title = string.IsNullOrWhiteSpace(current.Title) ? "Untitled task" : current.Title;
            var bindingId = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                current.Id, current.CreatedUtc, current.RepositoryRoot, current.WorkingRoot, current.TaskWorktree,
                EffectiveRoot = folder,
            })));
            return new(session.Id, title.Length <= 160 ? title : title[..160], folder, bindingId, state, runner is not null);
        }
        catch (Exception ex) when (ex is TaskWorktreeUnavailableException or ObjectDisposedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string ReadSavedState(string taskId)
    {
        try
        {
            return _jobs.Load(taskId)?.State switch
            {
                null or "Idle" => "Idle",
                "Running" => "Last saved while running",
                "Interrupted" => "Interrupted",
                "Completed" => "Completed",
                "Incomplete" => "Incomplete",
                "Stopped" => "Stopped",
                "Failed" => "Failed",
                _ => "Unknown",
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return "Unknown";
        }
    }

    private string? Normalize(string path, bool allowManaged)
        // Request paths are only compared with tasks from the catalog. A matching managed task additionally
        // needs its validated binding and the application's own worktree directory.
        => CodingWorkspacePolicy.ValidateShape(path, allowManaged ? [] : [paths.RootDirectory]).NormalizedPath;
}
