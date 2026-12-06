namespace SwarmCore.Agent.Runtime;

/// <summary>
/// Optional host seam: rewrites the provider transcript so the next lane does not read a
/// previous lane's refusal verbatim. File and EF session stores implement this; without it
/// the multi-lane runner leaves the transcript unchanged.
/// </summary>
public interface IAgentTranscriptRewriter
{
    /// <summary>
    /// Replaces the text of the most recent assistant message whose text equals (or contains)
    /// <paramref name="matchText"/> with <paramref name="replacementText"/>. Tool receipts are kept.
    /// Returns false when no such message exists.
    /// </summary>
    Task<bool> ReplaceLastAssistantTextAsync(
        string conversationId,
        string matchText,
        string replacementText,
        CancellationToken ct = default);
}
