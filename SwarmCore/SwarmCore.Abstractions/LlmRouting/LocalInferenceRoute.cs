namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>Metadata-proved model at a local inference server. Dispatch must recheck the server and artifact.</summary>
public sealed record LocalInferenceRoute(string Provider, string Model, string Endpoint, string ArtifactDigest)
{
    public bool Matches(string? provider, string? model) =>
        string.Equals(Provider, provider, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Model, ModelReasoningSelection.Split(model ?? "").Model, StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(ArtifactDigest) && LlmProviderLocalityPolicy.IsLocalEndpoint(Endpoint);
}

/// <summary>The adapter enforces the exact endpoint, model digest and on-server inference before sending content.</summary>
public interface ILocalInferenceToolUseProvider : IToolUseProvider { }

/// <summary>Host-owned source-task restriction for helpers that run outside a foreground turn.</summary>
public interface ITaskInferenceDestinationPolicy
{
    Task<bool> RequiresLocalInferenceAsync(string conversationId, CancellationToken ct);
}

/// <summary>Auxiliary work started inside a restricted task inherits its restriction, including work after an await.</summary>
public static class LocalInferenceTaskScope
{
    private static readonly AsyncLocal<bool> Restricted = new();
    public static bool Required => Restricted.Value;
    public static IDisposable? Enter(bool required)
    {
        if (!required || Required) return null;
        Restricted.Value = true;
        return new Restore();
    }
    private sealed class Restore : IDisposable
    {
        public void Dispose() => Restricted.Value = false;
    }
    public const string HoldReason = "Local inference only requires an installed tool-capable model on a verified local inference server.";
    public static void RequireBoundCall(LocalInferenceRoute? route)
    {
        if (Required && route is null)
            throw new InvalidOperationException("This auxiliary model call has no verified local inference destination.");
    }
}
