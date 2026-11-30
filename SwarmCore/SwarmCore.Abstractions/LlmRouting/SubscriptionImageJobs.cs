using System.Text.Json.Serialization;

namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>One subscription job, not a USD allowance or a count of internal native image calls.</summary>
public sealed record SubscriptionImageJobRequest(Guid OperationId, string Provider, string Model,
    string AccountScopeHash, string Prompt, string RequestedAspectRatio,
    int MaxAcceptedOutputs, int MaxOriginalBytes, DateTimeOffset DeadlineUtc);

/// <summary>Host-owned, runtime-only authority and durable pre-dispatch barriers.</summary>
public sealed record SubscriptionImageJobExecution(
    Func<CancellationToken, Task> RequireCurrentAuthorityAsync,
    Func<string, CancellationToken, Task> RecordNativeThreadAsync,
    Func<string, string, CancellationToken, Task> RecordTurnDispatchIntentAsync,
    Func<byte[], LlmGeneratedImage> ValidateOriginal);

public sealed record SubscriptionImageJobResult(string Provider, string Model, string AccountScopeHash,
    string ThreadId, string TurnId, string ItemId,
    [property: JsonIgnore] LlmGeneratedImage Image, string? ObservedBackend = null,
    string? ProviderProofId = null, string? ProviderProofSha256 = null);

/// <summary>No automatic fallback, retry, sign-in or account selection is permitted by this call.</summary>
public interface ISubscriptionImageJobProvider
{
    Task<SubscriptionImageJobResult> GenerateAsync(SubscriptionImageJobRequest request,
        SubscriptionImageJobExecution execution, CancellationToken cancellationToken = default);
}
