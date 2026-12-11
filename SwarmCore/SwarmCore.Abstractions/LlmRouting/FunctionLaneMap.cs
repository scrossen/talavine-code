namespace SwarmCore.Abstractions.LlmRouting;

/// <summary>
/// Maps legacy granular <see cref="FunctionTypes"/> and host demand signals to the
/// three editable work lanes (<see cref="LlmWorkLane"/>) plus fixed embeddings.
/// </summary>
public static class FunctionLaneMap
{
    private static readonly HashSet<string> DeepFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        FunctionTypes.CodingAssistant,
        FunctionTypes.CodeGeneration,
        FunctionTypes.WorkflowPlanning,
        FunctionTypes.BusinessSetupPlanning,
        FunctionTypes.BusinessProspectingPlanning,
        FunctionTypes.DataAnalysis,
        FunctionTypes.CrmAnalysis,
        FunctionTypes.DocumentProcessing,
        FunctionTypes.AgentInstructionChat,
        FunctionTypes.VibeBuilder,
        FunctionTypes.SystemOptimization,
        FunctionTypes.PromptOptimization,
        FunctionTypes.InstitutionalKnowledgeQuery,
    };

    private static readonly HashSet<string> ChatFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        FunctionTypes.AgentChat,
        FunctionTypes.Chatbot,
        FunctionTypes.AgentLoop,
        FunctionTypes.ContentGeneration,
        FunctionTypes.FAQAnswering,
        FunctionTypes.TicketResponse,
        FunctionTypes.BusinessProspectingDrafting,
        FunctionTypes.Translation,
        FunctionTypes.Troubleshooting,
        FunctionTypes.Vision,
        FunctionTypes.VisualAnalysis,
        FunctionTypes.CaptchaSolving,
        FunctionTypes.ImageGeneration,
        FunctionTypes.Default,
    };

    /// <summary>
    /// Resolves the routing lane for a call. Embedding functions always map to
    /// <see cref="LlmWorkLane.Embedding"/>; gated Matters and high-stakes work
    /// always promote to <see cref="LlmWorkLane.Deep"/>.
    /// </summary>
    public static LlmWorkLane Resolve(
        string? functionType,
        LlmTaskDemand? demand = null,
        bool isFrontierGated = false)
    {
        var normalized = functionType?.Trim() ?? string.Empty;
        if (string.Equals(normalized, FunctionTypes.TextEmbedding, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, FunctionTypes.ImageEmbedding, StringComparison.OrdinalIgnoreCase))
        {
            return LlmWorkLane.Embedding;
        }

        if (isFrontierGated
            || demand?.Complexity == LlmTaskComplexity.HighStakes
            || demand?.Surface == LlmWorkSurface.EvidenceWorkspace
            || DeepFunctions.Contains(normalized))
        {
            return LlmWorkLane.Deep;
        }

        if (ChatFunctions.Contains(normalized))
        {
            return LlmWorkLane.Chat;
        }

        return LlmWorkLane.Background;
    }

    public static string DisplayName(LlmWorkLane lane) => lane switch
    {
        LlmWorkLane.Background => "Background & Inbox",
        LlmWorkLane.Chat => "Everyday Chat",
        LlmWorkLane.Deep => "Deep Work & Matters",
        LlmWorkLane.Embedding => "Search Embeddings",
        _ => "Automatic",
    };

    public static string Description(LlmWorkLane lane) => lane switch
    {
        LlmWorkLane.Background => "Quiet inbox cleanup, filing, summaries, and background extraction. Prefers free local AI on AC power.",
        LlmWorkLane.Chat => "Tala and quick interactive questions. Prefers your connected AI subscriptions first, then APIs, then local AI.",
        LlmWorkLane.Deep => "Matters legal/evidence review, planning, and coding. Requires a top-tier model unless you approve a fallback once.",
        LlmWorkLane.Embedding => "Pinned search-index model managed safely with index rebuild checks.",
        _ => "Automatic model selection.",
    };
}
