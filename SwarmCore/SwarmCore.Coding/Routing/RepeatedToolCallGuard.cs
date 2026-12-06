using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Runtime;

namespace SwarmCore.Coding.Routing;

/// <summary>
/// Coding-options adapter over <see cref="AgentRepeatedToolCallGuard"/> so coding and non-coding
/// turns share one implementation and identical markers.
/// </summary>
public sealed class RepeatedToolCallGuard(IOptions<CodingOptions> options) : IToolInvocationGuard
{
    private readonly AgentRepeatedToolCallGuard _inner = new();

    public bool InspectsReadOnlyCalls => true;

    public const string BlockMarker = AgentRepeatedToolCallGuard.BlockMarker;
    public const string RecoveryMarker = AgentRepeatedToolCallGuard.RecoveryMarker;
    public const string ReadOnlyRepeatMarker = AgentRepeatedToolCallGuard.ReadOnlyRepeatMarker;

    public static bool IsRecoveryBlock(string? result) => AgentRepeatedToolCallGuard.IsRecoveryBlock(result);
    public static bool IsFailureResult(bool isError, string content) => AgentRepeatedToolCallGuard.IsFailureResult(isError, content);

    public Task<ToolGuardDecision> InspectAsync(ToolInvocationRequest request, CancellationToken ct = default)
        => _inner.InspectWithLimitAsync(request, options.Value.RepeatedCallLimit);

    internal static int CountIdenticalReadOnlySuccesses(
        IReadOnlyList<ChatMessage> transcript,
        string toolId,
        string inputJson,
        out int priorRedirects)
        => AgentRepeatedToolCallGuard.CountIdenticalReadOnlySuccesses(transcript, toolId, inputJson, out priorRedirects);

    internal static int CountIdenticalFailures(IReadOnlyList<ChatMessage> transcript, string toolId, string inputJson)
        => AgentRepeatedToolCallGuard.CountIdenticalFailures(transcript, toolId, inputJson);

    internal static int CountRepeatedError(IReadOnlyList<ChatMessage> transcript, string toolId)
        => AgentRepeatedToolCallGuard.CountRepeatedError(transcript, toolId);
}
