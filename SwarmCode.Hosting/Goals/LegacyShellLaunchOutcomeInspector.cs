using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Goals;

/// <summary>Recovers exact own-host call identity when an older receipt omitted the oversized input.</summary>
internal sealed class LegacyShellLaunchOutcomeInspector(FileAgentSessionStore transcripts, ICapabilityCatalog catalog)
    : ICodingGoalOutcomeInspector
{
    public string Identity => "swarmcode.host.legacy-shell-launch/v2";

    public async Task<CodingGoalOutcomeInspection?> InspectAsync(ContinualObjectiveSnapshot goal, ContinualToolReceipt target,
        CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows() || goal.Mission is not null || goal.Id != target.ObjectiveId
            || target.ToolName != "codex.mcp_tool" || target.SideEffect != ContinualSideEffectClass.Exec
            || !target.IsError || target.Result is null) return null;

        var transcript = await transcripts.LoadAsync(goal.ConversationId, ct).ConfigureAwait(false);
        var call = transcript.Where(message => message.Role == ChatRole.Assistant).SelectMany(message => message.Parts)
            .OfType<ToolUsePart>().Where(part => part.Id == target.ToolCallId).Take(2).ToArray();
        var reply = transcript.Where(message => message.Role == ChatRole.Tool).SelectMany(message => message.Parts)
            .OfType<ToolResultPart>().Where(part => part.ToolUseId == target.ToolCallId).Take(2).ToArray();
        if (call.Length != 1 || reply.Length != 1 || call[0].Name != target.ToolName
            || !reply[0].IsError || reply[0].Content != target.Result) return null;
        var input = call[0].Input.ToJsonString();
        if (target.InputJson is not null && !System.Text.Json.Nodes.JsonNode.DeepEquals(call[0].Input,
            System.Text.Json.Nodes.JsonNode.Parse(target.InputJson))) return null;
        var inspector = new OwnHostProcessCompletionInspector(catalog);
        return inspector.InspectLegacyOversizedLaunch(target, input) ?? inspector.InspectLegacyDeniedLaunch(target, input);
    }
}
