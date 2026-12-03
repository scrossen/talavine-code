using SwarmCore.Abstractions.Context;

namespace SwarmCore.Knowledge;

/// <summary>
/// Source-neutral, deterministic <see cref="IContextPackRepairService"/> that applies
/// <see cref="ContextPackAuditResult"/> item removal and demotion suggestions and prunes
/// unreferenced sources without requiring an LLM call.
///
/// The owning <see cref="ContextPackEngine"/> always re-runs the auditor after repair, so
/// packs that remain uncertified (for example when every item is flagged or a non-repairable
/// critical issue is present) still fail closed.
/// </summary>
public sealed class DeterministicContextPackRepairService : IContextPackRepairService
{
    public Task<ContextPack> RepairAsync(
        ContextPackRequest request,
        ContextPack pack,
        ContextPackAuditResult audit,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(audit);

        if (pack.Items.Count == 0 || audit.Issues.Count == 0)
        {
            return Task.FromResult(pack);
        }

        var plan = BuildPlanFromAudit(audit);
        return Task.FromResult(ApplyPlan(pack, plan));
    }

    public static ContextPackRepairPlan BuildPlanFromAudit(ContextPackAuditResult audit)
    {
        ArgumentNullException.ThrowIfNull(audit);

        return new ContextPackRepairPlan
        {
            RemoveItemIds = audit.Issues
                .Where(static issue => string.Equals(issue.SuggestedAction, "remove-item", StringComparison.OrdinalIgnoreCase))
                .Select(static issue => issue.ItemId)
                .Where(static id => !string.IsNullOrWhiteSpace(id))
                .Select(static id => id!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            DemoteItemIds = audit.Issues
                .Where(static issue => string.Equals(issue.SuggestedAction, "demote-item", StringComparison.OrdinalIgnoreCase))
                .Select(static issue => issue.ItemId)
                .Where(static id => !string.IsNullOrWhiteSpace(id))
                .Select(static id => id!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
    }

    public static ContextPack ApplyPlan(ContextPack pack, ContextPackRepairPlan? plan)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (plan is null || pack.Items.Count == 0)
        {
            return pack;
        }

        var validIds = pack.Items
            .Select(static item => item.Id)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var removeIds = CleanIds(plan.RemoveItemIds, validIds);
        var demoteIds = CleanIds(plan.DemoteItemIds, validIds);
        var prioritizeIds = CleanIds(plan.PrioritizeItemIds, validIds);

        if (removeIds.Count == 0 && demoteIds.Count == 0 && prioritizeIds.Count == 0)
        {
            return pack;
        }

        // Never silently empty an entire pack via removal (including when duplicate item IDs
        // all share a flagged ID): if no item would survive, leave items in place so the
        // mandatory post-repair audit still fails closed.
        var hasSurvivingItem = pack.Items.Any(item => !removeIds.Contains(item.Id));
        var removable = hasSurvivingItem
            ? removeIds
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (removable.Count == 0 && demoteIds.Count == 0 && prioritizeIds.Count == 0)
        {
            return pack;
        }

        var items = pack.Items
            .Where(item => !removable.Contains(item.Id))
            .Select(item =>
            {
                if (demoteIds.Contains(item.Id))
                {
                    return item with
                    {
                        Relevance = Math.Clamp(item.Relevance * 0.58, 0.01, 1.0),
                        Tags = AppendTag(item.Tags, "audit-demoted")
                    };
                }

                if (prioritizeIds.Contains(item.Id))
                {
                    return item with
                    {
                        Relevance = Math.Clamp(Math.Max(item.Relevance, 0.9), 0.01, 1.0),
                        Tags = AppendTag(item.Tags, "audit-prioritized")
                    };
                }

                return item;
            })
            .OrderByDescending(item => prioritizeIds.Contains(item.Id))
            .ThenByDescending(static item => item.Relevance)
            .ThenByDescending(static item => item.Confidence)
            .ThenByDescending(static item => item.IsActionable)
            .ThenByDescending(static item => item.ObservedAt)
            .ThenBy(static item => item.Id, StringComparer.Ordinal)
            .ToArray();

        // Match ContextPackAuditor's case-insensitive source provenance matching so
        // valid sources differing only in ID casing are never pruned.
        var sourceById = pack.Sources
            .Where(static source => !string.IsNullOrWhiteSpace(source.Id))
            .GroupBy(static source => source.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        var sources = items
            .SelectMany(static item => item.SourceIds)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(sourceById.ContainsKey)
            .Select(id => sourceById[id])
            .ToArray();

        return pack with
        {
            Items = items,
            Sources = sources,
            EstimatedTokens = ContextPackTrimmer.EstimateTokens(items.Sum(static item => item.Text.Length))
        };
    }

    private static HashSet<string> CleanIds(IEnumerable<string>? candidateIds, HashSet<string> validIds)
    {
        if (candidateIds is null)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return candidateIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id.Trim())
            .Where(validIds.Contains)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> AppendTag(IReadOnlyList<string> tags, string tag)
        => tags.Any(existing => existing.Equals(tag, StringComparison.OrdinalIgnoreCase))
            ? tags
            : tags.Concat([tag]).ToArray();
}
