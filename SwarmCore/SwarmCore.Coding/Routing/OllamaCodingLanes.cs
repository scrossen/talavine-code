using System.Security.Cryptography;
using System.Text;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCore.Coding.Routing;

/// <summary>Installed, tool-capable local models join the same hand-off policy as other lanes.</summary>
public static class OllamaCodingLanes
{
    public static IReadOnlyList<CodingLane> Merge(IReadOnlyList<CodingLane> configured, string endpoint,
        IReadOnlyList<OllamaInstalledModel> installed, IReadOnlyList<LocalModelPreference> preferences, bool preferOnDecline)
    {
        var result = configured.Select(Annotate).ToList();
        foreach (var model in installed.Where(m => m.SupportsTools && m.IsOnDevice).OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            if (result.Any(l => l.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase) && Matches(l, model))) continue;
            // Keep all installed tool-capable models selectable, including models without reduced-refusal labels.
            var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(model.Name)))[..12].ToLowerInvariant();
            var name = "ollama-" + suffix;
            if (result.Any(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
            var classification = LocalModelBehaviors.Classify(endpoint, model, preferences);
            result.Add(new(name, "Ollama", model.Name)
            {
                Priority = 80, HealthKey = "Ollama/" + model.Name + "/" + model.Digest,
                SelectionGroup = "Ollama",
                Description = $"Ollama · {classification.Behavior} · {classification.Evidence}",
                PreferOnDecline = Preferred(model),
                ReducedRefusal = classification.ReducedRefusal,
            });
        }
        return result;

        CodingLane Annotate(CodingLane lane)
        {
            if (!lane.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase)) return lane;
            var matches = installed.Where(m => Matches(lane, m)).ToArray();
            // An installed artifact's classification wins, including a person's correction to Standard.
            // A configured name still counts when that artifact is not in this inventory.
            var reduced = matches.Length > 0
                ? matches.Any(IsReduced)
                : lane.ReducedRefusal || LocalModelBehaviors.Classify(lane.Model).ReducedRefusal;
            return lane with
            {
                SelectionGroup = "Ollama",
                PreferOnDecline = matches.Any(Preferred),
                ReducedRefusal = reduced,
            };
        }

        bool IsReduced(OllamaInstalledModel model) => LocalModelBehaviors.Classify(endpoint, model, preferences).ReducedRefusal;

        bool Preferred(OllamaInstalledModel model) => preferOnDecline && model.SupportsTools && model.IsOnDevice
            && IsReduced(model)
            && (LocalModelBehaviors.Preference(endpoint, model, preferences)?.UseOnDecline ?? true);
    }

    private static bool Matches(CodingLane lane, OllamaInstalledModel model)
        => model.Name.Equals(lane.Model, StringComparison.OrdinalIgnoreCase) || model.Name.Equals(lane.Model + ":latest", StringComparison.OrdinalIgnoreCase);
}
