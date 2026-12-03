using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCode.Hosting;

/// <summary>Fresh installed-artifact evidence per request. Settings remain revisioned host-owned data.</summary>
public sealed class OllamaCodingLaneSource(IOptions<CodingLaneOptions> options, IOptions<OllamaProviderOptions> ollama,
    ModelSourcesStore store, OllamaSetupClient client, ILogger<OllamaCodingLaneSource> logger) : ICodingLaneSource, ICodingArtifactSwitchSource
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private Snapshot? snapshot;
    public CodingLaneSet GetLanes() => Volatile.Read(ref snapshot)?.Lanes ?? CodingLaneSet.From(options.Value);
    public ValueTask<CodingLaneSet> GetAdmissionLanesAsync(string conversationId, CancellationToken ct = default)
        => ValueTask.FromResult(GetLanes());

    public async Task<CodingLane?> GetExplicitArtifactLaneAsync(string conversationId, string laneName, string provider, string model, CancellationToken ct)
    {
        if (!provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase)) return null;
        var lanes = await GetLanesAsync(conversationId, ct).ConfigureAwait(false);
        var selected = lanes.Find(laneName);
        if (selected is null || !selected.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)) return null;
        var exact = lanes.Lanes.FirstOrDefault(l => l.ArtifactBinding is { } binding && binding.Matches(ollama.Value.Endpoint, model));
        return exact is null ? null : exact with { Name = selected.Name, Model = model };
    }

    public async ValueTask<CodingLaneSet> GetLanesAsync(string conversationId, CancellationToken ct = default)
    {
        await RefreshAsync(ct).ConfigureAwait(false);
        return GetLanes();
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var mergedCliLanes = CodingLaneDiscovery.MergeInstalledCliLanes(options.Value.Lanes, options.Value.AutoSeeded);
            var baseline = CodingLaneSet.From(options.Value) with { Lanes = mergedCliLanes };
            var document = store.Read();
            var configured = document.Sources.FirstOrDefault(s => s.Kind == "Ollama");
            var endpoint = ollama.Value.Endpoint;
            var hasSavedFallback = (document.LocalModels ?? []).Any(model => model is { UseOnDecline: true, Behavior: LocalModelBehavior.Abliterated }
                && SameEndpoint(model.Endpoint, endpoint));
            if (configured is { Enabled: false })
            {
                var lanes = baseline with { Lanes = baseline.Lanes.Where(l => l.Provider != "Ollama").ToArray() };
                Volatile.Write(ref snapshot, new(lanes, document.Identity, document.PreferLocalModelsOnDecline, [],
                    new(CodingRefusalFallbackState.Unavailable, "The Ollama connection is disabled.")));
                return;
            }
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(4));
                var inventory = await client.InventoryAsync(endpoint, timeout.Token).ConfigureAwait(false);
                var lanes = OllamaCodingLanes.Merge(baseline.Lanes, endpoint, inventory.Models, document.LocalModels, document.PreferLocalModelsOnDecline, document.ManagedArtifacts);
                var ordered = baseline with { Lanes = lanes.OrderBy(l => l.Priority).ToArray() };
                Volatile.Write(ref snapshot, InventorySnapshot(ordered, endpoint, inventory, document, hasSavedFallback));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // Remove previously discovered routes on failure; never route on a stale installed inventory.
                logger.LogDebug(ex, "Ollama inventory unavailable; automatic local fallback is not offered.");
                var lanes = baseline with { Lanes = baseline.Lanes.Where(l => l.Provider != "Ollama" || !document.ManagedArtifacts.Any(a => a.Matches(endpoint, l.Model)))
                    .Select(l => l.Provider == "Ollama" ? l with { PreferOnDecline = false } : l).ToArray() };
                var fallback = configured is not null || hasSavedFallback
                    || baseline.Lanes.Any(lane => lane.SelectionGroup == "Ollama" || lane.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase))
                    ? new CodingRefusalFallback(CodingRefusalFallbackState.Unavailable, "The last check could not confirm Ollama's installed models.")
                    : CodingRefusalFallback.NotConfigured;
                Volatile.Write(ref snapshot, new(lanes, document.Identity, document.PreferLocalModelsOnDecline, [], fallback));
            }
        }
        finally { gate.Release(); }
    }

    internal (CodingLaneSet Lanes, CodingRefusalFallback Fallback) ReadRouteOptions(string? startingLane, string? startingModel,
        bool handOffEnabled, ModelSourcesDocument? expectedSource = null)
    {
        var current = Volatile.Read(ref snapshot);
        if (expectedSource is not null && current?.SourceIdentity != expectedSource.Identity) current = null;
        var lanes = current?.Lanes ?? CodingLaneSet.From(options.Value);
        var off = CodingRefusalFallback.WhenOff(lanes, handOffEnabled);
        if (off is not null) return (lanes, off);
        if (current is null) return (lanes, CodingRefusalFallback.Unchecked);
        if (!current.PreferOnDecline)
            return (lanes, new(CodingRefusalFallbackState.NotPreferred, "The local-model preference is off. Model handoff follows the normal lane order."));
        if (current.Candidates.Count == 0) return (lanes, current.NoCandidate);

        var start = lanes.Resolve(startingLane);
        IReadOnlyList<CodingLane> tried = start is null ? []
            : [start with { Model = string.IsNullOrWhiteSpace(startingModel) ? start.Model : startingModel }];
        var ordered = CodingRoutingPolicy.HandOffCandidates(lanes.Lanes, tried, LaneOutcomeKind.Refused).ToArray();
        foreach (var lane in ordered)
            if (current.Candidates.FirstOrDefault(candidate => candidate.Lane == lane) is { } fallback)
                return (lanes, ordered[0] == lane ? fallback : fallback with { EarlierRoute = ordered[0] });

        return (lanes, new(CodingRefusalFallbackState.Unavailable, "Your starting choice is the only configured abliterated model."));
    }

    private static Snapshot InventorySnapshot(CodingLaneSet lanes, string endpoint, OllamaInventory inventory,
        ModelSourcesDocument document, bool hasSavedFallback)
    {
        var candidates = new List<CodingRefusalFallback>();
        var hasUnqualifiedModel = false;
        var checkedAt = DateTimeOffset.UtcNow;
        foreach (var model in inventory.Models)
        {
            var preference = LocalModelBehaviors.Preference(endpoint, model, document.LocalModels);
            var classification = LocalModelBehaviors.Classify(endpoint, model, document.LocalModels);
            if (classification.Behavior != LocalModelBehavior.Abliterated || preference is { UseOnDecline: false })
                continue;
            if (string.IsNullOrWhiteSpace(model.Digest) || !model.SupportsTools || !model.IsOnDevice)
            {
                hasUnqualifiedModel = true;
                continue;
            }
            var offered = lanes.Lanes.Where(lane => lane.PreferOnDecline
                && lane.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase)
                && OllamaCodingLanes.MatchesInstalledModel(lane, model)).ToArray();
            hasUnqualifiedModel |= offered.Length == 0;
            var evidence = preference switch
            {
                { PublisherUrl: not null } => "Publisher tags for this installed artifact.",
                not null => "Your classification for this installed artifact.",
                _ => "Publisher model name or tags.",
            };
            candidates.AddRange(offered.Select(lane => new CodingRefusalFallback(CodingRefusalFallbackState.Configured,
                "Ollama advertises tool support. Coding readiness is unverified.", lane, model.Digest, evidence, checkedAt)));
        }

        var noCandidate = hasUnqualifiedModel
            ? new CodingRefusalFallback(CodingRefusalFallbackState.Unavailable, "The last check did not confirm an abliterated artifact with tool support and on-device model execution.")
            : hasSavedFallback
                ? new(CodingRefusalFallbackState.Unavailable, "The saved abliterated artifact did not match the last installed inventory.")
                : CodingRefusalFallback.NotConfigured;
        return new(lanes, document.Identity, document.PreferLocalModelsOnDecline, candidates, noCandidate);
    }

    private static bool SameEndpoint(string? left, string? right)
        => Uri.TryCreate(left?.TrimEnd('/') + "/", UriKind.Absolute, out var a)
            && Uri.TryCreate(right?.TrimEnd('/') + "/", UriKind.Absolute, out var b)
            && string.Equals(a.AbsoluteUri, b.AbsoluteUri, StringComparison.Ordinal);

    private sealed record Snapshot(CodingLaneSet Lanes, (Guid Generation, long Revision, string? Stamp) SourceIdentity, bool PreferOnDecline,
        IReadOnlyList<CodingRefusalFallback> Candidates, CodingRefusalFallback NoCandidate);
}
