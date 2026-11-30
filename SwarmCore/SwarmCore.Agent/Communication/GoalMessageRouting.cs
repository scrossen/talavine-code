namespace SwarmCore.Agent.Communication;

public sealed record GoalMention(GoalContact? Contact, string Text, string? Error = null)
{
    public bool MayBeFileReference { get; init; }
}

/// <summary>Resolve trusted contact IDs before the provider-prefix parser can change selection.</summary>
public static class GoalMessageRouting
{
    public static GoalMention Resolve(string text, IReadOnlyList<GoalContact> contacts, IEnumerable<string> lanes, bool hasAttachments = false)
    {
        if (!text.StartsWith('@')) return new(null, text);
        string name, rest;
        var explicitGoal = text.StartsWith("@goal:", StringComparison.OrdinalIgnoreCase);
        var value = text[(explicitGoal ? 6 : 1)..];
        var quoted = value.StartsWith('"');
        if (quoted)
        {
            var close = value.IndexOf('"', 1);
            if (close < 0) return new(null, text, "Close the quoted goal name before sending.");
            name = value[1..close];
            rest = value[(close + 1)..].Trim();
        }
        else
        {
            var split = value.IndexOfAny([' ', '\t', '\n', '\r']);
            name = split < 0 ? value : value[..split];
            rest = split < 0 ? "" : value[(split + 1)..].Trim();
        }
        var matches = contacts.Where(c => string.Equals(c.Handle, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)).DistinctBy(c => c.GoalId).ToArray();
        var lane = !explicitGoal && lanes.Any(l => string.Equals(l, name, StringComparison.OrdinalIgnoreCase));
        if (matches.Length > 1 || matches.Length > 0 && lane)
            return new(null, text, "That name has more than one recipient. Choose the goal in Agent inbox, or use @goal:handle to distinguish it from a provider.");
        if (matches.Length == 1)
            return matches[0].IsClosed
                ? new(null, text, "This goal is closed. Its history remains in Agent inbox. Start another goal to continue; your draft was kept.")
                : rest.Length == 0 && !hasAttachments ? new(null, text, "Add a message after the goal name.") : new(matches[0], rest.Length == 0 ? GoalMessaging.AttachmentOnlyText : rest);
        if (lane) return new(null, text);
        return new(null, text, "No goal or provider matches that name. Choose a recipient in Agent inbox or use /lanes.")
        {
            MayBeFileReference = name.Length > 0 && !explicitGoal && !quoted
        };
    }
}
