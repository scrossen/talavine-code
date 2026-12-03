using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;

namespace SwarmCode.Hosting;

/// <summary>Uses execution's provider registrations for a picker before a workspace is open.
/// No hosted services, agent turns, or workspace switching are started.</summary>
public sealed class ModelSelectionCatalog : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly CodingCatalogLifetime _lifetime;
    private readonly Lazy<Task> _shutdown;
    private readonly SemaphoreSlim _discoveryGate = new(1, 1);
    public ModelSelectionCatalog(SwarmCodeHostOptions options)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSwarmCodeHost(options);
        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        _lifetime = _services.GetRequiredService<CodingCatalogLifetime>();
        _shutdown = new(DisposeCoreAsync);
    }

    public IReadOnlyList<CodingLane> Lanes => _services.GetRequiredService<ICodingLaneSource>().GetLanes().Lanes;

    public CodingLane? ResolveLane(string? name)
    {
        using var scope = _services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ICodingLaneSource>().GetLanes().Resolve(name);
    }

    /// <summary>
    /// Selects the first healthy, authenticated non-native lane for read-only inspection/recovery turns,
    /// preferring the tool-loop sibling of <paramref name="preferredLaneName"/> (e.g. codex -&gt; codex-tools,
    /// gemini-cli -&gt; gemini-tools, grok-build -&gt; grok-tools, claude -&gt; claude-tools) before other non-native lanes.
    /// </summary>
    public async Task<CodingLane?> FindHealthyNonNativeLaneAsync(string? preferredLaneName, CancellationToken ct = default)
    {
        using var read = _lifetime.Enter(ct);
        using var scope = _services.CreateScope();
        var lanes = scope.ServiceProvider.GetRequiredService<ICodingLaneSource>().GetLanes().Lanes
            .Where(l => !l.IsNative)
            .ToList();
        if (lanes.Count == 0) return null;

        var preferredSibling = preferredLaneName?.Trim().ToLowerInvariant() switch
        {
            "codex" => "codex-tools",
            "gemini-cli" => "gemini-tools",
            "grok-build" => "grok-tools",
            "claude" => "claude-tools",
            var name => name,
        };
        var ordered = lanes
            .OrderBy(l => string.Equals(l.Name, preferredSibling, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(l => l.Priority)
            .ToArray();

        var registry = scope.ServiceProvider.GetService<ILlmProviderRegistry>();
        if (registry is null) return ordered[0];

        foreach (var lane in ordered)
        {
            read.Token.ThrowIfCancellationRequested();
            var provider = registry.GetProvider(lane.Provider);
            if (provider is null) continue;
            try
            {
                var probe = provider.TestConnectivityAsync();
                var completed = await Task.WhenAny(probe, Task.Delay(TimeSpan.FromSeconds(4), read.Token)).ConfigureAwait(false);
                if (completed == probe && (await probe.ConfigureAwait(false)).IsHealthy)
                    return lane;
            }
            catch (OperationCanceledException) when (read.Token.IsCancellationRequested) { throw; }
            catch (Exception) { }
        }

        return ordered[0];
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        using var read = _lifetime.Enter(ct);
        await _discoveryGate.WaitAsync(read.Token).ConfigureAwait(false);
        try { await LocalCodingModelDiscovery.RefreshAsync(_services, read.Token).ConfigureAwait(false); }
        finally { _discoveryGate.Release(); }
    }

    public string Provider(CodingLane lane)
    {
        using var scope = _services.CreateScope();
        return lane.IsNative
            ? scope.ServiceProvider.GetServices<INativeLaneRunner>().FirstOrDefault(r => r.Supports(lane))?.ModelCatalogProvider ?? lane.Provider
            : lane.Provider;
    }

    public async Task<LlmModelCatalog> GetModelsAsync(CodingLane lane, CancellationToken ct = default)
    {
        using var read = _lifetime.Enter(ct);
        using var scope = _services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<CodingModelCatalog>().GetCatalogAsync(lane, read.Token).ConfigureAwait(false);
    }

    /// <summary>Tool-free instruction composition using the configured router without opening a workspace or starting services.</summary>
    public async Task<T> WithRouterAsync<T>(Func<ILlmRouter, CancellationToken, Task<T>> compose, CancellationToken ct = default)
    {
        using var read = _lifetime.Enter(ct);
        await using var scope = _services.CreateAsyncScope();
        var result = await compose(scope.ServiceProvider.GetRequiredService<ILlmRouter>(), read.Token).ConfigureAwait(false);
        read.Token.ThrowIfCancellationRequested();
        return result;
    }

    public ValueTask DisposeAsync() => new(_shutdown.Value);

    private async Task DisposeCoreAsync()
    {
        try { await _lifetime.StopAndDrainAsync().ConfigureAwait(false); }
        finally { await _services.DisposeAsync().ConfigureAwait(false); }
    }
}
