using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Extensions;
using SwarmCore.Coding.Planning;
using SwarmCore.Coding.Tools;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Routing;

/// <summary>Start with the common repository workflow. Other admitted tools remain discoverable.</summary>
internal sealed class CodingInitialToolRouter : IAgentToolRouter
{
    private static readonly HashSet<string> InitialIds = new(StringComparer.Ordinal)
    {
        CallableToolDiscovery.ToolId, ListFilesTool.ToolId, ReadFileTool.ToolId, WriteFileTool.ToolId,
        GlobTool.ToolId, GrepTool.ToolId, EditFileTool.ToolId, ShellExecTool.ToolId,
        GitStatusTool.ToolId, GitDiffTool.ToolId, GitCommitTool.ToolId, PlanTools.ReadToolId, PlanTools.UpdateToolId,
        HarnessDeclineTool.ToolId, CodingSkillTools.ReadToolId,
    };

    public AgentToolRoutingResult Route(AgentToolRoutingRequest request)
    {
        var candidates = request.CandidateTools;
        if (request.ToolsWithheldByUser == true)
            return AgentToolRoutingResult.Empty(candidates.Count, "tools withheld for this turn");
        // A restricted profile may omit discovery. Every admitted tool must still be usable.
        if (candidates.Count <= InitialIds.Count || !candidates.Any(t => t.ToolId == CallableToolDiscovery.ToolId
            && t.EngineRoles.HasFlag(ToolEngineRoles.ToolDiscovery)))
            return AgentToolRoutingResult.Unchanged(candidates, "all profile tools initially available");

        var selected = candidates.Where(t => InitialIds.Contains(t.ToolId)).OrderBy(t => t.ToolId, StringComparer.Ordinal).ToArray();
        return new AgentToolRoutingResult
        {
            Tools = selected,
            Metadata = new ToolRoutingMetadata
            {
                Applied = true, Reason = "additional coding tools available through catalog search",
                SelectedCount = selected.Length, CandidateCount = candidates.Count,
                SelectedToolIds = selected.Select(t => t.ToolId).ToArray(),
                AllowToolResultFinalAnswer = false,
            },
        };
    }
}
