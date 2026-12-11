using System.Collections.Concurrent;
using SwarmCore.Agent.Procedures;

namespace SwarmCore.Coding.Actions;

/// <summary>Durable host-owned persistence for Global and Project actions, placement overrides, and repo approvals.</summary>
public interface ICodingActionStore
{
    event Action? Changed;

    Task<IReadOnlyList<CodingActionResolved>> ListAsync(string? repositoryRoot, CancellationToken ct = default);

    Task<CodingActionResolved?> GetAsync(string actionId, CodingActionScope? scope, string? repositoryRoot, CancellationToken ct = default);

    Task<CodingActionResolved> SaveAsync(
        CodingActionDefinition definition,
        string? repositoryRoot,
        long? expectedRevision = null,
        CancellationToken ct = default,
        bool autoApproveProject = true);

    Task<bool> DeleteAsync(string actionId, CodingActionScope scope, string? repositoryRoot, CancellationToken ct = default);

    Task<CodingActionResolved> MoveScopeAsync(
        string actionId,
        CodingActionScope fromScope,
        CodingActionScope toScope,
        string? repositoryRoot,
        CancellationToken ct = default,
        bool autoApproveProject = true);

    Task<CodingActionResolved> SetPlacementsAsync(
        string actionId,
        CodingActionScope scope,
        string? repositoryRoot,
        IReadOnlyList<CodingActionPlacement> placements,
        bool personalOverrideOnly,
        bool hidden = false,
        CancellationToken ct = default);

    Task<IReadOnlyList<long>> ListRevisionsAsync(string actionId, CodingActionScope scope, string? repositoryRoot, CancellationToken ct = default);

    Task<CodingActionResolved> RollbackAsync(
        string actionId,
        CodingActionScope scope,
        string? repositoryRoot,
        long targetRevision,
        CancellationToken ct = default,
        bool autoApproveProject = true);

    Task ApproveProjectActionAsync(string repositoryRoot, string actionId, string contentSha256, CancellationToken ct = default);

    Task<bool> IsProjectActionApprovedAsync(string repositoryRoot, string actionId, string contentSha256, CancellationToken ct = default);
}

/// <summary>Host-provided micro-LLM callback for C# actions that call <c>ctx.AskAiAsync</c>.</summary>
public interface ICodingActionLlmCallback
{
    Task<string> CompleteAsync(CodingActionLlmRequest request, CancellationToken ct = default);
}

/// <summary>Host-provided background process launcher (backed by <c>BackgroundShellManager</c> in SwarmCode).</summary>
public interface ICodingActionBackgroundStarter
{
    Task<CodingActionBackgroundStartResult> StartAsync(
        string ownerId,
        string name,
        string command,
        string workingDirectory,
        bool replaceExisting,
        CancellationToken ct = default);

    Task<bool> StopAsync(string ownerId, string shellId, CancellationToken ct = default);

    bool IsRunning(string ownerId, string shellId);
}

public sealed record CodingActionBackgroundStartResult(string ShellId, string Name, string WorkingDirectory);

/// <summary>Host handler for built-in default-installed actions such as <c>build-run-test</c>.</summary>
public interface ICodingActionBuiltInHandler
{
    Task<CodingActionBuiltInResult?> TryExecuteAsync(CodingActionDefinition action, CodingActionRunRequest request, CancellationToken ct = default);
}

public sealed record CodingActionBuiltInResult(bool Succeeded, string Summary, string? Output = null, string? Error = null);

/// <summary>Result returned by <see cref="ICodingActionCrystalExecutor"/> after running or dry-running a <c>crystal/0.1</c> Crystal.</summary>
public sealed record CodingActionCrystalRunResult(
    bool Succeeded,
    string? Summary = null,
    string? Output = null,
    string? Error = null,
    string? FailureCode = null,
    CrystalRepairPacket? RepairPacket = null,
    CrystalMode? CrystalMode = null,
    CrystalEvidenceEnvelope? Evidence = null,
    CrystalSynthesisGuidance? SynthesisGuidance = null);

