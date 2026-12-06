using System.Collections.Immutable;
using SwarmCore.Abstractions.Security;

namespace SwarmCore.Agent.Runtime;

/// <summary>Size and one-based source lines of the retained text, before wire formatting. Null identity is withheld.</summary>
public sealed record ContextSourceView(string Kind, string? Key, string? Label, string Decision, int Characters,
    int? StartLine = null, int? EndLine = null)
{
    public int? StartColumn { get; init; }
    public int? EndColumn { get; init; }
}

public sealed record ContextDraftView(Guid Id, string TaskId, long Version, IReadOnlyList<ContextSourceView> Sources);
public sealed record ContextPreflightView(string? Provider, string? Model, int EstimatedTokens, int? WindowTokens, string Decision);
public sealed record ContextReductionView(string Operation, int? CharactersRemoved, int? MessageLimit);
public sealed record ContextCompactionView(string Reason, int BeforeCharacters, int AfterCharacters, int Messages)
{
    public bool Applied { get; init; }
}

public sealed record ContextAttemptView(Guid Id, string TaskId, long Turn, int Attempt, string Lane, bool Native,
    IReadOnlyList<ContextSourceView> Sources, IReadOnlyList<ContextPreflightView> Preflights, IReadOnlyList<ContextCompactionView> Compactions)
{
    public IReadOnlyList<ContextReductionView> Reductions { get; init; } = ImmutableArray<ContextReductionView>.Empty;
    public string State { get; init; } = "Preparing";
}

/// <summary>Transient observations scoped to one engine call chain. Each publication freezes every collection.</summary>
public sealed class ContextAttemptObservation(string taskId, long turn, Action<ContextAttemptView> publish)
{
    private ContextAttemptView? _current;
    private ImmutableArray<ContextSourceView> _initialSources;

    public void Begin(int attempt, string lane, bool native, IReadOnlyList<ContextSourceView> supplied)
    {
        _initialSources = supplied.Take(32).ToImmutableArray();
        _current = new(Guid.NewGuid(), taskId, turn, attempt, SafeIdentifier(lane) ?? "Unknown route", native,
            _initialSources, ImmutableArray<ContextPreflightView>.Empty, ImmutableArray<ContextCompactionView>.Empty);
        publish(_current);
    }

    public void Switch(int attempt, string lane)
    {
        if (_current is not { } previous) return;
        _current = previous with { Id = Guid.NewGuid(), Attempt = attempt, Lane = SafeIdentifier(lane) ?? "Unknown route", State = "Preparing",
            Reductions = ImmutableArray<ContextReductionView>.Empty,
            Preflights = ImmutableArray<ContextPreflightView>.Empty, Compactions = ImmutableArray<ContextCompactionView>.Empty };
        publish(_current);
    }

    public void SystemSources(IReadOnlyList<ContextSourceView> sources)
    {
        if (_current is not { } previous) return;
        _current = previous with { Sources = sources.Take(128).Concat(_initialSources).ToImmutableArray() };
        publish(_current);
    }

    public void Preflight(ContextPreflightView item)
    {
        if (_current is not { } previous) return;
        item = item with { Provider = SafeIdentifier(item.Provider), Model = SafeIdentifier(item.Model) };
        _current = previous with { State = "Preflight checked", Preflights = previous.Preflights.TakeLast(15).Append(item).ToImmutableArray() };
        publish(_current);
    }

    public void Reduced(ContextReductionView reduction)
    {
        if (_current is not { } previous) return;
        _current = previous with { Reductions = previous.Reductions.TakeLast(15).Append(reduction).ToImmutableArray() };
        publish(_current);
    }

    public void Compacted(WorkingContextCompactionCompleted item)
    {
        if (_current is not { } previous) return;
        var result = new ContextCompactionView(item.Reason.ToString(), item.OriginalCharacters, item.CompactedCharacters,
            item.CompactedMessageCount) { Applied = item.Applied };
        _current = previous with { Compactions = previous.Compactions.TakeLast(15).Append(result).ToImmutableArray() };
        publish(_current);
    }

    public static string? SafeIdentifier(string? value)
        => value is { Length: > 0 and <= 256 } && !value.Any(char.IsControl)
            && !value.Contains("://", StringComparison.Ordinal) && !value.Contains('\\') && !value.StartsWith('/')
            && CredentialPatterns.Scrub(value, "[redacted]") == value ? value : null;
}

/// <summary>
/// Thread-safe, bounded per-conversation store of recent <see cref="ContextAttemptView"/> snapshots
/// published by <see cref="Routing.MultiLaneAgentTurnRunner"/> and coding turns.
/// </summary>
public sealed class ConversationContextObservationStore
{
    private const int MaxAttemptsPerConversation = 16;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<ContextAttemptView>> _byConversation =
        new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public event Action<string>? Changed;

    public void Publish(string conversationId, ContextAttemptView attempt)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        lock (_gate)
        {
            var list = _byConversation.GetOrAdd(conversationId, _ => new List<ContextAttemptView>());
            var existingIdx = list.FindIndex(a => a.Id == attempt.Id);
            if (existingIdx >= 0)
                list[existingIdx] = attempt;
            else
            {
                list.Insert(0, attempt);
                if (list.Count > MaxAttemptsPerConversation)
                    list.RemoveRange(MaxAttemptsPerConversation, list.Count - MaxAttemptsPerConversation);
            }
        }
        Changed?.Invoke(conversationId);
    }

    public IReadOnlyList<ContextAttemptView> Get(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return [];
        lock (_gate)
        {
            return _byConversation.TryGetValue(conversationId, out var list)
                ? list.ToArray()
                : [];
        }
    }
}
