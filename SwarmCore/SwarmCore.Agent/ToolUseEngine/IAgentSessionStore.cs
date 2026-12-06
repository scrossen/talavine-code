using System.Collections.Concurrent;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.Agent.ToolUseEngine;

/// <summary>
/// Persists the tool-use transcript across turns. The chat service hydrates
/// a session from the store at the start of each turn and appends any new
/// messages produced during the turn.
/// </summary>
public interface IAgentSessionStore
{
    /// <summary>
    /// Load the ordered message list for a conversation. Returns an empty
    /// list when no transcript exists yet.
    /// </summary>
    Task<List<ChatMessage>> LoadAsync(string conversationId, CancellationToken ct = default);

    /// <summary>
    /// Append one message to the transcript.
    /// </summary>
    Task AppendAsync(string conversationId, ChatMessage message, CancellationToken ct = default);

    /// <summary>
    /// Convenience: append multiple messages atomically (a single turn's
    /// worth of messages).
    /// </summary>
    Task AppendRangeAsync(string conversationId, IReadOnlyList<ChatMessage> messages, CancellationToken ct = default);
}

/// <summary>
/// Process-local transcript store. Safe for single-process use. Host
/// applications that need durability can provide their own store.
/// </summary>
public sealed class InMemoryAgentSessionStore : IAgentSessionStore, SwarmCore.Agent.Runtime.IAgentTranscriptRewriter
{
    private readonly ConcurrentDictionary<string, List<ChatMessage>> _byConversation = new();

    public Task<List<ChatMessage>> LoadAsync(string conversationId, CancellationToken ct = default)
    {
        var list = _byConversation.GetOrAdd(conversationId, _ => new List<ChatMessage>());
        lock (list)
        {
            return Task.FromResult(new List<ChatMessage>(list));
        }
    }

    public Task AppendAsync(string conversationId, ChatMessage message, CancellationToken ct = default)
    {
        var list = _byConversation.GetOrAdd(conversationId, _ => new List<ChatMessage>());
        lock (list) { list.Add(message); }
        return Task.CompletedTask;
    }

    public Task AppendRangeAsync(string conversationId, IReadOnlyList<ChatMessage> messages, CancellationToken ct = default)
    {
        var list = _byConversation.GetOrAdd(conversationId, _ => new List<ChatMessage>());
        lock (list) { list.AddRange(messages); }
        return Task.CompletedTask;
    }

    public Task<bool> ReplaceLastAssistantTextAsync(
        string conversationId,
        string matchText,
        string replacementText,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(matchText)) return Task.FromResult(false);
        if (!_byConversation.TryGetValue(conversationId, out var list)) return Task.FromResult(false);
        lock (list)
        {
            for (var i = list.Count - 1; i >= 0; i--)
            {
                var msg = list[i];
                if (msg.Role != ChatRole.Assistant) continue;
                var text = string.Concat(msg.Parts.OfType<TextPart>().Select(p => p.Text));
                if (!text.Contains(matchText, StringComparison.Ordinal)) continue;
                var nonText = msg.Parts.Where(p => p is not TextPart).ToList();
                nonText.Add(new TextPart(replacementText));
                list[i] = new ChatMessage(ChatRole.Assistant, nonText);
                return Task.FromResult(true);
            }
        }
        return Task.FromResult(false);
    }
}