/// <summary>Host-neutral executor seam for <see cref="CodingActionKind.Crystal"/> actions via <see cref="CrystalRuntime"/>.</summary>
public interface ICodingActionCrystalExecutor
{
    Task<CodingActionCrystalRunResult> ExecuteAsync(
        CodingActionDefinition action,
        CodingActionRunRequest request,
        Action<string> onOutput,
        Action<string> onStep,
        CancellationToken ct = default);
}

/// <summary>In-memory default store for tests and lightweight harnesses. Hosts replace with <c>FileCodingActionStore</c>.</summary>
public sealed class InMemoryCodingActionStore : ICodingActionStore
{
    private readonly object _gate = new();
    private readonly Dictionary<(CodingActionScope Scope, string RepoKey, string Id), CodingActionDefinition> _actions = new();
    private readonly Dictionary<(CodingActionScope Scope, string RepoKey, string Id), List<CodingActionDefinition>> _revisions = new();
    private readonly Dictionary<(CodingActionScope Scope, string RepoKey, string Id), CodingActionPlacementOverride> _overrides = new();
    private readonly HashSet<(string RepoKey, string Id, string Sha256)> _approvals = [];

    public event Action? Changed;

    private static string RepoKey(CodingActionScope scope, string? repositoryRoot)
        => scope == CodingActionScope.Global || string.IsNullOrWhiteSpace(repositoryRoot)
            ? ""
            : Path.GetFullPath(repositoryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();

    public Task<IReadOnlyList<CodingActionResolved>> ListAsync(string? repositoryRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var projectKey = RepoKey(CodingActionScope.Project, repositoryRoot);
            var list = new List<CodingActionResolved>();
            var hasDefaultBuild = false;

            foreach (var ((scope, key, _), def) in _actions)
            {
                if (scope == CodingActionScope.Global && key == "")
                {
                    if (string.Equals(def.Id, CodingActionDefinition.BuildRunTestActionId, StringComparison.OrdinalIgnoreCase))
                        hasDefaultBuild = true;
                    list.Add(ResolveLocked(def, repositoryRoot));
                }
                else if (scope == CodingActionScope.Project && !string.IsNullOrEmpty(projectKey) && key == projectKey)
                {
                    list.Add(ResolveLocked(def, repositoryRoot));
                }
            }

            if (!hasDefaultBuild)
            {
                list.Add(ResolveLocked(CodingActionIds.CreateDefaultBuildRunTest(), repositoryRoot));
            }

            IReadOnlyList<CodingActionResolved> ordered = list
                .OrderBy(a => a.Scope == CodingActionScope.Project ? 0 : 1)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return Task.FromResult(ordered);
        }
    }

