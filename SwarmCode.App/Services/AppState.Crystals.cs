using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Crystals;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding;
using SwarmCore.Coding.Crystals;
using SwarmCore.Coding.Permissions;
using SwarmCore.Missions;

namespace SwarmCode.App.Services;

public sealed partial class AppState
{
    private IMarkdownCrystalPolicyProvider _markdownCrystalPolicy = default!;
    private volatile bool _autoCompileMarkdownCrystalsOnFirstUse = true;

    /// <summary>File-backed store for compiled Markdown Crystals (<c>.crystals/*.crystal.json</c>) and procedural approvals.</summary>
    public FileMarkdownCrystalStore MarkdownCrystalStore { get; private set; } = default!;

    /// <summary>Shared deterministic, zero-LLM Markdown Crystal runtime (shared across desktop UI and workspace agent tools).</summary>
    public MarkdownCrystalRunner MarkdownCrystalRunner { get; private set; } = default!;

    /// <summary>Raised when compiled Markdown Crystals, approvals, or the auto-compile preference change.</summary>
    public event Action? MarkdownCrystalsChanged;

    private void InitializeCrystals()
    {
        IReadOnlyList<string> GetProtectedPaths()
            => SwarmCodeMarkdownCrystalsRegistration.BuildProtectedPaths(
                Paths,
                Workspace?.Services.GetService<IOptions<SandboxOptions>>()?.Value.ProtectedPaths);

        MarkdownCrystalStore = new FileMarkdownCrystalStore(Paths, GetProtectedPaths);
        _markdownCrystalPolicy = new LiveDesktopMarkdownCrystalPolicyProvider(Preferences, GetProtectedPaths);
        MarkdownCrystalRunner = new MarkdownCrystalRunner(
            MarkdownCrystalStore,
            _markdownCrystalPolicy,
            permissionPolicyResolver: async (workRoot, ct) =>
            {
                var services = Workspace?.Services;
                var mode = Preferences.Current.Mode;
                if (services is not null)
                    return await SwarmCodePermissions.PolicyAsync(mode, services, repositoryRoot: workRoot, ct: ct).ConfigureAwait(false);
                return await RepositoryPermissionRules.ReadForWorkspaceAsync(workRoot, mode, userRules: null, approvals: null, ct: ct).ConfigureAwait(false);
            },
            ambientPermissionPolicyProvider: () =>
                Workspace?.Services is { } s
                    ? MarkdownCrystalServiceCollectionExtensions.CreateAmbientPermissionPolicyProvider(s)()
                    : null,
            isPlanModeProvider: () =>
                Workspace?.Services is { } s
                && MarkdownCrystalServiceCollectionExtensions.CreatePlanModeProvider(s)());

        MarkdownCrystalStore.Changed += OnMarkdownCrystalsChanged;
        Preferences.Changed += OnPreferencesChangedForCrystals;
        // Initialize cached preference off the UI dispatcher so Blazor render never blocks on disk I/O.
        RefreshAutoCompilePreferenceCacheInBackground();
    }

    private void DisposeCrystals()
    {
        if (MarkdownCrystalStore is not null)
            MarkdownCrystalStore.Changed -= OnMarkdownCrystalsChanged;
        Preferences.Changed -= OnPreferencesChangedForCrystals;
    }

    private void RegisterCrystalsInWorkspace(IServiceCollection services)
    {
        services.AddSingleton<IMarkdownCrystalStore>(MarkdownCrystalStore);
        services.AddSingleton<IMarkdownCrystalPolicyProvider>(_markdownCrystalPolicy);
        services.AddSingleton(MarkdownCrystalRunner);
    }

    private void OnMarkdownCrystalsChanged()
        => MarkdownCrystalsChanged?.Invoke();

    private void OnPreferencesChangedForCrystals()
        => RefreshAutoCompilePreferenceCacheInBackground();

    private void RefreshAutoCompilePreferenceCacheInBackground()
    {
        _ = Task.Run(() =>
        {
            try
            {
                var live = Preferences.Current.AutoCompileMarkdownCrystalsOnFirstUse;
                if (_autoCompileMarkdownCrystalsOnFirstUse != live)
                {
                    _autoCompileMarkdownCrystalsOnFirstUse = live;
                    MarkdownCrystalsChanged?.Invoke();
                }
            }
            catch (Exception)
            {
                // Best-effort background refresh; keep last known cached value.
            }
        });
    }

    /// <summary>
    /// Cached value of <see cref="SwarmCode.Hosting.AppPreferences.AutoCompileMarkdownCrystalsOnFirstUse"/>
    /// so Blazor UI rendering never performs synchronous disk I/O on the dispatcher.
    /// </summary>
    public bool AutoCompileMarkdownCrystalsOnFirstUse => _autoCompileMarkdownCrystalsOnFirstUse;

