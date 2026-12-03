using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.LocalRuntime;
using SwarmCore.LlmRouting.Services;

namespace SwarmCode.Hosting;

/// <summary>
/// Host inventory adapter for the shared Model Scout ranker. Advertised capabilities
/// and installed artifacts are provisional catalog evidence, never quality clearance.
/// </summary>
public sealed class SwarmCodeModelScoutCandidateSource(
    ILlmSettingsProvider settings,
    ILlmProviderRegistry registry,
    OllamaSetupClient ollama,
    IOptions<OllamaProviderOptions> ollamaOptions,
    ILlmApiKeyProvider? keys = null,
    ILogger<SwarmCodeModelScoutCandidateSource>? logger = null,
    ModelSourcesStore? modelSources = null,
    Func<string, bool>? isCliInstalled = null) : IModelScoutCandidateSource
{
    private const int MaxModelsPerProvider = 8;
    private static readonly TimeSpan DiscoveryBudget = TimeSpan.FromSeconds(5);
    private readonly Func<string, bool> _isCliInstalled = isCliInstalled ?? CodingLaneDiscovery.IsCliInstalled;

    public async Task<IReadOnlyList<ModelScoutCandidate>> LoadCandidatesAsync(
        ModelScoutRecommendationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var rows = await settings.GetAllProviderSettingsAsync().ConfigureAwait(false);
        var configured = modelSources?.Read().Sources ?? [];
        foreach (var source in configured)
        {
            cancellationToken.ThrowIfCancellationRequested();
            source.Validate();
            if (rows.Any(row => row.ProviderName.Equals(source.Provider, StringComparison.OrdinalIgnoreCase))) continue;
            // The settings listing omits disabled rows. An explicit disable must win
            // over a connected source; never replace it with an enabled host row.
            var explicitRow = await settings.GetProviderSettingsAsync(source.Provider).ConfigureAwait(false);
            if (explicitRow is not null) rows.Add(explicitRow);
            else if (source.Enabled && registry.GetProvider(source.Provider) is not null)
                rows.Add(new LlmProviderSettings
                {
                    ProviderName = source.Provider, Endpoint = source.Endpoint,
                    DefaultModel = source.Model, IsEnabled = true,
                }); // In-memory inventory adapter only; no settings or qualification write.
        }

        // Talavine Code stores BYOK API keys in secrets.db and discovers installed subscription CLIs
        // and local Ollama without duplicating rows into llm-settings.json. Bootstrap those active
        // host connections in memory while still letting any explicit disabled row/source win.
        foreach (var registered in registry.GetAllProviders())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = registered.ProviderName;
            if (!string.IsNullOrWhiteSpace(request.Provider)
                && !name.Equals(request.Provider, StringComparison.OrdinalIgnoreCase)) continue;
            if (rows.Any(row => row.ProviderName.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;

            var explicitRow = await settings.GetProviderSettingsAsync(name).ConfigureAwait(false);
            if (explicitRow is not null)
            {
                rows.Add(explicitRow);
                continue;
            }

            var configuredSource = configured.FirstOrDefault(item => item.Provider.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (configuredSource is { Enabled: false }) continue;

            if (SubscriptionCliProviders.IsSubscriptionCliProvider(name))
            {
                if (IsInstalled(name))
                {
                    rows.Add(new LlmProviderSettings
                    {
                        ProviderName = name,
                        DefaultModel = CodingLaneDiscovery.SubscriptionModel(name),
                        IsEnabled = true,
                    });
                }
            }
            else if (OllamaProviderFamily.IsLocalDaemon(name))
            {
                if (configuredSource is null && TryNormalizeLoopbackEndpoint(ollamaOptions.Value.Endpoint, out _))
                {
                    rows.Add(new LlmProviderSettings
                    {
                        ProviderName = name,
                        Endpoint = ollamaOptions.Value.Endpoint,
                        IsEnabled = true,
                    });
                }
            }
            else if (keys is not null && await keys.HasApiKeyAsync(name).ConfigureAwait(false))
            {
                rows.Add(new LlmProviderSettings
                {
                    ProviderName = name,
                    DefaultModel = ModelDefaults.ForProvider(name),
                    IsEnabled = true,
                });
            }
        }

        var eligible = new List<(LlmProviderSettings Row, ILlmProvider Provider)>();
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(request.Provider)
                && !row.ProviderName.Equals(request.Provider, StringComparison.OrdinalIgnoreCase)) continue;
            var provider = registry.GetProvider(row.ProviderName);
            if (provider is null || !row.IsEnabled || row.DisabledByHealthCheck) continue;
            var source = configured.FirstOrDefault(item => item.Provider.Equals(row.ProviderName, StringComparison.OrdinalIgnoreCase));
            if (source is { Enabled: false }) continue;
            if (source is not null && OllamaProviderFamily.IsLocalDaemon(row.ProviderName)
                && !SameLoopbackEndpoint(source.Endpoint, ollamaOptions.Value.Endpoint)) continue;
            eligible.Add((row, provider));
        }

        // Probe eligible providers concurrently with per-provider bounds so Opinions & review
        // does not stall sequentially when one provider is slow or signed out.
        var tasks = eligible.Select(async item =>
        {
            var perProvider = new List<ModelScoutCandidate>();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(DiscoveryBudget);
                await AddProviderAsync(perProvider, item.Row, item.Provider, request, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A stale configured model is not a substitute for current discovery.
                logger?.LogDebug("Model Scout discovery timed out for {Provider}", item.Row.ProviderName);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogDebug(ex, "Model Scout discovery unavailable for {Provider}", item.Row.ProviderName);
            }
            return perProvider;
        }).ToArray();

        var batches = await Task.WhenAll(tasks).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = new List<ModelScoutCandidate>();
        foreach (var batch in batches) candidates.AddRange(batch);
        return candidates;
    }

    private bool IsInstalled(string providerName)
    {
        try { return _isCliInstalled(providerName); }
        catch { return false; }
    }

    private async Task AddProviderAsync(List<ModelScoutCandidate> result, LlmProviderSettings row,
        ILlmProvider provider, ModelScoutRecommendationRequest request, CancellationToken ct)
    {
        var localDaemon = OllamaProviderFamily.IsLocalDaemon(row.ProviderName);
        var actualEndpoint = localDaemon ? ollamaOptions.Value.Endpoint : row.Endpoint;
        // The adapter's endpoint, not an older settings row, owns this inventory.
        // An Ollama daemon on a public host cannot acquire this device's local proof.
        if (localDaemon && (!TryNormalizeLoopbackEndpoint(actualEndpoint, out _)
            || !string.IsNullOrWhiteSpace(row.Endpoint) && !TryNormalizeLoopbackEndpoint(row.Endpoint, out _))) return;
        var trustedLocal = localDaemon || LlmProviderLocalityPolicy.IsTrustedLocalProvider(row);
        var subscription = SubscriptionCliProviders.IsSubscriptionCliProvider(row.ProviderName);
        if (!trustedLocal && !subscription && provider is not ICredentialFreeLlmProvider
            && !(keys is not null ? await keys.HasApiKeyAsync(row.ProviderName).ConfigureAwait(false)
                : !string.IsNullOrWhiteSpace(row.ApiKey))) return;

        IReadOnlyList<OllamaInstalledModel>? installed = null;
        LlmModelCatalog catalog;
        if (localDaemon)
        {
            // /show's authoritative locality check excludes aliases of hosted models.
            var inventory = await ollama.InventoryAsync(actualEndpoint!, ct).ConfigureAwait(false);
            installed = inventory.Models.Where(model => model.IsOnDevice).ToArray();
            catalog = new(installed.Select(model => model.Name).ToArray(), "ollama-installed-artifacts");
        }
        else if (provider is ILlmModelCatalogProvider catalogProvider)
            catalog = await catalogProvider.GetModelCatalogAsync(ct).ConfigureAwait(false);
        else
        {
            // The legacy listing interface has no cancellation argument. Bound our wait
            // and observe late failures without inventing a configured-default fallback.
            var listing = provider.GetAvailableModelsAsync();
            try { catalog = new(await listing.WaitAsync(ct).ConfigureAwait(false), "provider-advertised-models"); }
            catch
            {
                _ = listing.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                throw;
            }
        }

        var rawModels = catalog.Models.Where(model => !string.IsNullOrWhiteSpace(model))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // A live, authenticated subscription CLI catalog proves the CLI's default lane (<prefix>:default)
        // is backed by an active account even when the CLI lists only concrete model slugs.
        if (subscription && rawModels.Count > 0 && !string.IsNullOrWhiteSpace(row.DefaultModel)
            && !rawModels.Contains(row.DefaultModel, StringComparer.OrdinalIgnoreCase))
        {
            rawModels.Add(row.DefaultModel);
        }

        var models = rawModels
            .Where(model => string.IsNullOrWhiteSpace(request.ExactModel)
                || model.Equals(request.ExactModel, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(model => request.ModelRequest is not null
                && ModelScoutModelRequests.PreferenceIndex(request.ModelRequest, row.ProviderName, model) != int.MaxValue)
            .ThenByDescending(model => model.Equals(row.DefaultModel, StringComparison.OrdinalIgnoreCase))
            .ThenBy(model => model, StringComparer.OrdinalIgnoreCase)
            .Take(MaxModelsPerProvider);
        foreach (var model in models)
        {
            ct.ThrowIfCancellationRequested();
            var detail = catalog.Details.FirstOrDefault(item => item.Id.Equals(model, StringComparison.OrdinalIgnoreCase));
            var artifact = installed?.SingleOrDefault(item => item.Name.Equals(model, StringComparison.OrdinalIgnoreCase));
            var capability = provider is ILlmModelCapabilityEvidenceProvider metadata
                ? await metadata.GetModelCapabilityEvidenceAsync(model, ct).ConfigureAwait(false) : null;
            if (capability is not null && (!capability.Provider.Equals(row.ProviderName, StringComparison.OrdinalIgnoreCase)
                || !capability.Model.Equals(model, StringComparison.OrdinalIgnoreCase)
                || (artifact is not null && (!capability.ArtifactDigest.Equals(artifact.Digest, StringComparison.Ordinal)
                    || !SameLoopbackEndpoint(actualEndpoint, capability.Endpoint)))))
                continue; // Never join metadata from another artifact or route.

            // Local daemon metadata is only admitted alongside fresh on-device inventory.
            var isLocal = trustedLocal && (!OllamaProviderFamily.IsOllamaFamily(row.ProviderName) || artifact is not null);
            var free = isLocal || subscription;
            var input = free ? 0m : detail?.InputPricePerMillionUsd / 1000m;
            var output = free ? 0m : detail?.OutputPricePerMillionUsd / 1000m;
            var supportsTools = capability?.SupportsToolUse ?? artifact?.SupportsTools ?? detail?.SupportsTools
                ?? (subscription && catalog.Details.Any(d => d.SupportsTools == true) ? true : (bool?)null);
            result.Add(new ModelScoutCandidate
            {
                Provider = row.ProviderName,
                Model = model,
                CapabilityScore = 75m,
                CapabilityEvidenceKind = ModelScoutCapabilityEvidenceKind.CatalogPrior,
                IsAvailable = true,
                IsLocal = isLocal,
                IsSubscription = subscription,
                SupportsToolUse = supportsTools,
                SupportsVision = capability?.SupportsVision,
                SupportsStructuredOutput = capability?.SupportsStructuredOutput,
                MaxContextTokens = capability?.MaxContextTokens ?? detail?.ContextTokens,
                InputCostPer1K = input,
                OutputCostPer1K = output,
                EstimatedCostUsd = input is not null && output is not null
                    ? request.EstimatedInputTokens / 1000m * input + request.EstimatedOutputTokens / 1000m * output : null,
                CapabilityEvidenceSource = "swarmcode-provider-catalog:provisional; " + catalog.Source,
                EvidenceSource = capability?.Source ?? catalog.Source,
                EvidenceVersion = artifact?.Digest,
                EvidenceTimestampUtc = capability?.ObservedAtUtc.UtcDateTime ?? DateTime.UtcNow,
                IsEvidenceCurrent = true,
                // No FunctionEvidence or measured score: inventory is not qualification.
            });
        }
    }

    private static bool SameLoopbackEndpoint(string? expected, string? observed)
        => TryNormalizeLoopbackEndpoint(expected, out var expectedEndpoint)
           && TryNormalizeLoopbackEndpoint(observed, out var observedEndpoint)
           && expectedEndpoint == observedEndpoint;

    private static bool TryNormalizeLoopbackEndpoint(string? endpoint, out string normalized)
    {
        normalized = "";
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !uri.IsLoopback
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0
            || uri.Query.Length > 0 || uri.Fragment.Length > 0) return false;
        normalized = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
            + uri.AbsolutePath.TrimEnd('/');
        return true;
    }
}