    public async Task<CodingActionResolved?> GetAsync(string actionId, CodingActionScope? scope, string? repositoryRoot, CancellationToken ct = default)
    {
        var all = await ListAsync(repositoryRoot, ct).ConfigureAwait(false);
        if (scope is { } s)
            return all.FirstOrDefault(a => a.Scope == s && string.Equals(a.Id, actionId, StringComparison.OrdinalIgnoreCase));
        // Project overrides Global when both exist.
        return all.FirstOrDefault(a => a.Scope == CodingActionScope.Project && string.Equals(a.Id, actionId, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(a => a.Scope == CodingActionScope.Global && string.Equals(a.Id, actionId, StringComparison.OrdinalIgnoreCase));
    }

    public Task<CodingActionResolved> SaveAsync(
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
            throw new InvalidOperationException("A repository must be open to save a Project action.");

        var (secretOk, secretError) = CodingActionCrystalBridge.ValidateNoHardcodedSecrets(definition);
        if (!secretOk)
            throw new ArgumentException(secretError ?? "Action failed Zero-Secret validation.", nameof(definition));

        CodingActionResolved resolved;
        lock (_gate)
        {
            var key = (definition.Scope, RepoKey(definition.Scope, repositoryRoot), definition.Id.ToLowerInvariant());
            var now = DateTimeOffset.UtcNow;
            long nextRev = 1;
            var created = now;
            if (_actions.TryGetValue(key, out var existing))
            {
                if (expectedRevision is { } expected && existing.Revision != expected)
                    throw new InvalidOperationException($"Action '{definition.Id}' changed (expected revision {expected}, actual {existing.Revision}).");
                nextRev = existing.Revision + 1;
                created = existing.CreatedUtc;
            }
            var saved = definition with
            {
                Id = definition.Id.ToLowerInvariant(),
                Revision = nextRev,
                CreatedUtc = created,
                UpdatedUtc = now,
                IsDefaultInstalled = false,
            };
            _actions[key] = saved;
            if (!_revisions.TryGetValue(key, out var history))
            {
                history = [];
                _revisions[key] = history;
            }
            history.Add(saved);
            if (autoApproveProject && saved.Scope == CodingActionScope.Project && !string.IsNullOrWhiteSpace(repositoryRoot))
                _approvals.Add((RepoKey(CodingActionScope.Project, repositoryRoot), saved.Id, saved.ComputeContentSha256()));
            resolved = ResolveLocked(saved, repositoryRoot);
        }
        Changed?.Invoke();
        return Task.FromResult(resolved);
    }

    public Task<bool> DeleteAsync(string actionId, CodingActionScope scope, string? repositoryRoot, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        bool removed;
        lock (_gate)
        {
            var id = actionId.ToLowerInvariant();
            var key = (scope, RepoKey(scope, repositoryRoot), id);
            removed = _actions.Remove(key);
            _overrides.Remove(key);
            if (!removed && scope == CodingActionScope.Global && id == CodingActionDefinition.BuildRunTestActionId)
            {
                _overrides[key] = new CodingActionPlacementOverride(id, scope, "", [], Hidden: true, DateTimeOffset.UtcNow);
                removed = true;
            }
        }
        if (removed) Changed?.Invoke();
        return Task.FromResult(removed);
    }

    public async Task<CodingActionResolved> MoveScopeAsync(
        string actionId,
        CodingActionScope fromScope,
        CodingActionScope toScope,
        string? repositoryRoot,
        CancellationToken ct = default,
        bool autoApproveProject = true)
    {
        if (fromScope == toScope)
            return await GetAsync(actionId, fromScope, repositoryRoot, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Action '{actionId}' not found in {fromScope} scope.");
        if (toScope == CodingActionScope.Project && string.IsNullOrWhiteSpace(repositoryRoot))
            throw new InvalidOperationException("Open a repository before moving an action to Project scope.");
        var existing = await GetAsync(actionId, fromScope, repositoryRoot, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Action '{actionId}' not found in {fromScope} scope.");
        var moved = await SaveAsync(existing.Definition with { Scope = toScope, Placements = existing.EffectivePlacements }, repositoryRoot, null, ct, autoApproveProject: autoApproveProject).ConfigureAwait(false);
        await DeleteAsync(actionId, fromScope, repositoryRoot, ct).ConfigureAwait(false);
        return moved;
    }

    public Task<CodingActionResolved> SetPlacementsAsync(
        string actionId, CodingActionScope scope, string? repositoryRoot,
        IReadOnlyList<CodingActionPlacement> placements, bool personalOverrideOnly, bool hidden = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        CodingActionResolved resolved;
        lock (_gate)
        {
            var id = actionId.ToLowerInvariant();
            var repoKey = RepoKey(scope, repositoryRoot);
            var key = (scope, repoKey, id);
            CodingActionDefinition def;
            if (_actions.TryGetValue(key, out var found)) def = found;
            else if (scope == CodingActionScope.Global && id == CodingActionDefinition.BuildRunTestActionId) def = CodingActionIds.CreateDefaultBuildRunTest();
            else throw new InvalidOperationException($"Action '{actionId}' not found in {scope} scope.");

            if (personalOverrideOnly || def.IsDefaultInstalled)
            {
                _overrides[key] = new CodingActionPlacementOverride(id, scope, repoKey, placements.ToArray(), hidden, DateTimeOffset.UtcNow);
            }
            else
            {
                def = def with { Placements = placements.ToArray(), Revision = def.Revision + 1, UpdatedUtc = DateTimeOffset.UtcNow };
                _actions[key] = def;
                if (hidden)
                    _overrides[key] = new CodingActionPlacementOverride(id, scope, repoKey, placements.ToArray(), true, DateTimeOffset.UtcNow);
                else
                    _overrides.Remove(key);
            }
            resolved = ResolveLocked(def, repositoryRoot);
        }
        Changed?.Invoke();
        return Task.FromResult(resolved);
    }

    public Task<IReadOnlyList<long>> ListRevisionsAsync(string actionId, CodingActionScope scope, string? repositoryRoot, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var key = (scope, RepoKey(scope, repositoryRoot), actionId.ToLowerInvariant());
            IReadOnlyList<long> revs = _revisions.TryGetValue(key, out var list) ? list.Select(r => r.Revision).ToArray() : [];
            return Task.FromResult(revs);
        }
    }

    public Task<CodingActionResolved> RollbackAsync(
        string actionId,
        CodingActionScope scope,
        string? repositoryRoot,
        long targetRevision,
        CancellationToken ct = default,
        bool autoApproveProject = true)
    {
        CodingActionResolved resolved;
        lock (_gate)
        {
            var key = (scope, RepoKey(scope, repositoryRoot), actionId.ToLowerInvariant());
            if (!_revisions.TryGetValue(key, out var list) || list.FirstOrDefault(r => r.Revision == targetRevision) is not { } target)
                throw new InvalidOperationException($"Revision {targetRevision} not found for '{actionId}'.");
            var currentRev = _actions.TryGetValue(key, out var cur) ? cur.Revision : targetRevision;
            var restored = target with { Revision = currentRev + 1, UpdatedUtc = DateTimeOffset.UtcNow };
            _actions[key] = restored;
            list.Add(restored);
            if (autoApproveProject && restored.Scope == CodingActionScope.Project && !string.IsNullOrWhiteSpace(repositoryRoot))
                _approvals.Add((RepoKey(CodingActionScope.Project, repositoryRoot), restored.Id, restored.ComputeContentSha256()));
            resolved = ResolveLocked(restored, repositoryRoot);
        }
        Changed?.Invoke();
        return Task.FromResult(resolved);
    }

    public Task ApproveProjectActionAsync(string repositoryRoot, string actionId, string contentSha256, CancellationToken ct = default)
    {
        lock (_gate)
            _approvals.Add((RepoKey(CodingActionScope.Project, repositoryRoot), actionId.ToLowerInvariant(), contentSha256.ToLowerInvariant()));
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    public Task<bool> IsProjectActionApprovedAsync(string repositoryRoot, string actionId, string contentSha256, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult(_approvals.Contains((RepoKey(CodingActionScope.Project, repositoryRoot), actionId.ToLowerInvariant(), contentSha256.ToLowerInvariant())));
    }

    private CodingActionResolved ResolveLocked(CodingActionDefinition def, string? repositoryRoot)
    {
        var repoKey = RepoKey(def.Scope, repositoryRoot);
        var key = (def.Scope, repoKey, def.Id.ToLowerInvariant());
        var sha = def.ComputeContentSha256();
        var hasOverride = _overrides.TryGetValue(key, out var ov);
        var effective = hasOverride ? ov!.Placements : def.Placements;
        var hidden = hasOverride && ov!.Hidden;
        var needsApproval = def.Scope == CodingActionScope.Project && !string.IsNullOrEmpty(repoKey)
            && !_approvals.Contains((repoKey, def.Id.ToLowerInvariant(), sha));
        return new CodingActionResolved(def, effective, hasOverride, hidden, needsApproval, sha);
    }
}
