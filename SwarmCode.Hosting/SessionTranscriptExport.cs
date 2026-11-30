using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Prompting;

namespace SwarmCode.Hosting;

public sealed record SessionTranscriptExportResult(string Path, int MessageCount);

/// <summary>Writes an owning session's durable transcript to the requested destination.</summary>
public static class SessionTranscriptExport
{
    public static async Task<SessionTranscriptExportResult?> WriteAsync(WorkspaceSessionCatalog catalog, IAgentSessionStore store,
        string id, string? requestedPath, string? defaultFolder, Func<CancellationToken, Task<CodingWorkspace?>> readWorkspace,
        CancellationToken ct = default)
    {
        var session = await catalog.GetAsync(id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("This session was deleted.");
        var messages = await store.LoadAsync(id, ct).ConfigureAwait(false);
        if (messages.Count == 0) return null;
        var markdown = TranscriptExporter.ToMarkdown(messages, session.Title);
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            if (defaultFolder is null) throw new InvalidOperationException("The session's export folder is unavailable.");
            return await WriteFileAsync(Path.Combine(defaultFolder, TranscriptExporter.SuggestFileName(session.Title))).ConfigureAwait(false);
        }

        var path = requestedPath.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Enter a file name for the export.");
        if (Path.IsPathFullyQualified(path)) return await WriteFileAsync(Path.GetFullPath(path)).ConfigureAwait(false);

        var workspace = await readWorkspace(ct).ConfigureAwait(false);
        var binding = session.TaskWorktree;
        var workingRoot = binding?.Worktree.WorkingRoot ?? workspace?.FullRoot ?? session.WorkingRoot ?? session.RepositoryRoot;
        try
        {
            // The resolver reads the catalog. After it returns, check the captured row under the same
            // catalog lease as the write and validate a recorded binding directly without re-entering the lease.
            return await catalog.RunSessionWorkspaceActionAsync(session, workingRoot, async () =>
            {
                if (workspace is not null && workspace.TaskWorktree != binding)
                    throw new TaskWorktreeUnavailableException("The task's recorded checkout changed. Reopen the task before continuing.");
                if (binding is not null)
                    await TaskWorktrees.ValidateBindingAsync(binding, ct).ConfigureAwait(false);
                if ((binding is null && workspace is null) || !Directory.Exists(workingRoot))
                    throw new DirectoryNotFoundException("The session's working folder is unavailable.");
                return await WriteFileAsync(Path.GetFullPath(path, workingRoot)).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex) { throw new InvalidOperationException(ex.Message, ex); }

        async Task<SessionTranscriptExportResult> WriteFileAsync(string target)
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, markdown, ct).ConfigureAwait(false);
            return new(target, messages.Count);
        }
    }
}
