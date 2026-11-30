using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.Configuration;

namespace SwarmCore.Agent.Continual;

/// <summary>Trusted host proof authority, never an agent tool or caller-supplied route hint.</summary>
public interface IContinualAcceptanceRouteAuthority
{
    /// <summary>Explicit trusted host audit lane; default preserves ordinary legacy routing.</summary>
    string IndependentAuditFunctionType => FunctionTypes.AgentChat;
    Task<LlmRouterOptions> AuthorizeAsync(ContinualAcceptanceRequest request, string functionType,
        string prompt, LlmRouterOptions options, CancellationToken ct);
}

public static class ContinualAcceptanceRoutePolicy
{
    public static bool UsesProviderInvocationBudget(ContinualAcceptanceRequest request)
        => request.UseProviderInvocationBudget && request.Objective?.Mission is null
            && (!request.RequireExactRoute || (request.ExactRouteProvenance is LlmOverrideProvenance.Profile or LlmOverrideProvenance.User)
                && !string.IsNullOrWhiteSpace(request.Provider) && SubscriptionCliProviders.IsSubscriptionCliProvider(request.Provider));

    public sealed record ExecutionFallback(string Provider, string Model);

    /// <summary>Resolve only the saved execution route. Native qualified model keys already name their provider;
    /// no provider/model selection, settings write or qualification is performed here.</summary>
    public static bool TryResolveExecutionFallback(ContinualAcceptanceRequest request, out ExecutionFallback? route)
    {
        route = null;
        if (string.IsNullOrWhiteSpace(request.Model)) return false;
        var provider = request.Provider;
        var qualifiedProvider = SubscriptionCliCatalog.ProviderForModel(request.Model);
        if (string.IsNullOrWhiteSpace(provider))
        {
            var colon = request.Model.IndexOf(':');
            if (qualifiedProvider is null || colon <= 0 || colon == request.Model.Length - 1
                || request.Model.Any(char.IsWhiteSpace) || request.Model.Any(char.IsControl)
                || request.Model.EndsWith('@')) return false;
            provider = qualifiedProvider;
        }
        route = new(provider, request.Model); // Preserve the complete model key, including its selected reasoning effort.
        return true;
    }

    public static void RequireExactPin(ContinualAcceptanceRequest request, LlmRouterOptions options)
    {
        if (request.RequireExactRoute && (string.IsNullOrWhiteSpace(request.Provider) || string.IsNullOrWhiteSpace(request.Model)
            || options.OverrideProvider != request.Provider || options.OverrideModel != request.Model
            || !options.DisableFallback || options.RequiresToolUse))
            throw new UnauthorizedAccessException("Independent auditing must retain the exact host pin without fallback or tool authority.");
    }
}