    /// <summary>Updates <see cref="SwarmCode.Hosting.AppPreferences.AutoCompileMarkdownCrystalsOnFirstUse"/>, refreshes the in-memory cache, and notifies subscribers.</summary>
    public void SetAutoCompileMarkdownCrystalsOnFirstUse(bool enabled)
    {
        Preferences.Update(p => p.AutoCompileMarkdownCrystalsOnFirstUse = enabled);
        _autoCompileMarkdownCrystalsOnFirstUse = enabled;
        MarkdownCrystalsChanged?.Invoke();
    }

    /// <summary>Lists compiled Markdown Crystals (with live freshness status) for the open repository off the UI dispatcher.</summary>
    public Task<IReadOnlyList<MarkdownCrystalSummary>> ListMarkdownCrystalsAsync(CancellationToken ct = default)
    {
        var repo = RepositoryRoot;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
            return Task.FromResult<IReadOnlyList<MarkdownCrystalSummary>>([]);

        return Task.Run(() => MarkdownCrystalStore.ListAsync(repo, ct), ct);
    }

    /// <summary>Loads the full compiled <see cref="MarkdownCrystalDocument"/> for step inspection off the UI dispatcher.</summary>
    public Task<MarkdownCrystalDocument?> GetMarkdownCrystalAsync(string name, CancellationToken ct = default)
    {
        var repo = RepositoryRoot;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo) || string.IsNullOrWhiteSpace(name))
            return Task.FromResult<MarkdownCrystalDocument?>(null);

        return Task.Run(() => MarkdownCrystalStore.GetByNameAsync(repo, name, ct), ct);
    }

    /// <summary>Discovers compilable workspace Markdown files for the open repository off the UI dispatcher.</summary>
    public Task<IReadOnlyList<string>> DiscoverMarkdownFilesAsync(CancellationToken ct = default)
    {
        var repo = RepositoryRoot;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
            return Task.FromResult<IReadOnlyList<string>>([]);

        return Task.Run(() => MarkdownCrystalStore.DiscoverMarkdownFilesAsync(repo, maxResults: 200, ct), ct);
    }

    /// <summary>Deterministically compiles a workspace Markdown file and saves it to <c>.crystals/&lt;name&gt;.crystal.json</c> off the UI dispatcher.</summary>
    public Task<MarkdownCrystalDocument> CompileMarkdownCrystalAsync(
        string markdownFile,
        string? explicitName = null,
        CancellationToken ct = default)
    {
        var repo = RepositoryRoot;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
            throw new InvalidOperationException("Open a repository before compiling a Markdown Crystal.");

        return Task.Run(async () =>
        {
            var doc = MarkdownCrystalCompiler.CompileFile(repo, markdownFile, explicitName, _markdownCrystalPolicy.ProtectedPaths);
            return await MarkdownCrystalStore.SaveAsync(repo, doc, ct).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>Runs or queries a Markdown Crystal off the UI dispatcher.</summary>
    public Task<MarkdownCrystalRunResult> RunMarkdownCrystalAsync(
        MarkdownCrystalRunRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => MarkdownCrystalRunner.RunAsync(request, ct), ct);
    }

    /// <summary>Approves a procedural Markdown Crystal for its exact content SHA-256 off the UI dispatcher.</summary>
    public Task ApproveMarkdownCrystalAsync(string name, string contentSha256, CancellationToken ct = default)
    {
        var repo = RepositoryRoot;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
            throw new InvalidOperationException("Open a repository before approving a Markdown Crystal.");

        return Task.Run(() => MarkdownCrystalStore.ApproveAsync(repo, name, contentSha256, ct), ct);
    }

    /// <summary>Deletes a compiled Markdown Crystal from <c>.crystals/</c> off the UI dispatcher.</summary>
    public Task<bool> DeleteMarkdownCrystalAsync(string name, CancellationToken ct = default)
    {
        var repo = RepositoryRoot;
        if (string.IsNullOrWhiteSpace(repo) || !Directory.Exists(repo))
            return Task.FromResult(false);

        return Task.Run(() => MarkdownCrystalStore.DeleteAsync(repo, name, ct), ct);
    }

    private sealed class LiveDesktopMarkdownCrystalPolicyProvider(
        SwarmCode.Hosting.AppPreferencesStore preferences,
        Func<IReadOnlyList<string>> protectedPathsProvider) : IMarkdownCrystalPolicyProvider
    {
        public bool AutoCompileOnFirstUse => preferences.Current.AutoCompileMarkdownCrystalsOnFirstUse;
        public IReadOnlyList<string> ProtectedPaths => protectedPathsProvider();
    }
}
