using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Crystals;
using SwarmCore.Coding.Procedures;

namespace SwarmCore.Coding.Actions;

/// <summary>
/// File-backed store for Talavine Code Crystals:
/// - Global Crystals: <c>&lt;dataRoot&gt;/crystals/&lt;slug&gt;.crystal.json</c> (or <c>&lt;id&gt;/crystal.json</c> + <c>script.csx</c>)
///   and portable user-global Crystals in <c>~/.agent-crystals/crystals/*.crystal.json</c> (or <c>&lt;slug&gt;/&lt;slug&gt;.crystal.json</c>)
/// - Project/workspace Crystals: <c>&lt;repo&gt;/.crystals/*.crystal.json</c> and <c>&lt;repo&gt;/.crystals/&lt;slug&gt;/&lt;slug&gt;.crystal.json</c>
///   (with optional sibling <c>SKILL.md</c>), plus non-portable <c>&lt;repo&gt;/.crystals/&lt;id&gt;/crystal.json</c>
/// - Personal placement overrides: <c>&lt;dataRoot&gt;/crystal-placements.json</c>
/// - Project approvals: <c>&lt;dataRoot&gt;/workflow-crystal-approvals.json</c>
/// - Revision snapshots: <c>&lt;dataRoot&gt;/crystal-revisions/...</c> (never inside the Git repo)
/// Coding hosts set <paramref name="seedBuiltInBuildRunTest"/> to true; general assistant hosts pass false.
/// </summary>
public class FileCodingActionStore : ICodingActionStore
{
    private const long MaxCrystalFileBytes = 512 * 1024;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> FileGates = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _globalCrystalsRoot;
    private readonly string? _portableGlobalCrystalsRoot;
    private readonly string _placementsPath;
    private readonly string _approvalsPath;
    private readonly string _revisionsRoot;
    private readonly bool _seedBuiltInBuildRunTest;

    public FileCodingActionStore(
        string dataRootDirectory,
        bool seedBuiltInBuildRunTest = true,
        string? portableGlobalCrystalsDirectory = null)
    {
        DataRootDirectory = Path.GetFullPath(dataRootDirectory);
        _globalCrystalsRoot = Path.Combine(DataRootDirectory, "crystals");
        _portableGlobalCrystalsRoot = ResolvePortableGlobalDirectory(portableGlobalCrystalsDirectory);
        _placementsPath = Path.Combine(DataRootDirectory, "crystal-placements.json");
        _approvalsPath = Path.Combine(DataRootDirectory, "workflow-crystal-approvals.json");
        _revisionsRoot = Path.Combine(DataRootDirectory, "crystal-revisions");
        _seedBuiltInBuildRunTest = seedBuiltInBuildRunTest;
    }

    public string DataRootDirectory { get; }
    public string GlobalCrystalsDirectory => _globalCrystalsRoot;
    public string? PortableGlobalCrystalsDirectory => _portableGlobalCrystalsRoot;
    public string PlacementsFilePath => _placementsPath;
    public string ApprovalsFilePath => _approvalsPath;

    public event Action? Changed;

    public static string ProjectCrystalsDirectory(string repositoryRoot)
        => Path.Combine(Path.GetFullPath(repositoryRoot), ".crystals");

