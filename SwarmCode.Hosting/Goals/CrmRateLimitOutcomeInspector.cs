using System.Text.Json;
using System.Text.RegularExpressions;
using SwarmCode.Hosting.Mcp;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Goals;

/// <summary>Recognizes the first-party CRM's pre-dispatch SQL budget rejection in native receipts.</summary>
public sealed class CrmRateLimitOutcomeInspector(SwarmCodeDataPaths paths) : ICodingGoalOutcomeInspector
{
    private static readonly Regex BudgetRejection = new(
        @"\Acrm\.execute_sql is limited to [1-9][0-9]{0,8} calls every [1-9][0-9]{0,8} seconds per person\. Wait a moment, then try again\.\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public string Identity => "swarmcode.crm.sql-budget-rejection/v1";

    public Task<CodingGoalOutcomeInspection?> InspectAsync(ContinualObjectiveSnapshot goal, ContinualToolReceipt target,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Inspect(goal, target));
    }

    private CodingGoalOutcomeInspection? Inspect(ContinualObjectiveSnapshot goal, ContinualToolReceipt target)
    {
        if (target.ObjectiveId != goal.Id || target.ToolName != "codex.mcp_tool"
            || target.State != ContinualToolReceiptState.Completed || !target.WasDispatched || !target.IsError
            || target.CompletedAtUtc is null || target.SideEffect != ContinualSideEffectClass.Unknown
            || target.InputJson is null || target.Result is null) return null;

        try
        {
            using var input = JsonDocument.Parse(target.InputJson);
            using var result = JsonDocument.Parse(target.Result);
            if (input.RootElement.GetProperty("tool").GetString() != "crm.execute_sql") return null;
            var server = input.RootElement.GetProperty("server").GetString();
            if (!new ExternalMcpServersFile(paths).Read().Servers.Any(connection =>
                connection.Name == server && Uri.TryCreate(connection.Url, UriKind.Absolute, out var endpoint)
                && endpoint == new Uri("https://crm.talavine.com/mcp") && string.IsNullOrEmpty(endpoint.UserInfo)
                && string.IsNullOrEmpty(endpoint.Fragment))) return null;

            var content = result.RootElement.GetProperty("content");
            if (content.GetArrayLength() != 1 || content[0].GetProperty("type").GetString() != "text"
                || content[0].GetProperty("text").GetString() is not { } message || !BudgetRejection.IsMatch(message)
                || result.RootElement.GetProperty("structuredContent").ValueKind != JsonValueKind.Null
                || result.RootElement.GetProperty("_meta").ValueKind != JsonValueKind.Null) return null;

            return new(ContinualReceiptResolutionOutcome.KnownNoEffect,
                "The configured Talavine CRM returned its SQL rate-limit rejection. The CRM checks this budget before invoking the query. The saved receipt was inspected without replaying the query.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }
}
