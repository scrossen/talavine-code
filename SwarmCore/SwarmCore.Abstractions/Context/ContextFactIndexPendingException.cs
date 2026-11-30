namespace SwarmCore.Abstractions.Context;

/// <summary>The source fact committed, but semantic indexing is still pending. Consumers must verify local readback.</summary>
public sealed class ContextFactIndexPendingException(Guid factId, Exception cause)
    : InvalidOperationException("The fact was saved locally; its search index update is pending.", cause)
{
    public Guid FactId { get; } = factId;
}
