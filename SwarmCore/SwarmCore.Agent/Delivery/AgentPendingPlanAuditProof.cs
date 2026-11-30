using System.Text.Json;

namespace SwarmCore.Agent.Delivery;

/// <summary>A repair may replace a saved plan only after the host auditor rejected that exact goal/output.</summary>
public static class AgentPendingPlanAuditProof
{
    public static bool IsRejectedPlan(Guid goalId, string? pendingPlanJson, IEnumerable<string> verificationHistory)
    {
        try
        {
            if (pendingPlanJson is null || verificationHistory.LastOrDefault() is not { } last) return false;
            using var plan = JsonDocument.Parse(pendingPlanJson); using var audit = JsonDocument.Parse(last);
            var root = audit.RootElement;
            if (!root.TryGetProperty("GoalId", out var goal) && !root.TryGetProperty("goalId", out goal)) return false;
            return goal.GetGuid() == goalId && root.GetProperty("outcome").GetString() == "fail"
                && string.Equals(root.GetProperty("outputDigest").GetString(),
                    AgentPendingPlanResumeExpectation.HashText(plan.RootElement.GetProperty("body").GetString() ?? ""), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        { return false; }
    }
}
