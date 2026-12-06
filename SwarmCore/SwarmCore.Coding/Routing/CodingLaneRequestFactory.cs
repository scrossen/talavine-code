using SwarmCore.Agent.Runtime;
namespace SwarmCore.Coding.Routing;

/// <summary>Execution request construction and scope predicate; evidence uses the same narrowed inputs.</summary>
public static class CodingLaneRequestFactory
{
    public static bool AllowsNativeScope(CodingTurnRequest request)
        => (request.CommunicationScope ?? AgentCommunicationScope.None).UserInitiated
           && !request.UnattendedAgentTurn && request.AllowNativeLanes && request.HostCompletionBarrier is null;
    public static AgentTurnRequest CreateEngine(CodingTurnRequest request, CodingLane lane,
        string root, AgentCommunicationScope scopeAuthority, Guid profileId, string message,
        bool continuation, CodingExecutionLimits limits, long? reportedTokens,
        IReadOnlyList<TurnImageAttachment>? images = null, IReadOnlyList<TurnFileAttachment>? files = null,
        IReadOnlyDictionary<string,string>? metadata = null)
        => new AgentTurnRequest
                    {
                        ContextObservation = request.ContextObservation,
                        ExecutionLimits = new AgentTurnExecutionLimits(limits.MaxIterations, limits.Timeout,
                            (int)Math.Clamp(limits.MaxCumulativeTokens > 0 ? limits.MaxCumulativeTokens - (reportedTokens ?? 0) : 0, 0, int.MaxValue)),
                        IsContinuation = continuation,
                        ConversationId = request.ConversationId,
                        GoalId = request.GoalId, GoalMailbox = request.GoalMailbox, GoalMessageLeaseToken = request.GoalMessageLeaseToken,
                        HostCompletionBarrier = request.HostCompletionBarrier,
                        HostToolsWithheld = request.HostToolsWithheld,
                        UserMessage = request.Attachments.Count == 0 ? message : message + "\n\n" + Files.CodingAttachments.EvidenceBoundary,
                        AuthenticatedOriginalUserMessage = request.AuthenticatedOriginalUserMessage
                            ?? (scopeAuthority.UserInitiated ? request.UserMessage : null),
                        SystemPromptSupplement = request.SystemPromptSupplement,
                        Images = images,
                        Files = files,
                        CommunicationScope = scopeAuthority,
                        ProfileIdOverride = profileId,
                        ProviderOverride = lane.Provider,
                        LocalInferenceRoute = request.LocalInferenceOnly ? lane.LocalInferenceRoute : null,
                        ModelOverride = SwarmCore.Abstractions.LlmRouting.ModelReasoningSelection.Split(lane.Model).Model,
                        RouteOverrideProvenance = request.RouteOverrideProvenance,
                        RoutingInteractivity = request.RoutingInteractivity,
                        ReasoningEffort = SwarmCore.Abstractions.LlmRouting.ModelReasoningSelection.Split(lane.Model).Effort,
                        // SwarmCode owns visible retries and terminal refusals. An inner router
                        // must not switch models behind those host-level rules.
                        DisableRouteFallback = request.LocalInferenceOnly || request.SelectionPinned || request.RequireSelectedRoute || request.StopOnRefusal || request.DisableRouteFallback,
                        BypassLaneOrchestration = true,
                        CompactWorkingContextFirst = request.CompactWorkingContextFirst,
                        // Tools resolve and fence paths to this conversation's repository for this turn only.
                        WorkspaceRoot = root,
                        ValidateWorkingContextSourceCallsAsync = request.ValidateWorkingContextSourceCallsAsync,
                        Metadata = metadata,
                        UnattendedAgentTurn = request.UnattendedAgentTurn,
                        CurrentView = request.CurrentView,
                        RoutingDemand = request.RoutingDemand,
                    };
}
