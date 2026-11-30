namespace SwarmCore.Agent.Continual;

/// <summary>Host supplies active work only. Background progress never raises
/// request priority. Older work remains saved while the latest request owns its chat.</summary>
public static class ConversationWorkPriority
{
    public sealed record Candidate
    {
        public Guid Id { get; init; }
        public string ConversationId { get; init; } = "";
        public DateTime RequestedAtUtc { get; init; }
    }

    // Keep this expression queryable: persistence hosts apply the same policy
    // before paging and inside their atomic claim, without loading all histories.
    public static IQueryable<Candidate> Latest(IQueryable<Candidate> active)
        => active.Where(work => active.Where(other => other.ConversationId == work.ConversationId)
            .OrderByDescending(other => other.RequestedAtUtc).ThenByDescending(other => other.Id)
            .Select(other => other.Id).FirstOrDefault() == work.Id);
}
