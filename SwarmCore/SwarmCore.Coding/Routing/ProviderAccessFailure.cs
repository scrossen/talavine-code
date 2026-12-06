using SwarmCore.Agent.Routing;

namespace SwarmCore.Coding.Routing;

internal static class ProviderAccessFailure
{
    internal static bool IsSubscriptionDenied(string? text)
        => AgentRefusalClassifier.IsSubscriptionDenied(text);
}
