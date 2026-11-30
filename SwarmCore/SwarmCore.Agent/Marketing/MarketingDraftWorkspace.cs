namespace SwarmCore.Agent.Marketing;

public sealed record MarketingDraftWorkspace(int Revision, MarketingGoalBinding Binding,
    MarketingCalendarItem[] Items, MarketingDraftingReceipt? Receipt = null);

/// <summary>One checked draft revision. Editing clears review; clearing keeps the revision fence.</summary>
public static class MarketingDraftWorkspacePolicy
{
    public static MarketingDraftWorkspace Save(MarketingDraftWorkspace? current, int expectedRevision,
        MarketingGoalBinding binding, MarketingCalendarItem[] items, MarketingCrmContext context,
        Guid? reviewId = null, MarketingDraftingReceipt? generated = null)
    {
        if ((current?.Revision ?? 0) != expectedRevision) throw new InvalidOperationException("Drafts changed. Reload before saving.");
        MarketingCoordinationPolicy.RequireScope(binding, context);
        if (current is not null && (current.Binding.TenantId != binding.TenantId || current.Binding.ActorId != binding.ActorId))
            throw new UnauthorizedAccessException("These drafts belong to another workspace or person.");
        if (items.Length > 30 || items.Select(x => x.Id).Distinct().Count() != items.Length)
            throw new ArgumentException("Keep up to 30 separate drafts.");
        var saved = new List<MarketingCalendarItem>();
        foreach (var item in items)
        {
            MarketingCoordinationPolicy.ValidateItem(item, binding, context.Sources.Select(x => x.Id).ToArray());
            var old = current?.Items.SingleOrDefault(x => x.Id == item.Id);
            var unchanged = old is not null && old.ContextHash == item.ContextHash && old.Title == item.Title
                && old.Body == item.Body && old.Channel == item.Channel && old.PlannedDate == item.PlannedDate
                && old.SourceIds.SequenceEqual(item.SourceIds);
            if (reviewId == item.Id && !unchanged) throw new InvalidOperationException("Save your edits before reviewing this draft.");
            saved.Add(item with { SourceIds = item.SourceIds.ToArray(), Reviewed = unchanged && (old!.Reviewed || reviewId == item.Id),
                OwnerEdited = generated is null && (!unchanged || old!.OwnerEdited) });
        }
        if (reviewId is not null && !saved.Any(x => x.Id == reviewId)) throw new ArgumentException("Choose a saved draft to review.");
        return new(expectedRevision + 1, binding, saved.ToArray(), generated ?? (current?.Receipt?.ContextHash == binding.ContextHash ? current.Receipt : null));
    }
}
