using SwarmCore.Agent.Runtime;

namespace SwarmCore.Chat.Components;

/// <summary>The host binds this reader to a single task and current checkout.</summary>
public interface IContextInspectorSource
{
    Task<ContextDraftView> ReadDraftAsync(string text, CancellationToken ct);
}

/// <summary>One draft's optional evidence choices, retained until the host admits the message.</summary>
public sealed record ContextInspectorSelection(IContextInspectorSource Source, string Text, ContextDraftView Draft,
    IReadOnlyList<string> ExcludedKeys, bool RequiresReview = false)
{
    public bool Matches(IContextInspectorSource? source, string text) =>
        ReferenceEquals(Source, source) && string.Equals(Text, text, StringComparison.Ordinal);
}
