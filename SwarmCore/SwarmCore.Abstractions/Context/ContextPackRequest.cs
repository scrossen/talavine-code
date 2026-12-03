namespace SwarmCore.Abstractions.Context;

/// <summary>
/// Describes the question a host surface (Talavine, CRM, Talavine Code, MCP, or an agent)
/// is asking the shared context engine. The engine translates this into a source-backed,
/// ranked, diversified, and wire-budgeted <see cref="ContextPack"/>.
/// </summary>
public sealed record ContextPackRequest
{
    public required string Purpose { get; init; }
    public required string Audience { get; init; }
    public required string Query { get; init; }

    /// <summary>Optional evaluation clock; one instant governs every retrieval lane.</summary>
    public DateTimeOffset? Now { get; init; }

    public Guid? ProfileId { get; init; }
    public string? ConversationId { get; init; }
    public string? CurrentViewKind { get; init; }
    public string? CurrentViewId { get; init; }
    public ContextPolicy Policy { get; init; } = ContextPolicy.Default;
    public ContextQueryPlan? Plan { get; init; }
    public IReadOnlyDictionary<string, string> Hints { get; init; } = new Dictionary<string, string>();
}
