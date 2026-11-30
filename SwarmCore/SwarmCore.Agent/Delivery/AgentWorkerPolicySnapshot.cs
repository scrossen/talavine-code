using System.Globalization;
using System.Text.Json;

namespace SwarmCore.Agent.Delivery;

/// <summary>Immutable host-owned worker authority fields, excluding usage counters and mutable progress.</summary>
public sealed record AgentWorkerPolicySnapshot(Guid EmployeeId, string Actor, Guid MailboxId, string BossAddress,
    string Role, bool CanSend, bool CanSendExternal, decimal DailyCloudBudget, int DailySendLimit,
    string AllowedActions, string AllowedSkills, string AllowedSkillPermissions, string AllowedCapabilities, string Guardrails,
    bool EnableLanMessaging = false, string? BossLanHost = null, int? BossLanPort = null, string? RoleId = null, string? BossNotes = null)
{
    public string Fingerprint() => AgentPendingPlanResumeExpectation.HashText(JsonSerializer.Serialize(new object?[]
    {
        EmployeeId, Actor, MailboxId, BossAddress, Role, CanSend, CanSendExternal,
        DailyCloudBudget.ToString("G29", CultureInfo.InvariantCulture), DailySendLimit,
        AllowedActions, AllowedSkills, AllowedSkillPermissions, AllowedCapabilities, Guardrails,
        EnableLanMessaging, BossLanHost, BossLanPort, RoleId, BossNotes,
    }));
}
