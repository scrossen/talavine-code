namespace SwarmCore.Chat.Components;

/// <summary>In-memory reviewer picks are scoped to the task that edited them.</summary>
public sealed class ReviewReviewerDrafts
{
    private const int MaxTaskDrafts = 32;
    private readonly object _gate = new();
    private readonly Dictionary<string, ReviewReviewerChoices> _drafts = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _recent = new();

    public ReviewReviewerChoices Read(string taskId)
    {
        lock (_gate) return _drafts.GetValueOrDefault(taskId) ?? new();
    }

    public void Change(string taskId, ReviewReviewerChoices expected, ReviewReviewerChoices choices)
    {
        lock (_gate)
        {
            if ((_drafts.GetValueOrDefault(taskId) ?? new()) != expected) return;
            _drafts[taskId] = choices;
            _recent.Remove(taskId);
            _recent.AddLast(taskId);
            if (_recent.Count <= MaxTaskDrafts) return;
            _drafts.Remove(_recent.First!.Value);
            _recent.RemoveFirst();
        }
    }

    public void Remove(string taskId)
    {
        lock (_gate)
        {
            _drafts.Remove(taskId);
            _recent.Remove(taskId);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _drafts.Clear();
            _recent.Clear();
        }
    }
}