    public async Task<IReadOnlyList<CodingActionResolved>> ListAsync(string? repositoryRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var placementsDoc = await ReadJsonAsync<PlacementsDocument>(_placementsPath, ct).ConfigureAwait(false);
        var approvalsDoc = await ReadJsonAsync<ApprovalsDocument>(_approvalsPath, ct).ConfigureAwait(false);

        var items = new List<CodingActionResolved>();
        var seenGlobalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasCustomBuildRunTest = false;

        foreach (var def in await ReadFolderAsync(_globalCrystalsRoot, CodingActionScope.Global, repositoryRoot: null, ct).ConfigureAwait(false))
        {
            if (!seenGlobalIds.Add(def.Id)) continue;
            if (string.Equals(def.Id, CodingActionDefinition.BuildRunTestActionId, StringComparison.OrdinalIgnoreCase))
                hasCustomBuildRunTest = true;
            items.Add(Resolve(def, null, placementsDoc, approvalsDoc));
        }

        if (!string.IsNullOrWhiteSpace(_portableGlobalCrystalsRoot)
            && !string.Equals(_portableGlobalCrystalsRoot, _globalCrystalsRoot, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var def in await ReadFolderAsync(_portableGlobalCrystalsRoot, CodingActionScope.Global, repositoryRoot: null, ct).ConfigureAwait(false))
            {
                if (!seenGlobalIds.Add(def.Id)) continue;
                if (string.Equals(def.Id, CodingActionDefinition.BuildRunTestActionId, StringComparison.OrdinalIgnoreCase))
                    hasCustomBuildRunTest = true;
                items.Add(Resolve(def, null, placementsDoc, approvalsDoc));
            }
        }

        if (_seedBuiltInBuildRunTest && !hasCustomBuildRunTest)
        {
            items.Add(Resolve(CodingActionIds.CreateDefaultBuildRunTest(), null, placementsDoc, approvalsDoc));
        }

        if (!string.IsNullOrWhiteSpace(repositoryRoot) && Directory.Exists(repositoryRoot))
        {
            foreach (var def in await ReadFolderAsync(ProjectCrystalsDirectory(repositoryRoot), CodingActionScope.Project, repositoryRoot, ct).ConfigureAwait(false))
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
            throw new ArgumentException($"Invalid Crystal id '{definition.Id}'. Use lowercase letters, digits, hyphens, or underscores.");
        if (definition.Scope == CodingActionScope.Project && string.IsNullOrWhiteSpace(repositoryRoot))
            throw new InvalidOperationException("Open a repository before saving a Project Crystal.");

        var (secretOk, secretError) = CodingActionCrystalBridge.ValidateNoHardcodedSecrets(definition);
        if (!secretOk)
            throw new ArgumentException(secretError ?? "Crystal failed Zero-Secret validation.", nameof(definition));

        string? validatedCrystalJson = null;
        CrystalDocument? parsedCrystal = null;
        if (definition.Kind == CodingActionKind.Crystal)
        {
            if (string.IsNullOrWhiteSpace(definition.CrystalJson))
                throw new ArgumentException("Crystal requires a valid crystal/0.1 JSON document.", nameof(definition));
            if (!CodingActionCrystalBridge.TryToPortableCrystal(definition, out parsedCrystal, out validatedCrystalJson, out var exportErr, indented: true)
                || parsedCrystal is null || validatedCrystalJson is null)
            {
                throw new ArgumentException(exportErr ?? "Invalid crystal/0.1 document.", nameof(definition));
            }
            if (!CodingActionCrystalBridge.TryExtractSynthesisGuidance(
                    parsedCrystal, definition.SourcePath, repositoryRoot, protectedPaths: null, out _, out _, out var synthErr))
            {
                throw new ArgumentException(synthErr ?? "Crystal synthesis guidance failed validation.", nameof(definition));
            }
        }

        var id = definition.Id.ToLowerInvariant();
        var scopeRoot = ScopeDirectory(definition.Scope, repositoryRoot);
        var crystalDir = Path.Combine(scopeRoot, id);
        var manifestPath = Path.Combine(crystalDir, "crystal.json");
        var flatPortablePath = Path.Combine(scopeRoot, $"{id}.crystal.json");
        var bundlePortablePath = Path.Combine(crystalDir, $"{id}.crystal.json");
        var revDir = RevisionDirectory(definition.Scope, repositoryRoot, id);
        var gateKey = CrystalGateKey(scopeRoot, id);

        var gate = FileGates.GetOrAdd(gateKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        CodingActionDefinition saved;
        string? existingSha;
        try
        {
            if (CodingCrystalPathSecurity.IsExistingReparsePoint(scopeRoot))
                throw new UnauthorizedAccessException($"Reparse point / symlink is not allowed at '{scopeRoot}'.");
            Directory.CreateDirectory(scopeRoot);
            var existing = await ReadExistingForSaveUnlockedAsync(
                definition.Scope, repositoryRoot, id, scopeRoot, crystalDir, flatPortablePath, bundlePortablePath, ct).ConfigureAwait(false);
            existingSha = existing?.ComputeContentSha256();
            if (expectedRevision is { } expected)
            {
                var actual = existing?.Revision ?? 0;
                if (actual != expected)
                    throw new InvalidOperationException($"Crystal '{id}' was updated concurrently (expected revision {expected}, actual {actual}).");
            }

            var now = DateTimeOffset.UtcNow;
            var nextRev = existing is null ? 1 : existing.Revision + 1;

            string targetSourcePath;
            string? skillSha = null;
            if (definition.Kind == CodingActionKind.Crystal)
            {
                var bundleAllowed = Directory.Exists(crystalDir) && !CodingCrystalPathSecurity.IsExistingReparsePoint(crystalDir);
                var useBundlePath = bundleAllowed && File.Exists(bundlePortablePath) && !CodingCrystalPathSecurity.IsExistingReparsePoint(bundlePortablePath);
                targetSourcePath = useBundlePath ? bundlePortablePath : flatPortablePath;
                if (CodingCrystalPathSecurity.IsExistingReparsePoint(targetSourcePath))
                    throw new UnauthorizedAccessException($"Reparse point / symlink is not allowed at '{targetSourcePath}'.");
                if (!useBundlePath && IsMarkdownDocCrystalFile(targetSourcePath))
                    throw new InvalidOperationException($"Cannot save workflow Crystal '{id}' at '{targetSourcePath}' because a Doc / Knowledge Crystal (markdown-crystal/0.2) already exists at that path.");

                if (parsedCrystal is not null)
                {
                    var skillWorkingRoot = definition.Scope == CodingActionScope.Project ? repositoryRoot : null;
                    CodingActionCrystalBridge.TryExtractSynthesisGuidance(
                        parsedCrystal, targetSourcePath, skillWorkingRoot, protectedPaths: null, out _, out skillSha, out _);
                }

                saved = definition with
                {
                    Id = id,
                    CrystalJson = validatedCrystalJson,
                    Script = null,
                    Steps = null,
                    Revision = nextRev,
                    CreatedUtc = existing?.CreatedUtc ?? now,
                    UpdatedUtc = now,
                    SourcePath = targetSourcePath,
                    IsDefaultInstalled = false,
                    SynthesisSkillSha256 = skillSha,
                };

                await WriteAtomicTextAsync(targetSourcePath, saved.CrystalJson ?? "", ct).ConfigureAwait(false);

                // Clean up non-portable folder manifest if switching from C#/Commands to portable Crystal.
                if (!useBundlePath && !CodingCrystalPathSecurity.IsExistingReparsePoint(crystalDir) && File.Exists(manifestPath))
                {
                    DeleteLegacyManifestFolderIfEmpty(crystalDir);
                }
            }
            else
            {
                targetSourcePath = manifestPath;
                if (CodingCrystalPathSecurity.IsExistingReparsePoint(crystalDir))
                    throw new UnauthorizedAccessException($"Reparse point / symlink is not allowed at '{crystalDir}'.");
                Directory.CreateDirectory(crystalDir);
                if (CodingCrystalPathSecurity.IsExistingReparsePoint(manifestPath))
                    throw new UnauthorizedAccessException($"Reparse point / symlink is not allowed at '{manifestPath}'.");
                saved = definition with
                {
                    Id = id,
                    CrystalJson = null,
                    Revision = nextRev,
                    CreatedUtc = existing?.CreatedUtc ?? now,
                    UpdatedUtc = now,
                    SourcePath = manifestPath,
                    IsDefaultInstalled = false,
                    SynthesisSkillSha256 = null,
                };

                var scriptPath = Path.Combine(crystalDir, "script.csx");
                if (saved.Kind == CodingActionKind.CSharp)
                {
                    await WriteAtomicTextAsync(scriptPath, saved.Script ?? "", ct).ConfigureAwait(false);
                }
                else if (File.Exists(scriptPath))
                {
                    try { File.Delete(scriptPath); } catch (IOException) { }
                }

                var diskManifest = saved.Kind == CodingActionKind.CSharp
                    ? saved with { Script = null, CrystalJson = null }
                    : saved with { CrystalJson = null };
                await WriteAtomicJsonAsync(manifestPath, diskManifest, ct).ConfigureAwait(false);

                // Clean up stale portable .crystal.json if replacing a portable Crystal with C#/Commands.
                await DeleteMatchingPortableCrystalFilesAsync(scopeRoot, crystalDir, id, ct).ConfigureAwait(false);
            }

            // Always store revision snapshots outside the Git repository under <dataRoot>/crystal-revisions/.
            Directory.CreateDirectory(revDir);
            await WriteAtomicJsonAsync(Path.Combine(revDir, $"v{saved.Revision}.json"), saved, ct).ConfigureAwait(false);
            PruneOldRevisions(revDir, keep: 20);
        }
        finally { gate.Release(); }

        if (autoApproveProject && saved.Scope == CodingActionScope.Project && !string.IsNullOrWhiteSpace(repositoryRoot))
        {
            await ApproveProjectActionAsync(repositoryRoot, saved.Id, saved.ComputeContentSha256(), ct).ConfigureAwait(false);
        }
        else if (saved.Scope == CodingActionScope.Global && saved.Kind != CodingActionKind.BuiltIn)
        {
            var newSha = saved.ComputeContentSha256();
            await MutateJsonAsync<ApprovalsDocument>(_approvalsPath, doc =>
            {
                if (autoApproveProject)
                {
                    doc.PendingGlobalApprovals.RemoveAll(p => string.Equals(p.ActionId, saved.Id, StringComparison.OrdinalIgnoreCase));
                    return;
                }

                var wasPending = doc.PendingGlobalApprovals.Any(p => string.Equals(p.ActionId, saved.Id, StringComparison.OrdinalIgnoreCase));
                if (existingSha is null || !string.Equals(existingSha, newSha, StringComparison.OrdinalIgnoreCase) || wasPending)
                {
                    doc.PendingGlobalApprovals.RemoveAll(p => string.Equals(p.ActionId, saved.Id, StringComparison.OrdinalIgnoreCase));
                    doc.PendingGlobalApprovals.Add(new PendingGlobalApprovalEntry(saved.Id, newSha, DateTimeOffset.UtcNow));
                }
            }, ct).ConfigureAwait(false);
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

        var scopeRoot = scope == CodingActionScope.Global
            ? _globalCrystalsRoot
            : (!string.IsNullOrWhiteSpace(repositoryRoot) ? ProjectCrystalsDirectory(repositoryRoot) : null);

        var existedOnDisk = false;
        if (!string.IsNullOrWhiteSpace(scopeRoot) && Directory.Exists(scopeRoot) && !CodingCrystalPathSecurity.IsExistingReparsePoint(scopeRoot))
        {
            var gate = FileGates.GetOrAdd(CrystalGateKey(scopeRoot, id), _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var crystalDir = Path.Combine(scopeRoot, id);
                var manifestPath = Path.Combine(crystalDir, "crystal.json");
                var bundlePortablePath = Path.Combine(crystalDir, $"{id}.crystal.json");

                if (Directory.Exists(crystalDir) && !CodingCrystalPathSecurity.IsExistingReparsePoint(crystalDir))
                {
                    var hasWorkflowFiles = File.Exists(manifestPath) || IsPortableWorkflowCrystalFile(bundlePortablePath);
                    if (hasWorkflowFiles)
                    {
                        Directory.Delete(crystalDir, recursive: true);
                        existedOnDisk = true;
                    }
                }

                if (await DeleteMatchingPortableCrystalFilesAsync(scopeRoot, crystalDir: null, id, ct).ConfigureAwait(false))
                    existedOnDisk = true;
            }
            finally { gate.Release(); }
        }

        if (!existedOnDisk && _seedBuiltInBuildRunTest && scope == CodingActionScope.Global && id == CodingActionDefinition.BuildRunTestActionId)
        {
            await SetPlacementsAsync(id, scope, repositoryRoot, [], personalOverrideOnly: true, hidden: true, ct).ConfigureAwait(false);
            return true;
        }

        if (existedOnDisk)
        {
            var revDir = RevisionDirectory(scope, repositoryRoot, id);
            if (Directory.Exists(revDir))
            {
                try { Directory.Delete(revDir, recursive: true); } catch (IOException) { }
            }

            if (scope == CodingActionScope.Global)
            {
                await MutateJsonAsync<ApprovalsDocument>(_approvalsPath, doc =>
                {
                    doc.PendingGlobalApprovals.RemoveAll(p => string.Equals(p.ActionId, id, StringComparison.OrdinalIgnoreCase));
                }, ct).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(repositoryRoot))
            {
                var repoKey = NormalizeRepoKey(scope, repositoryRoot);
                await MutateJsonAsync<ApprovalsDocument>(_approvalsPath, doc =>
                {
                    doc.Approvals.RemoveAll(a => string.Equals(a.RepositoryKey, repoKey, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(a.ActionId, id, StringComparison.OrdinalIgnoreCase));
                }, ct).ConfigureAwait(false);
            }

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
            throw new ArgumentException($"Invalid Crystal id '{actionId}'.", nameof(actionId));
        if (fromScope == toScope)
            return await GetAsync(actionId, fromScope, repositoryRoot, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Crystal '{actionId}' not found in {fromScope} scope.");
        if (toScope == CodingActionScope.Project && string.IsNullOrWhiteSpace(repositoryRoot))
            throw new InvalidOperationException("Open a repository before moving a Crystal to Project scope.");

        var existing = await GetAsync(actionId, fromScope, repositoryRoot, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Crystal '{actionId}' not found in {fromScope} scope.");

        if (fromScope == CodingActionScope.Project && toScope == CodingActionScope.Global && existing.NeedsRepoApproval)
            throw new InvalidOperationException($"Cannot move unapproved project Crystal '{existing.Name}' to global scope. Approve it first.");

        var effectiveAutoApprove = autoApproveProject && !existing.NeedsRepoApproval;
        var saved = await SaveAsync(existing.Definition with
        {
            Scope = toScope,
            Placements = existing.EffectivePlacements,
        }, repositoryRoot, null, ct, autoApproveProject: effectiveAutoApprove).ConfigureAwait(false);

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
            throw new ArgumentException($"Invalid Crystal id '{actionId}'.", nameof(actionId));
        var existing = await GetAsync(actionId, scope, repositoryRoot, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Crystal '{actionId}' was not found in {scope} scope.");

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
            throw new ArgumentException($"Invalid Crystal id '{actionId}'.", nameof(actionId));

        var revDir = RevisionDirectory(scope, repositoryRoot, id);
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
            throw new ArgumentException($"Invalid Crystal id '{actionId}'.", nameof(actionId));
        if (targetRevision < 1)
            throw new ArgumentOutOfRangeException(nameof(targetRevision), "Target revision must be >= 1.");

        var scopeRoot = ScopeDirectory(scope, repositoryRoot);
        var revDir = RevisionDirectory(scope, repositoryRoot, id);
        var revPath = Path.Combine(revDir, $"v{targetRevision}.json");

        CodingActionDefinition snapshot;
        long? expectedRevision;
        var gate = FileGates.GetOrAdd(CrystalGateKey(scopeRoot, id), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(revPath) || CodingCrystalPathSecurity.IsExistingReparsePoint(revPath))
                throw new InvalidOperationException($"Revision {targetRevision} was not found for Crystal '{id}'.");
            if (new FileInfo(revPath).Length > MaxCrystalFileBytes)
                throw new InvalidOperationException($"Revision {targetRevision} for '{id}' exceeds maximum allowed size.");
            snapshot = await ReadJsonNullableAsync<CodingActionDefinition>(revPath, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Revision {targetRevision} for '{id}' could not be read.");
            var currentList = await ReadFolderAsync(scopeRoot, scope, repositoryRoot, ct).ConfigureAwait(false);
            expectedRevision = currentList.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase))?.Revision;
        }
        finally { gate.Release(); }

        return await SaveAsync(snapshot with { Id = id, Scope = scope }, repositoryRoot, expectedRevision, ct, autoApproveProject: autoApproveProject).ConfigureAwait(false);
    }

    public async Task ApproveProjectActionAsync(string repositoryRoot, string actionId, string contentSha256, CancellationToken ct = default)
    {
        var id = actionId.ToLowerInvariant();
        var sha = contentSha256.ToLowerInvariant();
        var hasRepo = !string.IsNullOrWhiteSpace(repositoryRoot);
        var repoKey = hasRepo ? NormalizeRepoKey(CodingActionScope.Project, repositoryRoot) : "";
        await MutateJsonAsync<ApprovalsDocument>(_approvalsPath, doc =>
        {
            doc.PendingGlobalApprovals.RemoveAll(p =>
                string.Equals(p.ActionId, id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.ContentSha256, sha, StringComparison.OrdinalIgnoreCase));
            if (hasRepo)
            {
                doc.Approvals.RemoveAll(a => string.Equals(a.RepositoryKey, repoKey, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(a.ActionId, id, StringComparison.OrdinalIgnoreCase));
                doc.Approvals.Add(new ApprovalEntry(repoKey, id, sha, DateTimeOffset.UtcNow));
            }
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

    private string ScopeDirectory(CodingActionScope scope, string? repositoryRoot)
        => scope == CodingActionScope.Global
            ? _globalCrystalsRoot
            : ProjectCrystalsDirectory(repositoryRoot ?? throw new InvalidOperationException("Repository root required for Project Crystal."));

    private string RevisionDirectory(CodingActionScope scope, string? repositoryRoot, string id)
    {
        var normalized = id?.ToLowerInvariant() ?? "";
        if (!CodingActionIds.IsValid(normalized))
            throw new ArgumentException($"Invalid Crystal id '{id}'.", nameof(id));
        if (scope == CodingActionScope.Global)
            return Path.Combine(_revisionsRoot, "global", normalized);

        var repoKey = NormalizeRepoKey(CodingActionScope.Project, repositoryRoot);
        var repoHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(repoKey)))[..16].ToLowerInvariant();
        return Path.Combine(_revisionsRoot, "project", repoHash, normalized);
    }

    private async Task<CodingActionDefinition?> ReadExistingForSaveUnlockedAsync(
        CodingActionScope scope,
        string? repositoryRoot,
        string id,
        string scopeRoot,
        string crystalDir,
        string flatPortablePath,
        string bundlePortablePath,
        CancellationToken ct)
    {
        var manifest = ReadSingleUnlocked(crystalDir, scope);
        if (manifest is not null)
            return manifest;

        if (File.Exists(bundlePortablePath) && !CodingCrystalPathSecurity.IsExistingReparsePoint(bundlePortablePath))
        {
            var bundle = TryReadPortableCrystalFile(bundlePortablePath, scope, repositoryRoot, expectedFolderSlug: id);
            if (bundle is not null)
                return await AttachRevisionMetadataAsync(bundle, scope, repositoryRoot, ct).ConfigureAwait(false);
        }

        if (File.Exists(flatPortablePath) && !CodingCrystalPathSecurity.IsExistingReparsePoint(flatPortablePath))
        {
            var flat = TryReadPortableCrystalFile(flatPortablePath, scope, repositoryRoot, expectedFolderSlug: null);
            if (flat is not null)
                return await AttachRevisionMetadataAsync(flat, scope, repositoryRoot, ct).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<CodingActionDefinition> AttachRevisionMetadataAsync(
        CodingActionDefinition def,
        CodingActionScope scope,
        string? repositoryRoot,
        CancellationToken ct)
    {
        var revDir = RevisionDirectory(scope, repositoryRoot, def.Id);
        if (!Directory.Exists(revDir) || CodingCrystalPathSecurity.IsExistingReparsePoint(revDir))
            return def;

        long latestRev = 0;
        string? latestFile = null;
        foreach (var file in Directory.EnumerateFiles(revDir, "v*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Length > 1 && long.TryParse(name[1..], out var rev) && rev > latestRev)
            {
                latestRev = rev;
                latestFile = file;
            }
        }
        if (latestFile is null) return def;

        var prev = await ReadJsonNullableAsync<CodingActionDefinition>(latestFile, ct).ConfigureAwait(false);
        return prev is null
            ? def
            : def with { Revision = prev.Revision, CreatedUtc = prev.CreatedUtc };
    }

    private static void DeleteLegacyManifestFolderIfEmpty(string crystalDir)
    {
        try
        {
            var manifestPath = Path.Combine(crystalDir, "crystal.json");
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
            var scriptPath = Path.Combine(crystalDir, "script.csx");
            if (File.Exists(scriptPath)) File.Delete(scriptPath);
            if (Directory.Exists(crystalDir) && !Directory.EnumerateFileSystemEntries(crystalDir).Any())
                Directory.Delete(crystalDir);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task<bool> DeleteMatchingPortableCrystalFilesAsync(
        string scopeRoot,
        string? crystalDir,
        string id,
        CancellationToken ct)
    {
        var removedAny = false;
        if (Directory.Exists(scopeRoot) && !CodingCrystalPathSecurity.IsExistingReparsePoint(scopeRoot))
        {
            var rootGate = FileGates.GetOrAdd(scopeRoot, _ => new SemaphoreSlim(1, 1));
            await rootGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                foreach (var crystalFile in Directory.EnumerateFiles(scopeRoot, "*.crystal.json").ToArray())
                {
                    if (CodingCrystalPathSecurity.IsExistingReparsePoint(crystalFile)) continue;
                    if (!IsPortableWorkflowCrystalFile(crystalFile)) continue;
                    if (TryReadBoundedText(crystalFile, out var raw) && raw is not null
                        && CodingActionCrystalBridge.TryFromPortableCrystal(raw, CodingActionScope.Project, overrideId: null, out var parsed, out _)
                        && parsed is not null
                        && string.Equals(parsed.Id, id, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(crystalFile); removedAny = true; }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                }
            }
            finally { rootGate.Release(); }
        }

        if (!string.IsNullOrWhiteSpace(crystalDir) && Directory.Exists(crystalDir) && !CodingCrystalPathSecurity.IsExistingReparsePoint(crystalDir))
        {
            foreach (var crystalFile in Directory.EnumerateFiles(crystalDir, "*.crystal.json").ToArray())
            {
                if (CodingCrystalPathSecurity.IsExistingReparsePoint(crystalFile)) continue;
                if (!IsPortableWorkflowCrystalFile(crystalFile)) continue;
                try { File.Delete(crystalFile); removedAny = true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        return removedAny;
    }

    private static string? ResolvePortableGlobalDirectory(string? configured)
    {
        if (configured is not null)
            return string.IsNullOrWhiteSpace(configured) ? null : Path.GetFullPath(configured);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home)
            ? null
            : Path.GetFullPath(Path.Combine(home, ".agent-crystals", "crystals"));
    }

    private static string NormalizeRepoKey(CodingActionScope scope, string? repositoryRoot)
        => scope == CodingActionScope.Global || string.IsNullOrWhiteSpace(repositoryRoot)
            ? ""
            : Path.GetFullPath(repositoryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();

    private async Task<IReadOnlyList<CodingActionDefinition>> ReadFolderAsync(
        string rootDir,
        CodingActionScope scope,
        string? repositoryRoot,
        CancellationToken ct)
    {
        if (!Directory.Exists(rootDir) || CodingCrystalPathSecurity.IsExistingReparsePoint(rootDir)) return [];

        var results = new List<CodingActionDefinition>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string[] subdirs;
        try { subdirs = Directory.GetDirectories(rootDir); }
        catch (IOException) { subdirs = []; }
        catch (UnauthorizedAccessException) { subdirs = []; }

        foreach (var dir in subdirs.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (CodingCrystalPathSecurity.IsExistingReparsePoint(dir)) continue;

            var folderName = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            // 1. Check portable bundle <rootDir>/<slug>/<slug>.crystal.json (+ optional sibling SKILL.md)
            var bundleCrystalPath = Path.Combine(dir, $"{folderName}.crystal.json");
            if (File.Exists(bundleCrystalPath) && !CodingCrystalPathSecurity.IsExistingReparsePoint(bundleCrystalPath))
            {
                var bundleDef = TryReadPortableCrystalFile(bundleCrystalPath, scope, repositoryRoot, expectedFolderSlug: folderName);
                if (bundleDef is not null && seenIds.Add(bundleDef.Id))
                {
                    results.Add(await AttachRevisionMetadataAsync(bundleDef, scope, repositoryRoot, ct).ConfigureAwait(false));
                    continue;
                }
            }

            // 2. Check non-portable manifest <rootDir>/<id>/crystal.json (+ script.csx)
            var def = await ReadSingleAsync(dir, scope, ct).ConfigureAwait(false);
            if (def is not null && seenIds.Add(def.Id))
                results.Add(def);
        }

        string[] crystalFiles;
        try { crystalFiles = Directory.GetFiles(rootDir, "*.crystal.json"); }
        catch (IOException) { return results; }
        catch (UnauthorizedAccessException) { return results; }

        foreach (var file in crystalFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (CodingCrystalPathSecurity.IsExistingReparsePoint(file)) continue;

            var def = TryReadPortableCrystalFile(file, scope, repositoryRoot, expectedFolderSlug: null);
            if (def is not null && seenIds.Add(def.Id))
                results.Add(await AttachRevisionMetadataAsync(def, scope, repositoryRoot, ct).ConfigureAwait(false));
        }

        return results;
    }

    private static CodingActionDefinition? TryReadPortableCrystalFile(
        string file,
        CodingActionScope scope,
        string? repositoryRoot,
        string? expectedFolderSlug)
    {
        try
        {
            if (!TryReadBoundedText(file, out var json) || json is null)
                return null;
            if (!IsPortableWorkflowCrystalJson(json))
                return null;
            if (!CodingActionCrystalBridge.TryFromPortableCrystal(json, scope, overrideId: null, out var parsed, out _)
                || parsed is null)
            {
                return null;
            }
            if (!string.IsNullOrWhiteSpace(expectedFolderSlug)
                && !string.Equals(parsed.Id, expectedFolderSlug, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string? skillSha = ComputeSkillHashForApproval(parsed, file, repositoryRoot);
            return parsed with
            {
                SourcePath = file,
                IsDefaultInstalled = false,
                SynthesisSkillSha256 = skillSha,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ComputeSkillHashForApproval(CodingActionDefinition parsed, string sourcePath, string? repositoryRoot)
    {
        if (string.IsNullOrWhiteSpace(parsed.CrystalJson)
            || !CrystalCodec.TryParse(parsed.CrystalJson, out var doc, out _)
            || doc is null)
        {
            return null;
        }

        if (CodingActionCrystalBridge.TryExtractSynthesisGuidance(
                doc, sourcePath, repositoryRoot, protectedPaths: null, out _, out var sha, out _))
        {
            return sha;
        }

        // Even if the sibling SKILL.md was edited to contain an invalid/secret payload,
        // fold its raw hash into SynthesisSkillSha256 so prior approval is immediately invalidated.
        try
        {
            var parentDir = Path.GetDirectoryName(sourcePath);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                var siblingSkill = Path.Combine(parentDir, "SKILL.md");
                if (File.Exists(siblingSkill) && !CodingCrystalPathSecurity.IsExistingReparsePoint(siblingSkill))
                {
                    var bytes = File.ReadAllBytes(siblingSkill);
                    return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static string CrystalGateKey(string scopeRoot, string id)
        => $"{scopeRoot}|{id.ToLowerInvariant()}";

    private static bool IsMarkdownDocCrystalFile(string path)
    {
        if (!File.Exists(path) || CodingCrystalPathSecurity.IsExistingReparsePoint(path))
            return false;
        try
        {
            if (!TryReadBoundedText(path, out var json) || json is null)
                return false;
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && !doc.RootElement.TryGetProperty("specVersion", out _)
                   && doc.RootElement.TryGetProperty("crystal", out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static bool IsPortableWorkflowCrystalFile(string path)
    {
        try
        {
            return TryReadBoundedText(path, out var json) && json is not null && IsPortableWorkflowCrystalJson(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsPortableWorkflowCrystalJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("specVersion", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<CodingActionDefinition?> ReadSingleAsync(string crystalDir, CodingActionScope scope, CancellationToken ct)
    {
        var manifestPath = Path.Combine(crystalDir, "crystal.json");
        var gate = FileGates.GetOrAdd(manifestPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return ReadSingleUnlocked(crystalDir, scope);
        }
        finally { gate.Release(); }
    }

    private static CodingActionDefinition? ReadSingleUnlocked(string crystalDir, CodingActionScope scope)
    {
        if (CodingCrystalPathSecurity.IsExistingReparsePoint(crystalDir)) return null;
        var manifestPath = Path.Combine(crystalDir, "crystal.json");
        if (!File.Exists(manifestPath) || CodingCrystalPathSecurity.IsExistingReparsePoint(manifestPath)) return null;
        try
        {
            if (!TryReadBoundedText(manifestPath, out var json) || json is null) return null;
            var def = JsonSerializer.Deserialize<CodingActionDefinition>(json, CodingActionJson.Options);
            if (def is null || !CodingActionIds.IsValid(def.Id)) return null;

            var normalizedId = def.Id.ToLowerInvariant();
            var folderName = Path.GetFileName(crystalDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.Equals(normalizedId, folderName, StringComparison.OrdinalIgnoreCase))
                return null;

            string? script = def.Script;
            var scriptPath = Path.Combine(crystalDir, "script.csx");
            if (def.Kind == CodingActionKind.CSharp && File.Exists(scriptPath))
            {
                if (CodingCrystalPathSecurity.IsExistingReparsePoint(scriptPath) || !TryReadBoundedText(scriptPath, out script))
                    return null;
            }

            string? crystalJson = def.CrystalJson;
            if (def.Kind == CodingActionKind.Crystal)
            {
                var crystalPath = Path.Combine(crystalDir, $"{normalizedId}.crystal.json");
                if (File.Exists(crystalPath))
                {
                    if (CodingCrystalPathSecurity.IsExistingReparsePoint(crystalPath) || !TryReadBoundedText(crystalPath, out crystalJson))
                        return null;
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
        if (!info.Exists || info.Length > MaxCrystalFileBytes)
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
        var needsApproval = (def.Scope == CodingActionScope.Project && !string.IsNullOrEmpty(repoKey)
            && !approvalsDoc.Approvals.Any(a =>
                string.Equals(a.RepositoryKey, repoKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.ActionId, def.Id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.ContentSha256, sha, StringComparison.OrdinalIgnoreCase)))
            || (def.Scope == CodingActionScope.Global && def.Kind != CodingActionKind.BuiltIn
                && approvalsDoc.PendingGlobalApprovals.Any(p =>
                    string.Equals(p.ActionId, def.Id, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.ContentSha256, sha, StringComparison.OrdinalIgnoreCase)));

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

    private static async Task<T> ReadJsonStrictAsync<T>(string path, CancellationToken ct) where T : class, new()
    {
        if (!File.Exists(path)) return new T();
        if (CodingCrystalPathSecurity.IsExistingReparsePoint(path))
            throw new UnauthorizedAccessException($"Reparse point / symlink is not allowed at '{path}'.");
        var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text)) return new T();
        return JsonSerializer.Deserialize<T>(text, CodingActionJson.Options)
            ?? throw new InvalidDataException($"Could not deserialize '{path}'.");
    }

    private static async Task MutateJsonAsync<T>(string path, Action<T> mutate, CancellationToken ct) where T : class, new()
    {
        var gate = FileGates.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Fail closed on corrupt/unreadable state instead of silently wiping approvals or placements.
            var doc = await ReadJsonStrictAsync<T>(path, ct).ConfigureAwait(false);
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

    private sealed record PendingGlobalApprovalEntry(string ActionId, string ContentSha256, DateTimeOffset CreatedUtc);

    private sealed class ApprovalsDocument
    {
        public List<ApprovalEntry> Approvals { get; set; } = [];
        public List<PendingGlobalApprovalEntry> PendingGlobalApprovals { get; set; } = [];
    }
}
