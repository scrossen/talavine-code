using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCore.Coding;
using SwarmCore.Coding.Routing;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.Providers;

namespace SwarmCode.Hosting;

/// <summary>
/// The runtime for one repository: its own service provider built by
/// <see cref="SwarmCodeHostComposer.AddSwarmCodeHost"/>, with hosted services started.
/// The sandbox root and lane configuration are fixed per host, so switching repositories
/// or changing lanes means building a new one.
/// </summary>
public sealed class WorkspaceHost : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly CodingCatalogLifetime _catalogLifetime;
    private readonly Lazy<Task> _shutdown;
    private readonly List<IHostedService> _started = [];
    private readonly SemaphoreSlim _discoveryGate = new(1, 1);

    private WorkspaceHost(string repositoryRoot, ServiceProvider provider)
    {
        RepositoryRoot = repositoryRoot;
        _provider = provider;
        _catalogLifetime = provider.GetRequiredService<CodingCatalogLifetime>();
        _shutdown = new(DisposeCoreAsync);
    }

    public string RepositoryRoot { get; }

    public IServiceProvider Services => _provider;

    /// <summary>The options of this runtime, bound from the same configuration as its services.</summary>
    public SwarmCore.PersonalMemory.PersonalMemoryOptions MemoryOptions { get; private set; } = null!;

    /// <summary>Retained across idle settings reloads; an explicit Open starts a new binding scope.</summary>
    public Guid RuntimeReloadScope { get; internal set; } = Guid.NewGuid();

    public IReadOnlyList<CodingLane> Lanes => _provider.GetRequiredService<ICodingTurnOrchestrator>().Lanes;

    public CodingLaneOptions LaneOptions => _provider.GetRequiredService<IOptions<CodingLaneOptions>>().Value;

    public CodingOptions CodingOptions => _provider.GetRequiredService<IOptions<CodingOptions>>().Value;

    public static async Task<WorkspaceHost> CreateAsync(SwarmCodeHostOptions options, Action<ILoggingBuilder>? configureLogging = null, CancellationToken ct = default)
    {
        var host = await PrepareAsync(options, configureLogging, ct).ConfigureAwait(false);
        try { await host.StartAsync(ct).ConfigureAwait(false); return host; }
        catch { await host.DisposeAsync().ConfigureAwait(false); throw; }
    }

    // Preparation must not attach the replacement's agents or start its runtime services
    // while work can still enter the current workspace.
    internal static async Task<WorkspaceHost> PrepareAsync(SwarmCodeHostOptions options, Action<ILoggingBuilder>? configureLogging, CancellationToken ct,
        bool discoverModels = true, bool registrationsOnly = false)
    {
        var repoRoot = Path.GetFullPath(options.RepositoryRoot);
        if (!Directory.Exists(repoRoot)) throw new DirectoryNotFoundException($"Repository path does not exist: {repoRoot}");

        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            if (options.Configuration is not null) b.AddConfiguration(options.Configuration.GetSection("Logging"));
            configureLogging?.Invoke(b);
        });
        services.AddSwarmCodeHost(options);
        if (registrationsOnly)
            foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService)
                && !typeof(SwarmCore.Abstractions.IRuntimeCapabilityRegistration).IsAssignableFrom(d.ImplementationType)).ToArray())
                services.Remove(descriptor);
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var host = new WorkspaceHost(repoRoot, provider);
        try
        {
            host.MemoryOptions = provider.GetRequiredService<SwarmCore.PersonalMemory.PersonalMemoryOptions>();
            if (discoverModels) await host.DiscoverLocalModelsAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return host;
    }

    internal async Task StartAsync(CancellationToken ct)
    {
        foreach (var hosted in _provider.GetServices<IHostedService>())
        {
            // Include a service that starts partially and then fails in rollback.
            _started.Add(hosted);
            await hosted.StartAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task DiscoverLocalModelsAsync(CancellationToken ct = default)
    {
        using var read = _catalogLifetime.Enter(ct);
        await _discoveryGate.WaitAsync(read.Token).ConfigureAwait(false);
        try
        {
            await LocalCodingModelDiscovery.RefreshAsync(_provider, read.Token).ConfigureAwait(false);
        }
        finally { _discoveryGate.Release(); }
    }

    /// <summary>Creates a runner for a session in this workspace. Dispose it when the session closes.</summary>
    public ConversationRunner OpenSession(string conversationId) => new(_provider, conversationId);

    internal ConversationRunner OpenControlledSession(string conversationId) => new(_provider, conversationId, allowInstalledRepair: false)
        { RequireOpenedHookSession = true };

    public ValueTask DisposeAsync() => new(_shutdown.Value);

    private async Task DisposeCoreAsync()
    {
        try { await _catalogLifetime.StopAndDrainAsync().ConfigureAwait(false); }
        finally
        {
            foreach (var hosted in Enumerable.Reverse(_started))
            {
                try { await hosted.StopAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* best effort */ }
            }
            _started.Clear();
            // Runners finish using workspace services; drain them while the provider is still available.
            if (_provider.GetService<Agents.IConversationRunnerSource>() is Agents.ConversationRunnerPool pool)
                await pool.DisposeAsync().ConfigureAwait(false);
            await _provider.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>Holds the active workspace for an interactive host and swaps it when the repository changes.</summary>
public sealed class WorkspaceHostManager(SwarmCodeDataPaths paths, Func<string, SwarmCodeHostOptions> optionsFactory, Action<ILoggingBuilder>? configureLogging = null) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WorkspaceHost? Current { get; private set; }

    public SwarmCodeDataPaths DataPaths { get; } = paths;

    public event Action? Changed;

    /// <summary>Opens the repository, replacing the current workspace. Reopening the same root rebuilds it (used after settings changes).</summary>
    public async Task<WorkspaceHost> OpenAsync(string repositoryRoot, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var next = await WorkspaceHost.CreateAsync(optionsFactory(repositoryRoot), configureLogging, ct).ConfigureAwait(false);
            var previous = Current;
            Current = next;
            if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
            return next;
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Prepares without disturbing the current runtime. The host admits retirement only after
    /// preparation, under its workspace/work admission gates. Explicit Open/Close keep their
    /// existing cancellation semantics and do not use this idle-only path.
    /// </summary>
    public async Task<bool> ReloadWhenIdleAsync(Func<RuntimeWorkAdmission.ChangeLease?> tryAdmit,
        Func<Task> retireRunners, Action restorePreviousHost, Action<WorkspaceHost> publishCommitted, CancellationToken ct = default,
        Func<bool>? hasOtherOwners = null)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        WorkspaceHost? next = null;
        RuntimeWorkAdmission.ChangeLease? admission = null;
        try
        {
            if (Current is not { } previous)
            {
                if (hasOtherOwners?.Invoke() != true) return false;
                admission = tryAdmit();
                if (admission is null || !admission.TryCommit()) return false;
                await retireRunners().ConfigureAwait(false);
                return true;
            }
            next = await WorkspaceHost.PrepareAsync(optionsFactory(previous.RepositoryRoot), configureLogging, ct).ConfigureAwait(false);
            admission = tryAdmit();
            if (admission is null) return false;
            await next.StartAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!admission.TryCommit()) return false;
            await retireRunners().ConfigureAwait(false);
            next.RuntimeReloadScope = previous.RuntimeReloadScope;
            Current = next;
            next = null;
            // Host state must describe Current before old-provider cleanup can fail or admission
            // reopens. This callback only publishes already prepared state; it must not do IO.
            publishCommitted(Current);
            await previous.DisposeAsync().ConfigureAwait(false);
            return true;
        }
        finally
        {
            try
            {
                if (next is not null)
                    try { await next.DisposeAsync().ConfigureAwait(false); }
                    finally { restorePreviousHost(); }
            }
            finally { admission?.Dispose(); _gate.Release(); Changed?.Invoke(); }
        }
    }

    public async Task CloseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var previous = Current;
            Current = null;
            if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke();
        }
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);
}
