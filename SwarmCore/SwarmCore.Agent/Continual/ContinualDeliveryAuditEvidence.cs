using System.Text;
using System.Text.Json;

namespace SwarmCore.Agent.Continual;

/// <summary>
/// Lossless, bounded evidence for delivery verification. Source text is data;
/// clipping a JSON prefix can discard the actual records and their citations.
/// Hosts redact secrets before persisting receipts, but retain their contents.
/// </summary>
public static class ContinualDeliveryAuditEvidence
{
    // This JSON is model input, never HTML. Avoid expanding every quote in nested
    // tool JSON into \u0022: that can reject intact evidence solely due to encoding.
    private static readonly JsonSerializerOptions PromptJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    // This is a payload ceiling, not a provider context override. Normal router
    // admission still applies. Overflow stays verification-only, never replay.
    public const int MaximumCharacters = 256_000;

    public static bool TryFormat(IEnumerable<DeliveryAuditEvidenceReceipt> receipts, out string evidence)
        => TryFormat(receipts, r => r.Input, r => r.Result, out evidence);

    public static bool TryFormatWorkerObservations(IEnumerable<WorkerToolObservation> observations, out string evidence)
        => TryFormatWorkerObservations(observations, MaximumCharacters, out evidence);

    public static bool TryFormatWorkerObservations(IEnumerable<WorkerToolObservation> observations, int maximumCharacters, out string evidence)
        => TryFormat(observations, r => r.InputJson, r => r.Result, out evidence, maximumCharacters);

    private static bool TryFormat<T>(IEnumerable<T> receipts, Func<T, string?> input,
        Func<T, string?> result, out string evidence, int maximumCharacters = MaximumCharacters)
    {
        if (maximumCharacters is < 4096 or > 1_048_576) throw new ArgumentOutOfRangeException(nameof(maximumCharacters));
        var builder = new StringBuilder("[");
        foreach (var receipt in receipts)
        {
            // Avoid constructing an oversized serialization, and recognize old
            // persisted receipts whose trailing evidence was already discarded.
            if ((long)(input(receipt)?.Length ?? 0) + (result(receipt)?.Length ?? 0) > maximumCharacters
                || input(receipt)?.EndsWith(" …[truncated]", StringComparison.Ordinal) == true
                || result(receipt)?.EndsWith(" …[truncated]", StringComparison.Ordinal) == true)
            {
                evidence = string.Empty;
                return false;
            }
            var serialized = JsonSerializer.Serialize(receipt, PromptJson);
            if (builder.Length + (long)serialized.Length + 2 > maximumCharacters)
            {
                evidence = string.Empty;
                return false;
            }
            if (builder.Length > 1) builder.Append(',');
            builder.Append(serialized);
        }
        evidence = builder.Append(']').ToString();
        return true;
    }

    public const string UnavailableReason =
        "The complete saved tool evidence cannot fit in one delivery audit, or an older receipt was truncated. "
        + "The saved result remains unverified; preserve completed actions and verify their evidence without repeating them.";
}

/// <summary>Host-selected evidence payload ceiling; provider context and spending admission remain authoritative.</summary>
public sealed record WorkerDeliveryAuditPolicy(int MaximumEvidenceCharacters = ContinualDeliveryAuditEvidence.MaximumCharacters)
{
    public int MaximumAuthorityCharacters { get; init; } = SwarmCore.Agent.Runtime.AgentTaskAuthority.DefaultMaximumCharacters;
    public int MaximumOutputCharacters { get; init; } = 32_000;
}

public sealed record DeliveryAuditEvidenceReceipt(
    string Reference, string Tool, string Status, string SideEffect, string? Input, string? Result)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ContinualReceiptResolution? HostResolution { get; init; }
}
