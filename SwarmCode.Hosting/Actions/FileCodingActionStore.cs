using System.Collections.Concurrent;
using System.Text.Json;
using SwarmCore.Coding.Actions;

namespace SwarmCode.Hosting.Actions;

/// <summary>
/// File-backed store for Talavine Code Actions:
/// - Global actions: <c>&lt;SWARMCODE_HOME&gt;/actions/&lt;id&gt;/action.json</c> (+ optional <c>script.csx</c>)
/// - Project actions: <c>&lt;repo&gt;/.swarmcode/actions/&lt;id&gt;/action.json</c> (+ optional <c>script.csx</c>)
/// - Personal placement overrides: <c>&lt;SWARMCODE_HOME&gt;/action-placements.json</c>
/// - Project action approvals: <c>&lt;SWARMCODE_HOME&gt;/action-approvals.json</c>
/// Seeds the default-installed <c>build-run-test</c> action automatically unless overridden or hidden.
/// </summary>
public sealed class FileCodingActionStore : ICodingActionStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileGates = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _globalActionsRoot;
    private readonly string _placementsPath;
    private readonly string _approvalsPath;

    public FileCodingActionStore(SwarmCodeDataPaths paths)
        : this(paths.RootDirectory) { }

    public FileCodingActionStore(string dataRootDirectory)
    {
        DataRootDirectory = Path.GetFullPath(dataRootDirectory);
        _globalActionsRoot = Path.Combine(DataRootDirectory, "actions");
        _placementsPath = Path.Combine(DataRootDirectory, "action-placements.json");
        _approvalsPath = Path.Combine(DataRootDirectory, "action-approvals.json");
    }

    public string DataRootDirectory { get; }
    public string GlobalActionsDirectory => _globalActionsRoot;
    public string PlacementsFilePath => _placementsPath;
    public string ApprovalsFilePath => _approvalsPath;

    public event Action? Changed;

    public static string ProjectActionsDirectory(string repositoryRoot)
        => Path.Combine(Path.GetFullPath(repositoryRoot), ".swarmcode", "actions");

    public async Task<IReadOnlyList<CodingActionResolved>> ListAsync(string? repositoryRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var placementsDoc = await ReadJsonAsync<PlacementsDocument>(_placementsPath, ct).ConfigureAwait(false);
        var approvalsDoc = await ReadJsonAsync<ApprovalsDocument>(_approvalsPath, ct).ConfigureAwait(false);

        var items = new List<CodingActionResolved>();
        var hasCustomBuildRunTest = false;

        foreach (var def in ReadFolder(_globalActionsRoot, CodingActionScope.Global))
        {
            if (string.Equals(def.Id, CodingActionDefinition.BuildRunTestActionId, StringComparison.OrdinalIgnoreCase))
                hasCustomBuildRunTest = true;
            items.Add(Resolve(def, null, placementsDoc, approvalsDoc));
        }

        if (!hasCustomBuildRunTest)
        {
            items.Add(Resolve(CodingActionIds.CreateDefaultBuildRunTest(), null, placementsDoc, approvalsDoc));
        }

        if (!string.IsNullOrWhiteSpace(repositoryRoot) && Directory.Exists(repositoryRoot))
        {
            foreach (var def in ReadFolder(ProjectActionsDirectory(repositoryRoot), CodingActionScope.Project))
            {
                items.Add(Resolve(def, repositoryRoot, placementsDoc, approvalsDoc));
            }
        }

        return items
            .OrderBy(a => a.Scope == CodingActionScope.Project ? 0 : 1)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<CodingActionResolved?> GetAsync(string actionId, CodingActionScope? scope, string? repositoryRoot, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(actionId)) return null;
        var all = await ListAsync(repositoryRoot, ct).ConfigureAwait(false);
        if (scope is { } explicitScope)
            return all.FirstOrDefault(a => a.Scope == explicitScope && string.Equals(a.Id, actionId, StringComparison.OrdinalIgnoreCase));

        return all.FirstOrDefault(a => a.Scope == CodingActionScope.Project && string.Equals(a.Id, actionId, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(a => a.Scope == CodingActionScope.Global && string.Equals(a.Id, actionId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<CodingActionResolved> SaveAsync(CodingActionDefinition definition, string? repositoryRoot, long? expectedRevision = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!CodingActionIds.IsValid(definition.Id))
            throw new ArgumentException($"Invalid action id '{definition.Id}'. Use lowercase letters, digits, hyphens, or underscores.");
        if (definition.Scope == CodingActionScope.Project && string.IsNullOrWhiteSpace(repositoryRoot))
            throw new InvalidOperationException("Open a repository before saving a Project action.");

        var id = definition.Id.ToLowerInvariant();
        var actionDir = ActionDirectory(definition.Scope, repositoryRoot, id);
        var manifestPath = Path.Combine(actionDir, "action.json");
        var gate = FileGates.GetOrAdd(manifestPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        CodingActionDefinition saved;
        try
        {
            Directory.CreateDirectory(actionDir);
            var existing = ReadSingle(actionDir, definition.Scope);
            if (expectedRevision is { } expected)
            {
                var actual = existing?.Revision ?? 0;
                if (actual != expected)
                    throw new InvalidOperationException($"Action '{id}' was updated concurrently (expected revision {expected}, actual {actual}).");
            }

            var now = DateTimeOffset.UtcNow;
            var nextRev = existing is null ? 1 : existing.Revision + 1;
            saved = definition with
            {
                Id = id,
                Revision = nextRev,
                CreatedUtc = existing?.CreatedUtc ?? now,
                UpdatedUtc = now,
                SourcePath = manifestPath,
                IsDefaultInstalled = false,
            };

            // Store C# script in readable script.csx alongside action.json (omitting script body from manifest JSON).
            var scriptPath = Path.Combine(actionDir, "script.csx");
            if (saved.Kind == CodingActionKind.CSharp)
            {
                await WriteAtomicTextAsync(scriptPath, saved.Script ?? "", ct).ConfigureAwait(false);
            }
            else if (File.Exists(scriptPath))
            {
                try { File.Delete(scriptPath); } catch (IOException) { }
            }

            var diskManifest = saved.Kind == CodingActionKind.CSharp ? saved with { Script = null } : saved;
            await WriteAtomicJsonAsync(manifestPath, diskManifest, ct).ConfigureAwait(false);

            // Persist bounded revision snapshot for rollback.
            var revDir = Path.Combine(actionDir, "revisions");
            Directory.CreateDirectory(revDir);
            await WriteAtomicJsonAsync(Path.Combine(revDir, $"v{saved.Revision}.json"), saved, ct).ConfigureAwait(false);
            PruneOldRevisions(revDir, keep: 20);
        }
        finally { gate.Release(); }

        // User-authored saves into a project repo are automatically approved for their exact content SHA-256.
        if (saved.Scope == CodingActionScope.Project && !string.IsNullOrWhiteSpace(repositoryRoot))
        {
            await ApproveProjectActionAsync(repositoryRoot, saved.Id, saved.ComputeContentSha256(), ct).ConfigureAwait(false);
        }

        // Clear any Hidden override if the user explicitly recreated or customized this action.
        await MutateJsonAsync<PlacementsDocument>(_placementsPath, doc =>
        {
            var repoKey = NormalizeRepoKey(saved.Scope, repositoryRoot);
            doc.Overrides.RemoveAll(o => o.Scope == saved.Scope
                && string.Equals(o.RepositoryKey ?? "", repoKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(o.ActionId, saved.Id, StringComparison.OrdinalIgnoreCase)
                && o.Hidden);
        }, ct).ConfigureAwait(false);

        Changed?.Invoke();
        return (await GetAsync(saved.Id, saved.Scope, repositoryRoot, ct).ConfigureAwait(false))!;
    }

    public async Task<bool> DeleteAsync(string actionId, CodingActionScope scope, string? repositoryRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var id = actionId.ToLowerInvariant();
        if (!CodingActionIds.IsValid(id)) return false;

        var actionDir = ActionDirectory(scope, repositoryRoot, id);
        var manifestPath = Path.Combine(actionDir, "action.json");
        var existedOnDisk = Directory.Exists(actionDir);

        if (existedOnDisk)
        {
            var gate = FileGates.GetOrAdd(manifestPath, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Directory.Exists(actionDir))
                    Directory.Delete(actionDir, recursive: true);
            }
            finally { gate.Release(); }
        }

        if (!existedOnDisk && scope == CodingActionScope.Global && id == CodingActionDefinition.BuildRunTestActionId)
        {
            // Hiding the default-installed action keeps it restorable without touching app binaries.
            await SetPlacementsAsync(id, scope, repositoryRoot, [], personalOverrideOnly: true, hidden: true, ct).ConfigureAwait(false);
            return true;
        }

        if (existedOnDisk)
        {
            await MutateJsonAsync<PlacementsDocument>(_placementsPath, doc =>
            {
                var repoKey = NormalizeRepoKey(scope, repositoryRoot);
                doc.Overrides.RemoveAll(o => o.Scope == scope
                    && string.Equals(o.RepositoryKey ?? "", repoKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(o.ActionId, id, StringComparison.OrdinalIgnoreCase));
            }, ct).ConfigureAwait(false);
            Changed?.Invoke();
            return true;
        }

        return false;
    }

    public async Task<CodingActionResolved> MoveScopeAsync(string actionId, CodingActionScope fromScope, CodingActionScope toScope, string? repositoryRoot, CancellationToken ct = default)
    {
        if (fromScope == toScope)
            return await GetAsync(actionId, fromScope, repositoryRoot, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Action '{actionId}' not found in {fromScope} scope.");
        if (toScope == CodingActionScope.Project && string.IsNullOrWhiteSpace(repositoryRoot))
            throw new InvalidOperationException("Open a repository before moving an action to Project scope.");

        var existing = await GetAsync(actionId, fromScope, repositoryRoot, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Action '{actionId}' not found in {fromScope} scope.");

        var saved = await SaveAsync(existing.Definition with
        {
            Scope = toScope,
            Placements = existing.EffectivePlacements,
        }, repositoryRoot, null, ct).ConfigureAwait(false);

        if (!existing.IsDefaultInstalled)
            await DeleteAsync(actionId, fromScope, repositoryRoot, ct).ConfigureAwait(false);

        return saved;
    }

    public async Task<CodingActionResolved> SetPlacementsAsync(
        string actionId,
        CodingActionScope scope,
        string? repositoryRoot,
        IReadOnlyList<CodingActionPlacement> placements,
        bool personalOverrideOnly,
        bool hidden = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var existing = await GetAsync(actionId, scope, repositoryRoot, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Action '{actionId}' was not found in {scope} scope.");

        var repoKey = NormalizeRepoKey(scope, repositoryRoot);
        var normalizedPlacements = placements.ToArray();

        if (personalOverrideOnly || existing.IsDefaultInstalled)
        {
            await MutateJsonAsync<PlacementsDocument>(_placementsPath, doc =>
            {
                doc.Overrides.RemoveAll(o => o.Scope == scope
                    && string.Equals(o.RepositoryKey ?? "", repoKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(o.ActionId, existing.Id, StringComparison.OrdinalIgnoreCase));
                doc.Overrides.Add(new CodingActionPlacementOverride(
                    existing.Id, scope, repoKey, normalizedPlacements, hidden, DateTimeOffset.UtcNow));
            }, ct).ConfigureAwait(false);
            Changed?.Invoke();
            return (await GetAsync(existing.Id, scope, repositoryRoot, ct).ConfigureAwait(false))!;
        }

        // Direct update on the action manifest itself.
        var updatedDef = existing.Definition with { Placements = normalizedPlacements };
        var saved = await SaveAsync(updatedDef, repositoryRoot, existing.Definition.Revision, ct).ConfigureAwait(false);
        await MutateJsonAsync<PlacementsDocument>(_placementsPath, doc =>
        {
            doc.Overrides.RemoveAll(o => o.Scope == scope
                && string.Equals(o.RepositoryKey ?? "", repoKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(o.ActionId, existing.Id, StringComparison.OrdinalIgnoreCase));
            if (hidden)
            {
                doc.Overrides.Add(new CodingActionPlacementOverride(
                    existing.Id, scope, repoKey, normalizedPlacements, true, DateTimeOffset.UtcNow));
            }
        }, ct).ConfigureAwait(false);
        Changed?.Invoke();
        return (await GetAsync(saved.Id, scope, repositoryRoot, ct).ConfigureAwait(false))!;
    }

    public Task<IReadOnlyList<long>> ListRevisionsAsync(string actionId, CodingActionScope scope, string? repositoryRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var revDir = Path.Combine(ActionDirectory(scope, repositoryRoot, actionId.ToLowerInvariant()), "revisions");
        if (!Directory.Exists(revDir)) return Task.FromResult<IReadOnlyList<long>>([]);
        var list = new List<long>();
        foreach (var file in Directory.EnumerateFiles(revDir, "v*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Length > 1 && long.TryParse(name[1..], out var rev)) list.Add(rev);
        }
        list.Sort();
        return Task.FromResult<IReadOnlyList<long>>(list);
    }

    public async Task<CodingActionResolved> RollbackAsync(string actionId, CodingActionScope scope, string? repositoryRoot, long targetRevision, CancellationToken ct = default)
    {
        var id = actionId.ToLowerInvariant();
        var revPath = Path.Combine(ActionDirectory(scope, repositoryRoot, id), "revisions", $"v{targetRevision}.json");
        if (!File.Exists(revPath))
            throw new InvalidOperationException($"Revision {targetRevision} was not found for action '{id}'.");
        var snapshot = await ReadJsonNullableAsync<CodingActionDefinition>(revPath, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Revision {targetRevision} for '{id}' could not be read.");
        return await SaveAsync(snapshot with { Scope = scope }, repositoryRoot, null, ct).ConfigureAwait(false);
    }

    public async Task ApproveProjectActionAsync(string repositoryRoot, string actionId, string contentSha256, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot)) return;
        var repoKey = NormalizeRepoKey(CodingActionScope.Project, repositoryRoot);
        var id = actionId.ToLowerInvariant();
        var sha = contentSha256.ToLowerInvariant();
        await MutateJsonAsync<ApprovalsDocument>(_approvalsPath, doc =>
        {
            doc.Approvals.RemoveAll(a => string.Equals(a.RepositoryKey, repoKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.ActionId, id, StringComparison.OrdinalIgnoreCase));
            doc.Approvals.Add(new ApprovalEntry(repoKey, id, sha, DateTimeOffset.UtcNow));
        }, ct).ConfigureAwait(false);
        Changed?.Invoke();
    }

    public async Task<bool> IsProjectActionApprovedAsync(string repositoryRoot, string actionId, string contentSha256, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot)) return false;
        var repoKey = NormalizeRepoKey(CodingActionScope.Project, repositoryRoot);
        var doc = await ReadJsonAsync<ApprovalsDocument>(_approvalsPath, ct).ConfigureAwait(false);
        return doc.Approvals.Any(a =>
            string.Equals(a.RepositoryKey, repoKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.ActionId, actionId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.ContentSha256, contentSha256, StringComparison.OrdinalIgnoreCase));
    }

    private string ActionDirectory(CodingActionScope scope, string? repositoryRoot, string id)
        => scope == CodingActionScope.Global
            ? Path.Combine(_globalActionsRoot, id)
            : Path.Combine(ProjectActionsDirectory(repositoryRoot ?? throw new InvalidOperationException("Repository root required for Project action.")), id);

    private static string NormalizeRepoKey(CodingActionScope scope, string? repositoryRoot)
        => scope == CodingActionScope.Global || string.IsNullOrWhiteSpace(repositoryRoot)
            ? ""
            : Path.GetFullPath(repositoryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();

    private static IEnumerable<CodingActionDefinition> ReadFolder(string rootDir, CodingActionScope scope)
    {
        if (!Directory.Exists(rootDir)) yield break;
        string[] subdirs;
        try { subdirs = Directory.GetDirectories(rootDir); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }

        foreach (var dir in subdirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var def = ReadSingle(dir, scope);
            if (def is not null) yield return def;
        }
    }

    private static CodingActionDefinition? ReadSingle(string actionDir, CodingActionScope scope)
    {
        var manifestPath = Path.Combine(actionDir, "action.json");
        if (!File.Exists(manifestPath)) return null;
        try
        {
            var json = File.ReadAllText(manifestPath);
            var def = JsonSerializer.Deserialize<CodingActionDefinition>(json, CodingActionJson.Options);
            if (def is null || !CodingActionIds.IsValid(def.Id)) return null;

            string? script = def.Script;
            var scriptPath = Path.Combine(actionDir, "script.csx");
            if (def.Kind == CodingActionKind.CSharp && File.Exists(scriptPath))
            {
                script = File.ReadAllText(scriptPath);
            }

            return def with
            {
                Id = def.Id.ToLowerInvariant(),
                Scope = scope,
                Script = script,
                SourcePath = manifestPath,
                IsDefaultInstalled = false,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static CodingActionResolved Resolve(
        CodingActionDefinition def,
        string? repositoryRoot,
        PlacementsDocument placementsDoc,
        ApprovalsDocument approvalsDoc)
    {
        var repoKey = NormalizeRepoKey(def.Scope, repositoryRoot);
        var sha = def.ComputeContentSha256();
        var ov = placementsDoc.Overrides.FirstOrDefault(o =>
            o.Scope == def.Scope
            && string.Equals(o.RepositoryKey ?? "", repoKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(o.ActionId, def.Id, StringComparison.OrdinalIgnoreCase));

        var effective = ov is not null ? ov.Placements : def.Placements;
        var hidden = ov?.Hidden == true;
        var needsApproval = def.Scope == CodingActionScope.Project && !string.IsNullOrEmpty(repoKey)
            && !approvalsDoc.Approvals.Any(a =>
                string.Equals(a.RepositoryKey, repoKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.ActionId, def.Id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.ContentSha256, sha, StringComparison.OrdinalIgnoreCase));

        return new CodingActionResolved(def, effective, ov is not null, hidden, needsApproval, sha);
    }

    private static void PruneOldRevisions(string revDir, int keep)
    {
        try
        {
            var files = Directory.GetFiles(revDir, "v*.json")
                .Select(f => (Path: f, Rev: long.TryParse(Path.GetFileNameWithoutExtension(f)[1..], out var r) ? r : 0L))
                .OrderByDescending(x => x.Rev)
                .Skip(keep)
                .ToArray();
            foreach (var old in files)
            {
                try { File.Delete(old.Path); } catch (IOException) { }
            }
        }
        catch (IOException) { }
    }

    private static async Task<T> ReadJsonAsync<T>(string path, CancellationToken ct) where T : class, new()
        => await ReadJsonNullableAsync<T>(path, ct).ConfigureAwait(false) ?? new T();

    private static async Task<T?> ReadJsonNullableAsync<T>(string path, CancellationToken ct) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return await JsonSerializer.DeserializeAsync<T>(stream, CodingActionJson.Options, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task MutateJsonAsync<T>(string path, Action<T> mutate, CancellationToken ct) where T : class, new()
    {
        var gate = FileGates.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var doc = await ReadJsonAsync<T>(path, ct).ConfigureAwait(false);
            mutate(doc);
            await WriteAtomicJsonAsync(path, doc, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private static async Task WriteAtomicJsonAsync<T>(string path, T value, CancellationToken ct)
    {
        var text = JsonSerializer.Serialize(value, CodingActionJson.Options);
        await WriteAtomicTextAsync(path, text, ct).ConfigureAwait(false);
    }

    private static async Task WriteAtomicTextAsync(string path, string text, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, text, ct).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private sealed class PlacementsDocument
    {
        public List<CodingActionPlacementOverride> Overrides { get; set; } = [];
    }

    private sealed record ApprovalEntry(string RepositoryKey, string ActionId, string ContentSha256, DateTimeOffset ApprovedUtc);

    private sealed class ApprovalsDocument
    {
        public List<ApprovalEntry> Approvals { get; set; } = [];
    }
}
