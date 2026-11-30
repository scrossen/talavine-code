using System.Text.Json.Nodes;
using SwarmCore.Coding.Routing;
using SwarmCore.Agent.Continual;

namespace SwarmCore.Coding.SelfImprovement;

public enum CodingBlockerKind { ToolRecovery, CapabilityGap, HandoffExhausted, AuthorityRequired, Transient, OutcomeUnknown }

/// <summary>Controlled host evidence; no commands, credentials or tool-result bodies enter the repair prompt.</summary>
public sealed record CodingBlocker(CodingBlockerKind Kind, string Component, string EvidenceId,
    DateTimeOffset ObservedAtUtc, IReadOnlyList<string> ToolCallIds)
{
    public Guid? GoalId { get; init; }
    public string? WorkIntentDigest { get; init; }
    // Preserve the superseded, unaccepted execution checkpoint when a canonical software blocker parks work.
    public ContinualVerificationCandidate? RetiredVerificationCandidate { get; init; }
    public bool Repairable => Kind is CodingBlockerKind.ToolRecovery or CodingBlockerKind.CapabilityGap or CodingBlockerKind.HandoffExhausted;
    public static bool ValidIdentifier(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
}

/// <summary>Classifies failure evidence, never authority. A repair still needs reproduction, acceptance and installed proof.</summary>
public static class CodingBlockerPolicy
{
    public static CodingBlocker? FromReceipts(ContinualObjectiveSnapshot goal, DateTimeOffset now)
    {
        if (SwarmCore.Coding.Goals.CodingGoalPayload.Read(goal).RepairObservationAfterAttempt is { } after && goal.AttemptCount <= after) return null;
        var failures = new Dictionary<string, List<(string Id, string Result)>>(StringComparer.Ordinal);
        CodingBlocker? gap = null;
        foreach (var receipt in goal.Receipts.Where(r => r.Attempt == goal.AttemptCount && r.State == ContinualToolReceiptState.Completed).OrderBy(r => r.Sequence))
        {
            if (!RepeatedToolCallGuard.IsFailureResult(receipt.IsError, receipt.Result ?? "")) { failures.Clear(); gap = null; }
            else
            {
                if (!failures.TryGetValue(receipt.ToolName, out var list)) failures[receipt.ToolName] = list = [];
                list.Add((receipt.ToolCallId, receipt.Result ?? ""));
            }
            if (receipt.ToolName == "harness.decline" && receipt.InputJson is { } input)
            {
                try
                {
                    var reason = JsonNode.Parse(input)?.AsObject().FirstOrDefault(p => p.Key.Equals("reason", StringComparison.OrdinalIgnoreCase)).Value?.GetValue<string>();
                    if (reason is not null) gap = CapabilityGap(reason, receipt.ToolCallId, now);
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException) { }
            }
        }
        return failures.Select(p => ToolRecovery(p.Key, p.Value, now)).FirstOrDefault(b => b is not null) ?? gap;
    }
    private static readonly string[] Authority = ["approvalpending", "approval required", "permission", "denied", "forbidden", "not allowed",
        "refused", "refusal", "policy", "credential", "password", "sign in", "sign-in", "oauth", "captcha", "consent", "terms of service", "spending limit"];
    private static readonly string[] Transient = ["rate limit", "rate_limit", "quota", "429", "timeout", "timed out", "http", "socket", "network", "unavailable", "outage", "disk", "no space"];
    private static readonly string[] Unknown = ["outcome unknown", "outcome is uncertain", "unconfirmed", "may have completed"];

    public static CodingBlockerKind? Hold(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            if (JsonNode.Parse(text) is JsonObject obj)
            {
                if (obj.Any(p => (p.Key.Equals("refused", StringComparison.OrdinalIgnoreCase) || p.Key.Equals("requiresApproval", StringComparison.OrdinalIgnoreCase))
                    && p.Value is JsonValue scalar && scalar.TryGetValue<bool>(out var refused) && refused)) return CodingBlockerKind.AuthorityRequired;
                text = string.Join(" ", obj.Where(p => new[] { "error", "message", "reason", "status", "code" }.Contains(p.Key, StringComparer.OrdinalIgnoreCase))
                    .Select(p => p.Value?.ToString()));
            }
        }
        catch (System.Text.Json.JsonException) { }
        if (Authority.Any(s => text.Contains(s, StringComparison.OrdinalIgnoreCase))) return CodingBlockerKind.AuthorityRequired;
        if (Unknown.Any(s => text.Contains(s, StringComparison.OrdinalIgnoreCase))) return CodingBlockerKind.OutcomeUnknown;
        if (Transient.Any(s => text.Contains(s, StringComparison.OrdinalIgnoreCase))) return CodingBlockerKind.Transient;
        return null;
    }

    public static CodingBlocker? ToolRecovery(string tool, IReadOnlyList<(string Id, string Result)> failures, DateTimeOffset now)
    {
        if (!CodingBlocker.ValidIdentifier(tool) || failures.Count < 3
            || failures.Where(f => !RepeatedToolCallGuard.IsRecoveryBlock(f.Result)).Any(f => Hold(f.Result) is not null)
            || !RepeatedToolCallGuard.IsRecoveryBlock(failures[^1].Result)
            || failures.Take(failures.Count - 1).Count(f => !RepeatedToolCallGuard.IsRecoveryBlock(f.Result)) < 2) return null;
        var ids = failures.Select(f => f.Id).Where(CodingBlocker.ValidIdentifier).Distinct(StringComparer.Ordinal).TakeLast(16).ToArray();
        if (ids.Length < 3) return null;
        return new(CodingBlockerKind.ToolRecovery, tool, ids[^1], now, ids);
    }

    public static CodingBlocker? CapabilityGap(string reason, string callId, DateTimeOffset now)
        => Hold(reason) is null && CapabilityGapHeuristics.IsCapabilityGap(reason) && CodingBlocker.ValidIdentifier(callId)
            ? new(CodingBlockerKind.CapabilityGap, "harness.decline", callId, now, [callId]) : null;
}
