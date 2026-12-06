using System.Collections.Concurrent;
using System.Text.Json;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Procedures;

namespace SwarmCore.Coding.Actions;

/// <summary>
/// File-backed store for deterministic Actions:
/// - Global actions: <c>&lt;dataRoot&gt;/actions/&lt;id&gt;/action.json</c> (+ optional <c>script.csx</c> or <c>&lt;id&gt;.crystal.json</c>) and standalone <c>*.crystal.json</c>
/// - Optional project/workspace actions: <c>&lt;repo&gt;/.swarmcode/actions/&lt;id&gt;/action.json</c>
/// - Personal placement overrides: <c>&lt;dataRoot&gt;/action-placements.json</c>
/// - Project action approvals: <c>&lt;dataRoot&gt;/action-approvals.json</c>
/// Coding hosts set <paramref name="seedBuiltInBuildRunTest"/> to true; general assistant hosts pass false.
/// </summary>
public class FileCodingActionStore : ICodingActionStore
{
    private const long MaxActionFileBytes = 512 * 1024;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileGates = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _globalActionsRoot;
    private readonly string _placementsPath;
    private readonly string _approvalsPath;
    private readonly bool _seedBuiltInBuildRunTest;

    public FileCodingActionStore(string dataRootDirectory, bool seedBuiltInBuildRunTest = true)
    {
        DataRootDirectory = Path.GetFullPath(dataRootDirectory);
        _globalActionsRoot = Path.Combine(DataRootDirectory, "actions");
        _placementsPath = Path.Combine(DataRootDirectory, "action-placements.json");
        _approvalsPath = Path.Combine(DataRootDirectory, "action-approvals.json");
        _seedBuiltInBuildRunTest = seedBuiltInBuildRunTest;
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

        if (_seedBuiltInBuildRunTest && !hasCustomBuildRunTest)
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

    public async Task<CodingActionResolved> SaveAsync(
        CodingActionDefinition definition,
        string? repositoryRoot,
        long? expectedRevision = null,
        CancellationToken ct = default,
        bool autoApproveProject = true)
    {
        ct.ThrowIfCancellationRequested();
        if (!CodingActionIds.IsValid(definition.Id))
            throw new ArgumentException($"Invalid action id '{definition.Id}'. Use lowercase letters, digits, hyphens, or underscores.");
        if (definition.Scope == CodingActionScope.Project && string.IsNullOrWhiteSpace(repositoryRoot))
            throw new InvalidOperationException("Open a repository before saving a Project action.");

        var (secretOk, secretError) = CodingActionCrystalBridge.ValidateNoHardcodedSecrets(definition);
        if (!secretOk)
            throw new ArgumentException(secretError ?? "Action failed Zero-Secret validation.", nameof(definition));

        string? validatedCrystalJson = null;
        if (definition.Kind == CodingActionKind.Crystal)
        {
            if (string.IsNullOrWhiteSpace(definition.CrystalJson))
                throw new ArgumentException("Crystal action requires a valid crystal/0.1 JSON document.", nameof(definition));
            if (!CrystalCodec.TryParse(definition.CrystalJson, out var parsedCrystal, out var crystalValidation)
                || parsedCrystal is null)
            {
                var err = $"Invalid crystal/0.1 document ({crystalValidation.FirstFailureCode ?? "schema_invalid"}): {string.Join("; ", crystalValidation.Errors)}";
                throw new ArgumentException(err, nameof(definition));
            }
            validatedCrystalJson = CrystalCodec.Serialize(parsedCrystal, indented: true);
        }

        var id = definition.Id.ToLowerInvariant();
        var actionDir = ActionDirectory(definition.Scope, repositoryRoot, id);
        var manifestPath = Path.Combine(actionDir, "action.json");
        var gate = FileGates.GetOrAdd(manifestPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        CodingActionDefinition saved;
        try
        {
            Directory.CreateDirectory(actionDir);
            var existing = ReadSingleUnlocked(actionDir, definition.Scope);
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
                CrystalJson = definition.Kind == CodingActionKind.Crystal ? validatedCrystalJson : null,
                Revision = nextRev,
                CreatedUtc = existing?.CreatedUtc ?? now,
                UpdatedUtc = now,
                SourcePath = manifestPath,
                IsDefaultInstalled = false,
            };

            var scriptPath = Path.Combine(actionDir, "script.csx");
            if (saved.Kind == CodingActionKind.CSharp)
            {
                await WriteAtomicTextAsync(scriptPath, saved.Script ?? "", ct).ConfigureAwait(false);
            }
            else if (File.Exists(scriptPath))
            {
                try { File.Delete(scriptPath); } catch (IOException) { }
            }

            var crystalPath = Path.Combine(actionDir, $"{id}.crystal.json");
            if (saved.Kind == CodingActionKind.Crystal)
            {
                await WriteAtomicTextAsync(crystalPath, saved.CrystalJson ?? "", ct).ConfigureAwait(false);
            }
            else if (File.Exists(crystalPath))
            {
                try { File.Delete(crystalPath); } catch (IOException) { }
            }

            var diskManifest = saved.Kind switch
            {
                CodingActionKind.CSharp => saved with { Script = null, CrystalJson = null },
                CodingActionKind.Crystal => saved with { Script = null, CrystalJson = null },
                _ => saved with { CrystalJson = null },
            };
            await WriteAtomicJsonAsync(manifestPath, diskManifest, ct).ConfigureAwait(false);

            var revDir = Path.Combine(actionDir, "revisions");
            Directory.CreateDirectory(revDir);
            await WriteAtomicJsonAsync(Path.Combine(revDir, $"v{saved.Revision}.json"), saved, ct).ConfigureAwait(false);
            PruneOldRevisions(revDir, keep: 20);
        }
        finally { gate.Release(); }

        await DeleteMatchingStandaloneCrystalsAsync(saved.Scope, repositoryRoot, saved.Id, ct).ConfigureAwait(false);

        if (autoApproveProject && saved.Scope == CodingActionScope.Project && !string.IsNullOrWhiteSpace(repositoryRoot))
        {
            await ApproveProjectActionAsync(repositoryRoot, saved.Id, saved.ComputeContentSha256(), ct).ConfigureAwait(false);
        }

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

        if (await DeleteMatchingStandaloneCrystalsAsync(scope, repositoryRoot, id, ct).ConfigureAwait(false))
            existedOnDisk = true;

        if (!existedOnDisk && _seedBuiltInBuildRunTest && scope == CodingActionScope.Global && id == CodingActionDefinition.BuildRunTestActionId)
        {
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

    public async Task<CodingActionResolved> MoveScopeAsync(
        string actionId,
        CodingActionScope fromScope,
        CodingActionScope toScope,
        string? repositoryRoot,
        CancellationToken ct = default,
        bool autoApproveProject = true)
    {
        if (!CodingActionIds.IsValid(actionId))
            throw new ArgumentException($"Invalid action id '{actionId}'.", nameof(actionId));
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
        }, repositoryRoot, null, ct, autoApproveProject: autoApproveProject).ConfigureAwait(false);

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
        if (!CodingActionIds.IsValid(actionId))
            throw new ArgumentException($"Invalid action id '{actionId}'.", nameof(actionId));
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

        var updatedDef = existing.Definition with { Placements = normalizedPlacements };
        var saved = await SaveAsync(updatedDef, repositoryRoot, existing.Definition.Revision, ct, autoApproveProject: false).ConfigureAwait(false);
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
        var id = actionId?.ToLowerInvariant() ?? "";
        if (!CodingActionIds.IsValid(id))
            throw new ArgumentException($"Invalid action id '{actionId}'.", nameof(actionId));

        var revDir = Path.Combine(ActionDirectory(scope, repositoryRoot, id), "revisions");
        if (!Directory.Exists(revDir) || CodingCrystalPathSecurity.IsExistingReparsePoint(revDir))
            return Task.FromResult<IReadOnlyList<long>>([]);
        var list = new List<long>();
        foreach (var file in Directory.EnumerateFiles(revDir, "v*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Length > 1 && long.TryParse(name[1..], out var rev)) list.Add(rev);
        }
        list.Sort();
        return Task.FromResult<IReadOnlyList<long>>(list);
    }

    public async Task<CodingActionResolved> RollbackAsync(
        string actionId,
        CodingActionScope scope,
        string? repositoryRoot,
        long targetRevision,
        CancellationToken ct = default,
        bool autoApproveProject = true)
    {
        ct.ThrowIfCancellationRequested();
        var id = actionId?.ToLowerInvariant() ?? "";
        if (!CodingActionIds.IsValid(id))
            throw new ArgumentException($"Invalid action id '{actionId}'.", nameof(actionId));
        if (targetRevision < 1)
            throw new ArgumentOutOfRangeException(nameof(targetRevision), "Target revision must be >= 1.");

        var actionDir = ActionDirectory(scope, repositoryRoot, id);
        var manifestPath = Path.Combine(actionDir, "action.json");
        var revPath = Path.Combine(actionDir, "revisions", $"v{targetRevision}.json");

        CodingActionDefinition snapshot;
        long? expectedRevision;
        var gate = FileGates.GetOrAdd(manifestPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(revPath) || CodingCrystalPathSecurity.IsExistingReparsePoint(revPath))
                throw new InvalidOperationException($"Revision {targetRevision} was not found for action '{id}'.");
            if (new FileInfo(revPath).Length > MaxActionFileBytes)
                throw new InvalidOperationException($"Revision {targetRevision} for '{id}' exceeds maximum allowed size.");
            snapshot = await ReadJsonNullableAsync<CodingActionDefinition>(revPath, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Revision {targetRevision} for '{id}' could not be read.");
            expectedRevision = ReadSingleUnlocked(actionDir, scope)?.Revision;
        }
        finally { gate.Release(); }

        return await SaveAsync(snapshot with { Id = id, Scope = scope }, repositoryRoot, expectedRevision, ct, autoApproveProject: autoApproveProject).ConfigureAwait(false);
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
    {
        var normalized = id?.ToLowerInvariant() ?? "";
        if (!CodingActionIds.IsValid(normalized))
            throw new ArgumentException($"Invalid action id '{id}'.", nameof(id));
        return scope == CodingActionScope.Global
            ? Path.Combine(_globalActionsRoot, normalized)
            : Path.Combine(ProjectActionsDirectory(repositoryRoot ?? throw new InvalidOperationException("Repository root required for Project action.")), normalized);
    }

    private async Task<bool> DeleteMatchingStandaloneCrystalsAsync(
        CodingActionScope scope,
        string? repositoryRoot,
        string id,
        CancellationToken ct)
    {
        var parentRoot = scope == CodingActionScope.Global
            ? _globalActionsRoot
            : (!string.IsNullOrWhiteSpace(repositoryRoot) ? ProjectActionsDirectory(repositoryRoot) : null);
        if (string.IsNullOrWhiteSpace(parentRoot) || !Directory.Exists(parentRoot) || CodingCrystalPathSecurity.IsExistingReparsePoint(parentRoot))
            return false;

        var removedAny = false;
        var rootGate = FileGates.GetOrAdd(parentRoot, _ => new SemaphoreSlim(1, 1));
        await rootGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var crystalFile in Directory.EnumerateFiles(parentRoot, "*.crystal.json").ToArray())
            {
                try
                {
                    if (CodingCrystalPathSecurity.IsExistingReparsePoint(crystalFile))
                        continue;
                    if (!TryReadBoundedText(crystalFile, out var raw) || raw is null)
                        continue;
                    if (CodingActionCrystalBridge.TryFromPortableCrystal(raw, scope, overrideId: null, out var parsed, out _)
                        && parsed is not null
                        && string.Equals(parsed.Id, id, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(crystalFile);
                        removedAny = true;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        finally { rootGate.Release(); }

        return removedAny;
    }

    private static string NormalizeRepoKey(CodingActionScope scope, string? repositoryRoot)
        => scope == CodingActionScope.Global || string.IsNullOrWhiteSpace(repositoryRoot)
            ? ""
            : Path.GetFullPath(repositoryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();

    private static IEnumerable<CodingActionDefinition> ReadFolder(string rootDir, CodingActionScope scope)
    {
        if (!Directory.Exists(rootDir) || CodingCrystalPathSecurity.IsExistingReparsePoint(rootDir)) yield break;

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string[] subdirs;
        try { subdirs = Directory.GetDirectories(rootDir); }
        catch (IOException) { subdirs = []; }
        catch (UnauthorizedAccessException) { subdirs = []; }

        foreach (var dir in subdirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            if (CodingCrystalPathSecurity.IsExistingReparsePoint(dir)) continue;
            var def = ReadSingle(dir, scope);
            if (def is not null && seenIds.Add(def.Id))
                yield return def;
        }

        string[] crystalFiles;
        try { crystalFiles = Directory.GetFiles(rootDir, "*.crystal.json"); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }

        foreach (var file in crystalFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (CodingCrystalPathSecurity.IsExistingReparsePoint(file)) continue;
            CodingActionDefinition? def = null;
            try
            {
                if (TryReadBoundedText(file, out var json) && json is not null
                    && CodingActionCrystalBridge.TryFromPortableCrystal(json, scope, overrideId: null, out var parsed, out _)
                    && parsed is not null)
                {
                    def = parsed with { SourcePath = file, IsDefaultInstalled = false };
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                def = null;
            }

            if (def is not null && seenIds.Add(def.Id))
                yield return def;
        }
    }

    private static CodingActionDefinition? ReadSingle(string actionDir, CodingActionScope scope)
    {
        var manifestPath = Path.Combine(actionDir, "action.json");
        var gate = FileGates.GetOrAdd(manifestPath, _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        try
        {
            return ReadSingleUnlocked(actionDir, scope);
        }
        finally { gate.Release(); }
    }

    private static CodingActionDefinition? ReadSingleUnlocked(string actionDir, CodingActionScope scope)
    {
        if (CodingCrystalPathSecurity.IsExistingReparsePoint(actionDir)) return null;
        var manifestPath = Path.Combine(actionDir, "action.json");
        if (!File.Exists(manifestPath) || CodingCrystalPathSecurity.IsExistingReparsePoint(manifestPath)) return null;
        try
        {
            if (!TryReadBoundedText(manifestPath, out var json) || json is null) return null;
            var def = JsonSerializer.Deserialize<CodingActionDefinition>(json, CodingActionJson.Options);
            if (def is null || !CodingActionIds.IsValid(def.Id)) return null;

            var normalizedId = def.Id.ToLowerInvariant();
            var folderName = Path.GetFileName(actionDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.Equals(normalizedId, folderName, StringComparison.OrdinalIgnoreCase))
                return null;

            string? script = def.Script;
            var scriptPath = Path.Combine(actionDir, "script.csx");
            if (def.Kind == CodingActionKind.CSharp && File.Exists(scriptPath))
            {
                if (CodingCrystalPathSecurity.IsExistingReparsePoint(scriptPath) || !TryReadBoundedText(scriptPath, out script))
                    return null;
            }

            string? crystalJson = def.CrystalJson;
            if (def.Kind == CodingActionKind.Crystal)
            {
                var crystalPath = Path.Combine(actionDir, $"{normalizedId}.crystal.json");
                if (File.Exists(crystalPath))
                {
                    if (CodingCrystalPathSecurity.IsExistingReparsePoint(crystalPath) || !TryReadBoundedText(crystalPath, out crystalJson))
                        return null;
                }
                else
                {
                    var anyCrystal = Directory.EnumerateFiles(actionDir, "*.crystal.json").FirstOrDefault();
                    if (anyCrystal is not null)
                    {
                        if (CodingCrystalPathSecurity.IsExistingReparsePoint(anyCrystal) || !TryReadBoundedText(anyCrystal, out crystalJson))
                            return null;
                    }
                }
            }

            return def with
            {
                Id = normalizedId,
                Scope = scope,
                Script = script,
                CrystalJson = crystalJson,
                SourcePath = manifestPath,
                IsDefaultInstalled = false,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool TryReadBoundedText(string path, out string? content)
    {
        content = null;
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > MaxActionFileBytes)
            return false;
        content = File.ReadAllText(path);
        return true;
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
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    break;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 6)
                {
                    await Task.Delay(15 * (attempt + 1), ct).ConfigureAwait(false);
                }
            }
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
