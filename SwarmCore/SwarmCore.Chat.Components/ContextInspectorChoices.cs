namespace SwarmCore.Chat.Components;

/// <summary>Unsaved source choices share the app's existing composer-draft lifetime.</summary>
public sealed class ContextInspectorChoices<TDraftKey>(Func<TDraftKey, bool> isCurrent) where TDraftKey : notnull
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _choices = new(StringComparer.Ordinal);
    private readonly HashSet<string> _submissions = new(StringComparer.Ordinal);

    public ContextInspectorSelection? Read(string taskId)
    {
        lock (_gate) return ReadEntry(taskId)?.Selection;
    }

    public bool IsSubmitting(string taskId)
    {
        lock (_gate) return _submissions.Contains(taskId);
    }

    public void Change(string taskId, TDraftKey? key, ContextInspectorSelection? expected, ContextInspectorSelection? selection)
    {
        lock (_gate)
        {
            if (_submissions.Contains(taskId) || !ReferenceEquals(ReadEntry(taskId)?.Selection, expected)) return;
            if (selection is null) { _choices.Remove(taskId); return; }
            if (key is null || !isCurrent(key)) return;
            foreach (var expired in _choices.Where(pair => !isCurrent(pair.Value.Key)).Select(pair => pair.Key).ToArray())
                _choices.Remove(expired);
            _choices[taskId] = new(key, selection);
        }
    }

    public bool TryBeginSubmission(string taskId, ContextInspectorSelection expected)
    {
        lock (_gate)
            return ReferenceEquals(ReadEntry(taskId)?.Selection, expected) && _submissions.Add(taskId);
    }

    public void FinishSubmission(string taskId, ContextInspectorSelection expected, bool accepted)
    {
        lock (_gate)
        {
            _submissions.Remove(taskId);
            if (ReadEntry(taskId) is not { } entry || !ReferenceEquals(entry.Selection, expected)) return;
            if (accepted) _choices.Remove(taskId);
            else _choices[taskId] = entry with { Selection = expected with { RequiresReview = true } };
        }
    }

    private Entry? ReadEntry(string taskId)
    {
        if (!_choices.TryGetValue(taskId, out var entry)) return null;
        if (isCurrent(entry.Key)) return entry;
        _choices.Remove(taskId);
        return null;
    }

    private sealed record Entry(TDraftKey Key, ContextInspectorSelection Selection);
}
