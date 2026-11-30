using System.Security.Cryptography;
using System.Text;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCore.Coding.Routing;

public interface ICodingArtifactSwitchSource
{
    Task<CodingLane?> GetExplicitArtifactLaneAsync(string conversationId, string laneName, string provider, string model, CancellationToken ct);
}

/// <summary>Installed, tool-capable local models join the same hand-off policy as other lanes.</summary>
public static class OllamaCodingLanes
{
    public static IReadOnlyList<CodingLane> Merge(IReadOnlyList<CodingLane> configured, string endpoint,
        IReadOnlyList<OllamaInstalledModel> installed, IReadOnlyList<LocalModelPreference> preferences, bool preferOnDecline,
        IReadOnlyList<ManagedOllamaArtifact>? managed = null)
    {
        LocalInferenceRoute? Proof(string provider, string model, OllamaInstalledModel? installedModel)
            => installedModel is { SupportsTools: true, IsOnDevice: true, HasInstalledWeights: true }
                && !string.IsNullOrWhiteSpace(installedModel.Digest) && LlmProviderLocalityPolicy.IsLocalEndpoint(endpoint)
                ? new(provider, model, endpoint, installedModel.Digest) : null;
        bool Eligible(OllamaInstalledModel model) => managed is null || ManagedOllamaArtifact.Allows(managed, endpoint, model);
        var result = configured.Where(lane => !lane.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase)
            || managed?.Any(a => a.Matches(endpoint, lane.Model)) != true
            || installed.Any(model => MatchesInstalledModel(lane, model) && Eligible(model))).Select(lane =>
        {
            if (!lane.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase)) return lane;
            var model = installed.FirstOrDefault(m => MatchesInstalledModel(lane, m) && m.IsOnDevice);
            return Annotate(lane, model) with
            {
                ModelLocation = model is null ? CodingModelLocation.Unknown : Location(endpoint), SelectionGroup = "Ollama",
                ArtifactBinding = model is null ? null : new(endpoint, model.Name, model.Digest),
                PreferOnDecline = model is not null && Preferred(model), LocalInferenceRoute = Proof(lane.Provider, lane.Model, model),
            };
        }).ToList();
        foreach (var model in installed
            .Where(m => m.SupportsTools && m.IsOnDevice && Eligible(m)
                && !m.Capabilities.Contains("embedding", StringComparer.OrdinalIgnoreCase))
            .OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            if (result.Any(l => l.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase) && MatchesInstalledModel(l, model))) continue;
            // Keep all installed tool-capable models selectable, including models without reduced-refusal labels.
            var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(model.Name)))[..12].ToLowerInvariant();
            var name = "ollama-" + suffix;
            if (result.Any(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
            var classification = LocalModelBehaviors.Classify(endpoint, model, preferences);
            var priority = classification.Behavior switch
            {
                LocalModelBehavior.Abliterated => 80,
                LocalModelBehavior.Uncensored => 81,
                _ => 85,
            };
            result.Add(new(name, "Ollama", model.Name)
            {
                LocalInferenceRoute = Proof("Ollama", model.Name, model),
                ArtifactBinding = new(endpoint, model.Name, model.Digest),
                ModelLocation = Location(endpoint),
                Priority = priority, HealthKey = "Ollama/" + model.Name + "/" + model.Digest,
                SelectionGroup = "Ollama",
                Description = $"Ollama · {classification.Behavior} · {classification.Evidence}",
                PreferOnDecline = Preferred(model),
                ReducedRefusal = classification.ReducedRefusal,
            });
        }
        return result;

        CodingLane Annotate(CodingLane lane, OllamaInstalledModel? model)
        {
            if (!lane.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase)) return lane;

            // An installed artifact's classification wins, including a person's correction to Standard.
            // A configured name still counts when that artifact is not in this inventory.
            var reduced = model is not null
                ? IsReduced(model)
                : lane.ReducedRefusal || LocalModelBehaviors.Classify(lane.Model).ReducedRefusal;
            return lane with
            {
                ReducedRefusal = reduced,
            };
        }

        bool IsReduced(OllamaInstalledModel model) => LocalModelBehaviors.Classify(endpoint, model, preferences).ReducedRefusal;

        bool Preferred(OllamaInstalledModel model) => preferOnDecline && model.SupportsTools && model.IsOnDevice
            && IsReduced(model)
            && (LocalModelBehaviors.Preference(endpoint, model, preferences)?.UseOnDecline ?? true);
    }

    private static CodingModelLocation Location(string endpoint) => !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
        ? CodingModelLocation.Unknown : uri.IsLoopback ? CodingModelLocation.ThisDevice : CodingModelLocation.RemoteServer;

    public static bool MatchesInstalledModel(CodingLane lane, OllamaInstalledModel model)
        => ManagedOllamaArtifact.ModelKey(model.Name) == ManagedOllamaArtifact.ModelKey(lane.Model);
}
