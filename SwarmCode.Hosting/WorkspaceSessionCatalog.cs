using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SwarmCore.Abstractions.LlmRouting.Decisions;
using SwarmCore.Abstractions.Storage;
using SwarmCore.Coding.Agents;

namespace SwarmCode.Hosting;

/// <summary>A chat session bound to one repository. Its id is also the conversation id.</summary>
public sealed record WorkspaceSessionInfo(
    string Id,
    string Title,
    string RepositoryRoot,
    DateTime CreatedUtc,
    DateTime LastActivityUtc,
    string? LaneName = null)
{
    public IReadOnlyDictionary<string, string> ModelChoices { get; init; } = new Dictionary<string, string>();

    /// <summary>Temporary session: personal memory is neither read nor written for its turns.</summary>
    public bool Temporary { get; init; }
    public bool IsPinned { get; init; }
    public DateTime? PinnedUtc { get; init; }
    public long AssistanceRevision { get; init; }
    public bool LocalInferenceOnly { get; init; }
    public bool InheritedLocalInferenceOnly { get; init; }
    // Only explicit choices/return-to-automatic advance this field. Execution observations have their own selection revision.
    public long StartingPreferenceRevision { get; init; }
    public Guid? LastStartingCommand { get; init; }
    public long DestinationRevision { get; init; }
    public bool HasModelBudgetAccount { get; init; }
    // A fork publishes its empty, independently funded account atomically with its catalog row.
    // This seed is retired before the first physical charge. It cannot recreate a used ledger.
    public decimal? InitialForkBudgetUsd { get; init; }
    public SwarmCore.Abstractions.Collaboration.TurnAssistanceOptions Assistance { get; init; } = new();
    // Null means legacy: never silently reclassify an existing conversation as new.
    public SessionModelSelection? Selection { get; init; }

    /// <summary>Set for an agent's session: the session whose agent started it. The desktop sidebar nests it under that session (<see cref="SessionTree"/>).</summary>
    public string? ParentSessionId { get; init; }

    /// <summary>Historical origin of an independent fork; does not make it an agent or grant authority.</summary>
    public string? ForkedFromSessionId { get; init; }

    /// <summary>
    /// Where this session's turns work when it is not <see cref="RepositoryRoot"/> itself: an isolated agent's own git
    /// worktree. Its turns get this folder as their workspace (tools and native lanes); it is no other session's root.
    /// </summary>
    public string? WorkingRoot { get; init; }

    /// <summary>Git identity and ownership recorded when an explicit task worktree was selected.</summary>
    public TaskWorktreeBinding? TaskWorktree { get; init; }
    // The operation UUID is the task ID. This receipt retires with the task's normal deletion tombstone.
    public string? CreationFingerprint { get; init; }
    public SwarmCore.Coding.Ide.TaskCreationSelection? CreationSelection { get; init; }

    /// <summary>An agent's inherited permission mode (the starting session's mode at spawn); its turns never run less cautiously.</summary>
    public string? PermissionMode { get; init; }
}

