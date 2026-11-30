using Microsoft.Extensions.Options;
using SwarmCode.Hosting.Improvement;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.RepositorySearch;

namespace SwarmCode.Hosting;

public sealed record RepositorySearchSelection(string Label, CodingWorkspace Workspace, WorkspaceSessionInfo? Session);

/// <summary>Connects repository file search to the profile and observes saved tasks without opening their runners.</summary>
public sealed class RepositoryFileSearch
{
    private readonly WorkspaceSessionCatalog _sessions;
    private readonly SessionWorkspaceOverrides? _overrides;
    private readonly RepositoryFileIndex _index;
    private readonly RepositorySymbolSearch _symbols;

    public RepositoryFileSearch(SwarmCodeDataPaths paths, WorkspaceSessionCatalog sessions, SessionWorkspaceOverrides? overrides = null)
    {
        _sessions = sessions;
        _overrides = overrides;
        var cache = new RepositoryFileIndexCache(paths);
        _index = new(cache, cache.Root);
        _symbols = new(cache.Root);
    }

    public Task<RepositorySearchSelection> SelectAsync(string? projectRoot, string? taskId, CancellationToken ct = default)
        => Task.Run(async () =>
        {
            if (taskId is null)
            {
                if (string.IsNullOrWhiteSpace(projectRoot)) throw new InvalidOperationException("Open a Git project to search its files.");
                return new RepositorySearchSelection("Open project", new() { RepositoryRoot = projectRoot }, null);
            }
            StorageIds.Validate(taskId);
            var task = await _sessions.ObserveAsync(taskId, ct).ConfigureAwait(false)
                ?? throw new TaskWorktreeUnavailableException("This task is unavailable or was deleted.");
            var workspace = await ResolveTaskAsync(task, ct).ConfigureAwait(false);
            return new(task.Title, workspace, task);
        }, ct);

    public Task<RepositoryFileSearchResult> SearchAsync(RepositorySearchSelection selected, string query, RepositoryFileMatch match,
        CancellationToken ct = default)
        => Task.Run(() => _index.SearchAsync(selected.Workspace, query, match, token => ValidateSelectionAsync(selected, token), ct), ct);

    public Task<RepositoryIndexSnapshot> RefreshAsync(RepositorySearchSelection selected, CancellationToken ct = default)
        => Task.Run(() => _index.RefreshAsync(selected.Workspace, token => ValidateSelectionAsync(selected, token), ct), ct);

    public Task<string> ValidateOpenAsync(RepositorySearchSelection selected, RepositoryIndexSource source, RepositoryIndexedFile file,
        CancellationToken ct = default)
        => Task.Run(() => _index.ValidateOpenAsync(selected.Workspace, source, file, token => ValidateSelectionAsync(selected, token), ct), ct);

    public Task<RepositoryCSharpProjects> ListCSharpProjectsAsync(RepositorySearchSelection selected, CancellationToken ct = default)
        => Task.Run(() => _symbols.ListProjectsAsync(selected.Workspace, token => ValidateSelectionAsync(selected, token), ct), ct);

    public Task<RepositorySymbolResult> SearchCSharpSymbolsAsync(RepositorySearchSelection selected, string projectPath, string query, CancellationToken ct = default)
        => Task.Run(() => _symbols.SearchAsync(selected.Workspace, projectPath, query, token => ValidateSelectionAsync(selected, token), ct), ct);

    public Task<RepositorySymbolResult> NavigateCSharpSymbolAsync(RepositorySearchSelection selected, RepositorySymbolRevision revision,
        RepositorySymbolLocation location, RepositorySymbolAction action, CancellationToken ct = default)
        => Task.Run(() => _symbols.NavigateAsync(selected.Workspace, revision, location, action, token => ValidateSelectionAsync(selected, token), ct), ct);

    public Task<string> ValidateSymbolOpenAsync(RepositorySearchSelection selected, RepositorySymbolRevision revision,
        RepositorySymbolLocation location, CancellationToken ct = default)
        => Task.Run(() => _symbols.ValidateOpenAsync(selected.Workspace, revision, location, token => ValidateSelectionAsync(selected, token), ct), ct);

    private async Task<CodingWorkspace> ResolveTaskAsync(WorkspaceSessionInfo task, CancellationToken ct)
    {
        var resolver = new SessionCodingWorkspaceResolver(_sessions, Options.Create(new CodingOptions { RepositoryRoot = task.RepositoryRoot }), _overrides);
        var workspace = await resolver.ResolveAsync(task.Id, ct).ConfigureAwait(false);
        var latest = await _sessions.ObserveAsync(task.Id, ct).ConfigureAwait(false);
        if (workspace is null || latest is null || latest.CreatedUtc != task.CreatedUtc || latest.WorkingRoot != task.WorkingRoot
            || latest.RepositoryRoot != task.RepositoryRoot || latest.TaskWorktree != task.TaskWorktree || workspace.TaskWorktree != task.TaskWorktree)
            throw new TaskWorktreeUnavailableException("The task's workspace changed or the task was deleted.");
        return workspace;
    }

    private async Task ValidateSelectionAsync(RepositorySearchSelection selected, CancellationToken ct)
    {
        if (selected.Session is not { } task) return;
        var current = await ResolveTaskAsync(task, ct).ConfigureAwait(false);
        if (selected.Workspace.FullRoot != current.FullRoot)
            throw new TaskWorktreeUnavailableException("The task's working folder changed. Open its search again.");
    }
}
