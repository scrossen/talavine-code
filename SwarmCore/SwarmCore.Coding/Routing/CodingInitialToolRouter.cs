using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Actions;
using SwarmCore.Coding.Crystals;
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

    private static readonly HashSet<string> CrystalIds = new(CodingActionTools.AllToolIds, StringComparer.Ordinal);

    private static bool MentionsCrystals(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("crystal", StringComparison.OrdinalIgnoreCase)
            || text.Contains("crystallize", StringComparison.OrdinalIgnoreCase)
            || text.Contains("pin ", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unpin", StringComparison.OrdinalIgnoreCase)
            || text.Contains("sidebar", StringComparison.OrdinalIgnoreCase)
            || text.Contains("end of result", StringComparison.OrdinalIgnoreCase)
            || text.Contains("after-result", StringComparison.OrdinalIgnoreCase)
            || text.Contains("button", StringComparison.OrdinalIgnoreCase);
    }

    public AgentToolRoutingResult Route(AgentToolRoutingRequest request)
    {
        var candidates = request.CandidateTools;
        if (request.ToolsWithheldByUser == true)
            return AgentToolRoutingResult.Empty(candidates.Count, "tools withheld for this turn");
        // A restricted profile may omit discovery. Every admitted tool must still be usable.
        if (candidates.Count <= InitialIds.Count || !candidates.Any(t => t.ToolId == CallableToolDiscovery.ToolId
            && t.EngineRoles.HasFlag(ToolEngineRoles.ToolDiscovery)))
            return AgentToolRoutingResult.Unchanged(candidates, "all profile tools initially available");

        var includeCrystals = MentionsCrystals(request.UserMessage);
        var mentionsMarkdown = request.UserMessage?.Contains(".md", StringComparison.OrdinalIgnoreCase) == true
            || request.UserMessage?.Contains(".markdown", StringComparison.OrdinalIgnoreCase) == true;
        var selected = candidates
            .Where(t => InitialIds.Contains(t.ToolId) || (includeCrystals && CrystalIds.Contains(t.ToolId))
                || (mentionsMarkdown && t.ToolId == MarkdownCrystalTools.QueryMdToolId))
            .OrderBy(t => t.ToolId, StringComparer.Ordinal)
            .ToArray();
        return new AgentToolRoutingResult
        {
            Tools = selected,
            Metadata = new ToolRoutingMetadata
            {
                Applied = true, Reason = includeCrystals ? "coding + crystals tools selected" : "additional coding tools available through catalog search",
                SelectedCount = selected.Length, CandidateCount = candidates.Count,
                SelectedToolIds = selected.Select(t => t.ToolId).ToArray(),
                AllowToolResultFinalAnswer = false,
            },
        };
    }
}