/// <summary>
/// Durable index of sessions and recently opened repositories, stored as JSON under the
/// data directory. Small enough to rewrite whole on every change.
/// </summary>
public sealed partial class WorkspaceSessionCatalog
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly string _path;
    private readonly SwarmCodeDataPaths _paths;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<WorkspaceSessionCatalog>? _logger;

    // The last parsed index and the file stamp it was read at. Pages ask for a session on every render and every
    // runner event; re-reading and re-parsing the whole index each time is wasted work while the file is unchanged.
    // Other processes (console, bridge) write the same file, so the stamp is checked on every read, and a stamp too
    // recent to trust on a coarse-timestamp file system is re-read. Never mutated: writers parse their own copy.
    private Document? _cached;
    private (DateTime WriteUtc, long Length) _cachedStamp;

    public WorkspaceSessionCatalog(SwarmCodeDataPaths paths, ILogger<WorkspaceSessionCatalog>? logger = null)
    {
        _paths = paths;
        _path = paths.SessionIndexPath;
        _logger = logger;
    }

    public event Action? Changed;

    public async Task<IReadOnlyList<WorkspaceSessionInfo>> ListAsync(string? repositoryRoot = null, CancellationToken ct = default)
    {
        var doc = await LoadAsync(ct).ConfigureAwait(false);
        IEnumerable<WorkspaceSessionInfo> q = doc.Sessions;
        if (!string.IsNullOrWhiteSpace(repositoryRoot))
        {
            var root = Normalize(repositoryRoot);
            q = q.Where(s => string.Equals(Normalize(s.RepositoryRoot), root, StringComparison.OrdinalIgnoreCase));
        }
        return q.OrderByDescending(s => s.LastActivityUtc).ToList();
    }

    public async Task<WorkspaceSessionInfo?> GetAsync(string id, CancellationToken ct = default)
        => (await LoadAsync(ct).ConfigureAwait(false)).Sessions.FirstOrDefault(s => s.Id == id);

    /// <summary>
    /// A delegated tree shares one fair local-runtime slot while each conversation keeps its own UI owner.
    /// Only recorded agent parentage joins owners; fork provenance and model-authored metadata never do.
    /// An incomplete or ambiguous ancestry remains isolated under the requesting conversation's identity.
    /// </summary>
    public async Task<string> GetSchedulingOwnerIdAsync(string id, CancellationToken ct = default)
    {
        StorageIds.Validate(id);
        var sessions = (await LoadAsync(ct).ConfigureAwait(false)).Sessions.ToLookup(session => session.Id, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = id;
        while (visited.Add(current))
        {
            ct.ThrowIfCancellationRequested();
            var matches = sessions[current].Take(2).ToArray();
            if (matches.Length != 1) return id;
            var parent = matches[0].ParentSessionId;
            if (parent is null) return current;
            if (!StorageIds.IsValid(parent)) return id;
            current = parent;
        }
        return id;
    }

    public async Task<IReadOnlyList<string>> RecentRepositoriesAsync(CancellationToken ct = default)
        => (await LoadAsync(ct).ConfigureAwait(false)).RecentRepositories.Where(r => !_paths.IsChatWorkspace(r)).ToList();

    public async Task<IReadOnlyList<string>> ObserveRecentRepositoriesAsync(CancellationToken ct = default)
        => !File.Exists(_path) ? [] : (await ParseAsync(ct).ConfigureAwait(false)).RecentRepositories.Where(r => !_paths.IsChatWorkspace(r)).ToList();

    internal async Task<bool> ObservePendingIntegrationAsync(string workingRoot, CancellationToken ct)
        => File.Exists(_path) && (await ParseAsync(ct).ConfigureAwait(false)).PendingTaskIntegrations.Any(
            item => IsWithinCheckout(workingRoot, item.Binding.DestinationPath));

    public async Task<WorkspaceSessionInfo> CreateAsync(string repositoryRoot, string? title = null, string? laneName = null, CancellationToken ct = default, string? model = null, string? parentSessionId = null,
        string? workingRoot = null, string? permissionMode = null, bool userSelected = false)
        => await CreateCoreAsync(repositoryRoot, title, laneName, ct, model, parentSessionId, workingRoot, permissionMode, userSelected,
            Guid.NewGuid().ToString("N"), null, null).ConfigureAwait(false);

    private async Task<WorkspaceSessionInfo> CreateCoreAsync(string repositoryRoot, string? title, string? laneName,
        CancellationToken ct, string? model, string? parentSessionId, string? workingRoot, string? permissionMode,
        bool userSelected, string id, TaskWorktreeBinding? taskWorktree, Func<Task>? materializeWorktree,
        Func<Task>? verifyWorktreeBeforePublication = null, CheckedTaskPublication? creation = null)
    {
        if (userSelected && (string.IsNullOrWhiteSpace(laneName) || string.IsNullOrWhiteSpace(model)))
            throw new ArgumentException("A user-selected starting route requires both a lane and model.");
        var root = Normalize(repositoryRoot);
        var now = DateTime.UtcNow;
        var session = new WorkspaceSessionInfo(id, string.IsNullOrWhiteSpace(title) ? "New session" : title.Trim(), root, now, now, laneName)
        {
            Selection = userSelected
                ? ModelSelectionPolicy.UserChoice(new(), laneName!, model!)
                : new SessionModelSelection { Route = laneName, Model = model },
            ModelChoices = !string.IsNullOrWhiteSpace(laneName) && !string.IsNullOrWhiteSpace(model)
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [laneName] = model.Trim() }
                : new Dictionary<string, string>(),
            // An agent's session never feeds personal memory: its messages are written by another agent, not the person.
            ParentSessionId = parentSessionId,
            Temporary = parentSessionId is not null,
            WorkingRoot = string.IsNullOrWhiteSpace(workingRoot) ? null : Normalize(workingRoot),
            TaskWorktree = taskWorktree,
            PermissionMode = permissionMode,
        };
        var replay = false;
        await MutateAsync(async doc =>
        {
            if (creation is not null)
            {
                if (doc.DeletedSessionIds.Contains(id))
                    throw new SwarmCore.Coding.Ide.TaskCreationException("retired", "This task was deleted.");
                if (doc.Sessions.SingleOrDefault(existing => existing.Id == id) is { } saved)
                {
                    creation.CheckFingerprint(saved.CreationFingerprint);
                    session = saved;
                    replay = true;
                    return;
                }
                var pending = doc.PendingTaskWorktrees.SingleOrDefault(item => item.TaskId == id);
                if (pending is not null)
                {
                    creation.CheckFingerprint(pending.CreationFingerprint);
                    if (doc.Sessions.Any(other => ReferencesWorktree(other, pending.Binding)))
                        throw new SwarmCore.Coding.Ide.TaskCreationException("pending", "Another task uses the interrupted worktree. Its files were kept.");
                }
                var plan = await creation.Prepare(pending?.Binding).ConfigureAwait(false);
                taskWorktree = plan.Binding;
                materializeWorktree = plan.Materialize;
                verifyWorktreeBeforePublication = plan.Verify;
                session = session with { TaskWorktree = taskWorktree, WorkingRoot = taskWorktree.Worktree.WorkingRoot,
                    CreationFingerprint = creation.Fingerprint, CreationSelection = creation.Selection };
                if (pending is not null) doc.PendingTaskWorktrees.Remove(pending);
            }
            if (parentSessionId is not null)
            {
                var parent = doc.Sessions.SingleOrDefault(s => s.Id == parentSessionId)
                    ?? throw new InvalidOperationException("The parent task was deleted. A child task cannot inherit its settings.");
                session = session with { LocalInferenceOnly = parent.LocalInferenceOnly, InheritedLocalInferenceOnly = parent.LocalInferenceOnly };
            }
            if (taskWorktree is not null)
            {
                if (doc.Sessions.Any(existing => existing.Id == id)) throw new InvalidOperationException("The task was already published.");
                if (materializeWorktree is not null)
                {
                    if (doc.PendingTaskWorktrees.Count >= 32)
                        throw new InvalidOperationException("Too many incomplete worktrees are retained. Review them before creating another.");
                    doc.PendingTaskWorktrees.Add(new(id, taskWorktree, creation?.Fingerprint));
                    await SaveUnderLeaseAsync(doc, ct, remember: false).ConfigureAwait(false);
                    await materializeWorktree().ConfigureAwait(false);
                }
                await TaskWorktrees.ValidateBindingAsync(taskWorktree, ct).ConfigureAwait(false);
                if (verifyWorktreeBeforePublication is not null) await verifyWorktreeBeforePublication().ConfigureAwait(false);
                if (creation is not null)
                    session = session with { TaskWorktree = taskWorktree with {
                        CheckedSourceIdentity = null, CheckedProjectPath = null,
                        CheckedCommonIdentity = SwarmCore.Coding.Ide.TaskCreationIdentity.Capture(taskWorktree.CommonGitDirectory),
                        CheckedWorkingIdentity = SwarmCore.Coding.Ide.TaskCreationIdentity.Capture(taskWorktree.Worktree.Path, taskWorktree.Worktree.WorkingRoot) } };
                doc.PendingTaskWorktrees.RemoveAll(item => item.TaskId == id);
            }
            else if (parentSessionId is not null && session.WorkingRoot is { } inheritedRoot
                && doc.Sessions.Any(existing => existing.TaskWorktree is { } task
                    && IsWithinCheckout(inheritedRoot, task.Worktree.Path))
                && !Directory.Exists(inheritedRoot))
                throw new InvalidOperationException("The parent task's working folder is unavailable.");
            doc.Sessions.Add(session);
            if (!_paths.IsChatWorkspace(root)) Touch(doc.RecentRepositories, root);
        }, ct, skipSave: () => replay, requireReadable: creation is not null).ConfigureAwait(false);
        return session;
    }

    public Task RememberRepositoryAsync(string repositoryRoot, CancellationToken ct = default)
        => _paths.IsChatWorkspace(repositoryRoot) ? Task.CompletedTask
            : MutateAsync(doc => Touch(doc.RecentRepositories, Normalize(repositoryRoot)), ct);

    /// <summary>Prepare private payloads before publishing a new index entry. The source cannot be deleted or
    /// have its settings changed by another catalog writer while the snapshot is prepared.</summary>
    internal async Task<WorkspaceSessionInfo> PublishForkAsync(string sourceId,
        Func<WorkspaceSessionInfo, WorkspaceSessionInfo, Task> prepare, CancellationToken ct)
    {
        WorkspaceSessionInfo fork;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await AcquireLeaseAsync(ct).ConfigureAwait(false);
            // A fresh copy under the lease: never the cached document, which readers share.
            var doc = await ReadOrQuarantineUnderLeaseAsync(ct).ConfigureAwait(false);
            var source = doc.Sessions.FirstOrDefault(s => s.Id == sourceId)
                ?? throw new InvalidOperationException("The source session no longer exists.");
            if (source.ParentSessionId is not null)
                throw new InvalidOperationException("Fork a main conversation, rather than an agent's session.");
            if (source.TaskWorktree is { } sourceWorktree)
                await TaskWorktrees.ValidateBindingAsync(sourceWorktree, ct).ConfigureAwait(false);
            var now = DateTime.UtcNow;
            var forkAllowance = (await LoadBudgetUnderLeaseAsync(source.Id, ct).ConfigureAwait(false)).View(source.Id).RemainingUsd;
            fork = source with
            {
                Id = Guid.NewGuid().ToString("N"), Title = "Fork: " + source.Title, CreationFingerprint = null, CreationSelection = null,
                CreatedUtc = now, LastActivityUtc = now, ForkedFromSessionId = source.Id,
                DestinationRevision = 0,
                HasModelBudgetAccount = forkAllowance.HasValue, InitialForkBudgetUsd = forkAllowance,
                InheritedLocalInferenceOnly = false,
                ModelChoices = new Dictionary<string, string>(source.ModelChoices, StringComparer.OrdinalIgnoreCase),
                TaskWorktree = source.TaskWorktree is { } taskWorktree ? taskWorktree with { Ownership = TaskWorktreeOwnership.Shared } : null,
            };
            await prepare(source, fork).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            doc.Sessions.Add(fork);
            await SaveUnderLeaseAsync(doc, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return fork;
    }

    /// <summary>Console host creates its own session id. Never replaces an existing session.</summary>
    public Task EnsureAsync(string id, string repositoryRoot, CancellationToken ct = default)
        => MutateAsync(doc =>
        {
            if (doc.DeletedSessionIds.Contains(id)) throw new InvalidOperationException("This task was deleted. Start a new task.");
            if (!doc.Sessions.Any(s => s.Id == id)) doc.Sessions.Add(new(id, "New session", Normalize(repositoryRoot), DateTime.UtcNow, DateTime.UtcNow)
            { Selection = new() });
        }, ct);

    public Task ForgetRepositoryAsync(string repositoryRoot, CancellationToken ct = default)
        => MutateAsync(doc => doc.RecentRepositories.RemoveAll(r => string.Equals(r, Normalize(repositoryRoot), StringComparison.OrdinalIgnoreCase)), ct);

    public Task RenameAsync(string id, string title, CancellationToken ct = default)
        => Update(id, s => s with { Title = string.IsNullOrWhiteSpace(title) ? s.Title : title.Trim() }, ct);

    public Task SetPinnedAsync(string id, bool pinned, CancellationToken ct = default)
        => Update(id, s => s with
        {
            IsPinned = pinned,
            PinnedUtc = pinned ? (s.PinnedUtc ?? DateTime.UtcNow) : null,
        }, ct);

    /// <summary>Records activity; also sets the lane when supplied. The first user message becomes the title when the title is still the default.</summary>
    public Task TouchAsync(string id, string? laneName = null, string? titleHint = null, CancellationToken ct = default)
        => Update(id, s => s with
        {
            LastActivityUtc = DateTime.UtcNow,
            LaneName = s.Selection?.Route ?? laneName ?? s.LaneName,
            Title = s.Title == "New session" && !string.IsNullOrWhiteSpace(titleHint) ? TitleFrom(titleHint) : s.Title,
        }, ct);

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        var ownership = new FileTaskOwnership(_paths);
        using var owner = ownership.Write(id, explicitOperation: true, cleanup: true);
        await MutateAsync(async doc =>
        {
            if (doc.Sessions.Any(s => s.Id == id && s.HasModelBudgetAccount))
            {
                var account = await LoadBudgetUnderLeaseAsync(id, ct).ConfigureAwait(false);
                if (account.View(id).HeldUsd > 0)
                    throw new InvalidOperationException("A provider charge is outstanding. Reconcile the root budget before deleting this task.");
            }
            if (doc.Sessions.RemoveAll(s => s.Id == id) > 0)
            {
                doc.DeletedSessionIds.Add(id);
                doc.PendingPayloadCleanup.Add(id);
            }
        }, ct, committed: doc => { if (doc.DeletedSessionIds.Contains(id)) ownership.MarkDeleting(id); }).ConfigureAwait(false);
    }

    internal static bool IsDeleted(SwarmCodeDataPaths paths, string id)
    {
        if (!File.Exists(paths.SessionIndexPath)) return false;
        using var stream = new FileStream(paths.SessionIndexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var doc = JsonSerializer.Deserialize<Document>(stream, Json) ?? throw new InvalidDataException("The task catalog could not be read.");
        return doc.DeletedSessionIds.Contains(id);
    }

    /// <summary>A passive view never repairs or quarantines the profile index.</summary>
    public async Task<WorkspaceSessionInfo?> ObserveAsync(string id, CancellationToken ct = default)
        => File.Exists(_path) ? (await ParseAsync(ct).ConfigureAwait(false)).Sessions.SingleOrDefault(s => s.Id == id) : null;

    public async Task<IReadOnlyList<WorkspaceSessionInfo>> ObserveListAsync(string? repositoryRoot = null, CancellationToken ct = default)
    {
        if (!File.Exists(_path)) return [];
        var doc = await ParseAsync(ct).ConfigureAwait(false);
        var root = repositoryRoot is null ? null : Normalize(repositoryRoot);
        return doc.Sessions.Where(s => root is null || s.RepositoryRoot.Equals(root, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.LastActivityUtc).ToArray();
    }

    /// <summary>Marks a session temporary (memory off for its turns) or ordinary.</summary>
    public Task SetAssistanceAsync(string id, SwarmCore.Abstractions.Collaboration.TurnAssistanceOptions value, long expectedRevision, CancellationToken ct = default)
    {
        if (value.Validate() is { } error) throw new ArgumentException(error);
        return MutateAsync(doc =>
        {
            var index = doc.Sessions.FindIndex(s => s.Id == id);
            if (index < 0) throw new InvalidOperationException("This conversation was deleted. Your choices have not been saved.");
            var current = doc.Sessions[index];
            if (current.AssistanceRevision != expectedRevision) throw new InvalidOperationException("Opinions and review changed in another window. Reopen the options before saving.");
            doc.Sessions[index] = current with { AssistanceRevision = current.AssistanceRevision + 1,
                Assistance = value with { OpinionModels = value.OpinionModels.ToArray() } };
        }, ct);
    }

    public Task SetTemporaryAsync(string id, bool temporary, CancellationToken ct = default)
        => Update(id, s => s with { Temporary = temporary }, ct);

    public Task SetModelAsync(string id, string lane, string model, CancellationToken ct = default)
        => Update(id, s =>
        {
            var models = new Dictionary<string, string>(s.ModelChoices, StringComparer.OrdinalIgnoreCase) { [lane] = model };
            return s with { ModelChoices = models, LaneName = lane, StartingPreferenceRevision = checked(s.StartingPreferenceRevision + 1), LastStartingCommand = null,
                Selection = ModelSelectionPolicy.UserChoice(s.Selection ?? new(), lane, model) };
        }, ct);

    public Task SetUserLaneAsync(string id, string lane, string model, CancellationToken ct = default)
        => SetModelAsync(id, lane, model, ct);

    /// <summary>
    /// Upgrade an existing conversation from its last durable execution, or its old per-lane choice.
    /// This is recovery, not a new conversation or a user pin. A newer selection always wins.
    /// </summary>
    public async Task<WorkspaceSessionInfo?> RestoreLegacySelectionAsync(string id, string? activeLane, string? activeModel, CancellationToken ct = default)
    {
        var session = await GetAsync(id, ct).ConfigureAwait(false);
        if (session is null || session.Selection is not null) return session;
        session = null;
        await Update(id, current =>
        {
            if (current.Selection is not null) return session = current;
            var hasExecution = !string.IsNullOrWhiteSpace(activeLane) && !string.IsNullOrWhiteSpace(activeModel);
            var route = hasExecution ? activeLane : current.LaneName;
            var models = new Dictionary<string, string>(current.ModelChoices, StringComparer.OrdinalIgnoreCase);
            var model = hasExecution ? activeModel : route is null ? null : models.GetValueOrDefault(route);
            if (route is not null && model is not null) models[route] = model;
            return session = current with
            {
                LaneName = route,
                ModelChoices = models,
                Selection = new SessionModelSelection { Route = route, Model = model, InitialAssessmentComplete = true },
            };
        }, ct).ConfigureAwait(false);
        return session;
    }

    /// <summary>Commit only against the revision observed before inference. Deleted sessions stay deleted.</summary>
    public async Task<bool> TrySetSelectionAsync(string id, long revision, SessionModelSelection selection, CancellationToken ct = default)
    {
        var applied = false;
        await Update(id, s =>
        {
            if (s.Selection is not { } current || current.Revision != revision) return s;
            applied = true;
            var models = new Dictionary<string, string>(s.ModelChoices, StringComparer.OrdinalIgnoreCase);
            if (selection.Route is { } route && selection.Model is { } model) models[route] = model;
            return s with { Selection = selection with { Revision = revision + 1 }, LaneName = selection.Route ?? s.LaneName, ModelChoices = models };
        }, ct).ConfigureAwait(false);
        return applied;
    }

    public Task RequestReassessmentAsync(string id, CancellationToken ct = default)
        => Update(id, s => s with { StartingPreferenceRevision = checked(s.StartingPreferenceRevision + 1), LastStartingCommand = null, Selection = (s.Selection ?? new()) with
        { Revision = (s.Selection?.Revision ?? 0) + 1, UserSelected = false, Origin = ModelSelectionOrigin.Decision,
            Reassessment = ModelReassessment.UserRequested } }, ct);

    public static string TitleFrom(string text)
    {
        var line = text.Trim().Split('\n')[0].Trim();
        return line.Length <= 60 ? line : line[..57].TrimEnd() + "...";
    }

    private async Task Update(string id, Func<WorkspaceSessionInfo, WorkspaceSessionInfo> change, CancellationToken ct)
        => await MutateAsync(doc =>
        {
            var i = doc.Sessions.FindIndex(s => s.Id == id);
            if (i >= 0) doc.Sessions[i] = change(doc.Sessions[i]);
        }, ct).ConfigureAwait(false);

    private Task MutateAsync(Action<Document> change, CancellationToken ct, Action<Document>? committed = null)
        => MutateAsync(doc => { change(doc); return Task.CompletedTask; }, ct, committed);

    private async Task MutateAsync(Func<Document, Task> change, CancellationToken ct, Action<Document>? committed = null,
        Func<bool>? skipSave = null, bool requireReadable = false)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var lease = await AcquireLeaseAsync(ct, requireExistingDirectory: requireReadable).ConfigureAwait(false);
            // A fresh copy under the lease: never the cached document, which readers share.
            var doc = requireReadable && File.Exists(_path) ? await ParseAsync(ct).ConfigureAwait(false)
                : await ReadOrQuarantineUnderLeaseAsync(ct).ConfigureAwait(false);
            await change(doc).ConfigureAwait(false);
            if (skipSave?.Invoke() == true) return;
            await SaveUnderLeaseAsync(doc, ct, committed: committed).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    private async Task SaveUnderLeaseAsync(Document doc, CancellationToken ct, bool remember = true, Action<Document>? committed = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(doc, Json), ct).ConfigureAwait(false);
            TransientFileLock.Retry(() => File.Move(tmp, _path, overwrite: true),
                accessDeniedIsTransient: OperatingSystem.IsWindows(), canRetry: () => !ct.IsCancellationRequested);
            committed?.Invoke(doc);
            if (remember) Remember(doc);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private async Task<Document> LoadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var stamp = Stamp();
            if (stamp is null) { _cached = null; return new Document(); }
            if (_cached is not null && stamp == _cachedStamp && DateTime.UtcNow - stamp.Value.WriteUtc > TimeSpan.FromSeconds(2))
                return _cached;
            try
            {
                var doc = await ParseAsync(ct).ConfigureAwait(false);
                _cached = doc;
                _cachedStamp = stamp.Value;
                return doc;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                // Recheck under the cross-process lease before moving anything: another process may have just
                // replaced a half-written file with a good one.
                using var lease = await AcquireLeaseAsync(ct).ConfigureAwait(false);
                return await ReadOrQuarantineUnderLeaseAsync(ct).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// The index, read fresh. A damaged index (a crash mid-write, a partial write by another process, a stray edit)
    /// is moved aside as <c>index.json.corrupt-&lt;UTC stamp&gt;</c> and an empty index is used, so sessions can be
    /// listed, created and opened again; the transcripts stay under <c>sessions/</c>. Call while holding the lease.
    /// </summary>
    private async Task<Document> ReadOrQuarantineUnderLeaseAsync(CancellationToken ct)
    {
        if (!File.Exists(_path)) return new Document();
        try { return await ParseAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            var quarantine = $"{_path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
            try
            {
                File.Move(_path, quarantine);
                _logger?.LogWarning(ex, "The session index was unreadable; moved it to {Quarantine} and started an empty index.", quarantine);
            }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(moveError, "The session index was unreadable and could not be moved aside; using an empty index.");
            }
            _cached = null;
            return new Document();
        }
    }

    private async Task<Document> ParseAsync(CancellationToken ct)
    {
        await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, bufferSize: 4096, useAsync: true);
        using var reader = new StreamReader(stream);
        return JsonSerializer.Deserialize<Document>(await reader.ReadToEndAsync(ct).ConfigureAwait(false), Json)
            ?? throw new InvalidDataException("Session index is empty or invalid.");
    }

    private (DateTime WriteUtc, long Length)? Stamp()
    {
        var info = new FileInfo(_path);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : null;
    }

    private void Remember(Document written)
    {
        if (Stamp() is { } stamp) { _cached = written; _cachedStamp = stamp; }
        else _cached = null;
    }

    private async Task<FileStream> AcquireLeaseAsync(CancellationToken ct, bool requireExistingDirectory = false)
    {
        if (!requireExistingDirectory) Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < until) { await Task.Delay(25, ct).ConfigureAwait(false); }
            catch (IOException ex)
            {
                throw new TimeoutException("Another Talavine Code process is holding the session list. Close it or wait, then retry.", ex);
            }
        }
    }

    // Keep the saved checkout and selector fixed from validation through local command admission.
    internal Task<FileStream> AcquireControlAdmissionAsync(CancellationToken ct) => AcquireLeaseAsync(ct);

    private static void Touch(List<string> recent, string root)
    {
        recent.RemoveAll(r => string.Equals(r, root, StringComparison.OrdinalIgnoreCase));
        recent.Insert(0, root);
        if (recent.Count > 20) recent.RemoveRange(20, recent.Count - 20);
    }

    private static string Normalize(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private sealed class Document
    {
        // Console sessions choose their own ID before first send. A delayed send may not
        // recreate a deleted task as a fresh unrestricted task.
        public HashSet<string> DeletedSessionIds { get; set; } = new(StringComparer.Ordinal);
        public HashSet<string> PendingPayloadCleanup { get; set; } = new(StringComparer.Ordinal);
        public List<WorkspaceSessionInfo> Sessions { get; set; } = [];
        public List<string> RecentRepositories { get; set; } = [];
        public List<PendingTaskWorktree> PendingTaskWorktrees { get; set; } = [];
        public List<PendingTaskIntegration> PendingTaskIntegrations { get; set; } = [];
    }

    private sealed record PendingTaskWorktree(string TaskId, TaskWorktreeBinding Binding, string? CreationFingerprint = null);
    private sealed record PendingTaskIntegration(string TaskId, TaskWorktreeBinding Binding, TaskWorktreeReview Reviewed, string OperationId);
}
