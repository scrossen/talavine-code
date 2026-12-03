using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Context;

namespace SwarmCore.Knowledge;

/// <summary>
/// Shared, source-neutral <see cref="IContextPackAuditService"/> implementation.
/// Audits provenance integrity, high-stakes grounding, intent coverage, off-topic
/// noise, quoted-thread aggregates, and budget saturation for any host using
/// <see cref="ContextPackEngine"/>.
/// </summary>
public sealed class ContextPackAuditor : IContextPackAuditService
{
    private readonly IContextTermSuppressionPolicy? _termSuppressionPolicy;

    public ContextPackAuditor(IContextTermSuppressionPolicy? termSuppressionPolicy = null)
    {
        _termSuppressionPolicy = termSuppressionPolicy;
    }

    private static readonly Regex WordRegex = new(@"\b[a-z0-9][a-z0-9.'-]{2,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex MoneyRegex = new(@"\$\s?\d[\d,]*(?:\.\d{2})?", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex RateRegex = new(@"\b(?:apr|rate|interest|financ(?:e|ing)|\d+(?:\.\d+)?\s*(?:%|percent))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DateRegex = new(@"\b(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\s+\d{1,2}\b|\b20\d{2}-\d{2}-\d{2}\b|\b\d{1,2}/\d{1,2}/\d{2,4}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DeadlineRegex = new(@"\b(?:by|before|due|deadline|expires?|ends?|good through|respond by|send by|upload by|provide by)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex EvidenceDetailRegex = new(@"\b(?:receipt|invoice|paid|charged|charge|refund|deposit|total|balance|payment|order|confirmation|account|case|ticket|claim|contract|quote|offer|deal|terms?|deadline|expires?|apr|rate|financing)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly string[] HighStakesTerms =
    [
        "attorney", "authorization", "bank", "billing", "card", "charge", "chargeback",
        "claim", "contract", "court", "diagnosis", "dispute",
        "expense", "financial", "government", "health", "insurance", "invoice", "irs", "lawyer",
        "legal", "medical", "payment", "prescription", "receipt", "refund", "tax"
    ];

    private static readonly string[] ReceiptIntentTerms =
    [
        "expense", "expenses", "itemize", "reimburse", "reimbursement", "receipt", "receipts", "invoice", "invoices"
    ];

    private static readonly string[] ComparisonIntentTerms =
    [
        "compare", "comparison", "deal", "deals", "offer", "offers", "quote", "quotes"
    ];

    private static readonly string[] DisputeIntentTerms =
    [
        "billing", "charge", "charges", "chargeback", "closure", "dispute", "disputed", "evidence", "refund", "refunds"
    ];

    public ContextPackAuditResult Audit(ContextPackRequest request, ContextPack pack)
        => Audit(request, pack, termFrequencies: null);

    public ContextPackAuditResult Audit(
        ContextPackRequest request,
        ContextPack pack,
        ContextTermFrequencies? termFrequencies)
    {
        var issues = new List<ContextPackAuditIssue>();
        Func<string, bool>? isSuppressedTerm = _termSuppressionPolicy is { } policy
            ? policy.IsSuppressedTerm
            : null;
        var sourceGroups = pack.Sources
            .GroupBy(static source => source.Id ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var sourceById = sourceGroups
            .Where(static group => !string.IsNullOrWhiteSpace(group.Key))
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        var referencedSourceIds = pack.Items
            .SelectMany(i => i.SourceIds)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var group in pack.Items
                     .Where(static item => !string.IsNullOrWhiteSpace(item.Id))
                     .GroupBy(static item => item.Id, StringComparer.OrdinalIgnoreCase)
                     .Where(static group => group.Count() > 1))
        {
            issues.Add(new ContextPackAuditIssue
            {
                Code = "duplicate-item-id",
                Severity = ContextPackAuditSeverity.Critical,
                Message = "The context pack contains duplicate item ids.",
                ItemId = group.Key
            });
        }

        foreach (var group in sourceGroups.Where(static group => group.Count() > 1))
        {
            issues.Add(new ContextPackAuditIssue
            {
                Code = "duplicate-source-id",
                Severity = ContextPackAuditSeverity.Critical,
                Message = "The context pack contains duplicate source ids.",
                SourceId = group.Key
            });
        }

        if (sourceGroups.Any(static group => string.IsNullOrWhiteSpace(group.Key)))
        {
            issues.Add(new ContextPackAuditIssue
            {
                Code = "source-missing-id",
                Severity = ContextPackAuditSeverity.Critical,
                Message = "A context source has no id."
            });
        }

        if (pack.Items.Count == 0)
        {
            issues.Add(new ContextPackAuditIssue
            {
                Code = "empty-context-pack",
                Severity = ContextPackAuditSeverity.Critical,
                Message = "The context pack has no items."
            });
        }

        foreach (var item in pack.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "item-missing-id",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "A context item has no id."
                });
            }

            var sourceIds = item.SourceIds
                .Where(static id => !string.IsNullOrWhiteSpace(id))
                .ToArray();
            if (sourceIds.Length == 0)
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "item-without-source",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "A context item has no source provenance.",
                    ItemId = item.Id,
                    SuggestedAction = "remove-item"
                });
            }

            foreach (var duplicateSource in sourceIds
                         .GroupBy(static id => id, StringComparer.OrdinalIgnoreCase)
                         .Where(static group => group.Count() > 1))
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "duplicate-item-source",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "A context item references the same source more than once.",
                    ItemId = item.Id,
                    SourceId = duplicateSource.Key
                });
            }

            if (item.SourceIds.Any(static id => string.IsNullOrWhiteSpace(id)))
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "invalid-item-source",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "A context item contains an empty source reference.",
                    ItemId = item.Id
                });
            }

            foreach (var sourceId in sourceIds)
            {
                if (!sourceById.ContainsKey(sourceId))
                {
                    issues.Add(new ContextPackAuditIssue
                    {
                        Code = "missing-source",
                        Severity = ContextPackAuditSeverity.Critical,
                        Message = "A context item references a source that is not present in the pack.",
                        ItemId = item.Id,
                        SourceId = sourceId
                    });
                }
            }
        }

        foreach (var source in pack.Sources)
        {
            if (!referencedSourceIds.Contains(source.Id))
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "unused-source",
                    Severity = ContextPackAuditSeverity.Info,
                    Message = "A context source is not referenced by any item.",
                    SourceId = source.Id
                });
            }
        }

        var query = ContextQueryAnalyzer.StripSyntheticAnnotations(request.Query);
        var queryTerms = BuildQueryTerms(query);
        var topicTerms = ContextQueryAnalyzer.BuildQueryTopicTerms(query, isSuppressedTerm);
        var anchors = ContextQueryAnalyzer.ExtractStrictAnchors(query, isSuppressedTerm);
        var highStakes = LooksHighStakes(query);
        var directMessageItems = pack.Items
            .Where(item => IsDirectMessageEvidence(item, sourceById))
            .ToArray();
        var messageBackedItems = pack.Items
            .Where(item => item.SourceIds.Any(id => sourceById.TryGetValue(id, out var source)
                                                    && source.Kind.Equals("message", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        var evidenceText = BuildCombinedEvidenceText(pack, sourceById);

        // Only require message-backed evidence when the host actually ran a message retrieval
        // lane (or when a direct unit test supplied collections without lane attempts). Non-email
        // hosts such as CRM or Talavine Code have no "messages" lane and ground billing/invoice/
        // dispute questions on their own authoritative records instead.
        var hasMessageRetrievalLane = pack.Coverage.Attempts.Count == 0
            || pack.Coverage.Attempts.Any(static attempt =>
                attempt.Lane.Equals("messages", StringComparison.OrdinalIgnoreCase)
                || attempt.Lane.Equals("message-evidence", StringComparison.OrdinalIgnoreCase));
        var requiresMessageEvidence = (ContainsAny(query, ReceiptIntentTerms) || ContainsAny(query, DisputeIntentTerms))
            && pack.Coverage.Collections.Count > 0
            && hasMessageRetrievalLane;
        AuditSourceGrounding(request, highStakes, requiresMessageEvidence, messageBackedItems, pack, issues);
        AuditIntentCoverage(query, directMessageItems, evidenceText, issues);
        var discriminativeGateEnabled = !(request.Hints.TryGetValue("context.discriminative-topic-gate", out var gateHint)
            && gateHint.Equals("off", StringComparison.OrdinalIgnoreCase));
        AuditQueryAnchorAndOffTopicGrounding(
            query,
            queryTerms,
            topicTerms,
            anchors,
            termFrequencies,
            isSuppressedTerm,
            sourceById,
            pack,
            directMessageItems,
            highStakes,
            discriminativeGateEnabled,
            issues);
        AuditThreadAggregates(directMessageItems, issues);
        AuditBudget(request, pack, issues);

        var score = ComputeScore(issues);
        var passed = score >= 0.82 && issues.All(i => i.Severity != ContextPackAuditSeverity.Critical);
        var repairable = issues.Any(IsRepairableIssue);
        var shouldAttemptRepair = pack.Items.Count > 0
                                  && (repairable
                                      || issues.Any(i => i.Severity >= ContextPackAuditSeverity.Major)
                                      || score < 0.74);

        return new ContextPackAuditResult
        {
            Score = Math.Round(score, 3),
            Passed = passed,
            ShouldAttemptRepair = shouldAttemptRepair,
            Issues = issues,
            Signals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["highStakes"] = highStakes.ToString(),
                ["itemCount"] = pack.Items.Count.ToString(),
                ["sourceCount"] = pack.Sources.Count.ToString(),
                ["directMessageEvidenceCount"] = directMessageItems.Length.ToString(),
                ["queryTerms"] = string.Join(",", queryTerms.Take(12))
            }
        };
    }

    private static void AuditSourceGrounding(
        ContextPackRequest request,
        bool highStakes,
        bool requiresMessageEvidence,
        IReadOnlyList<ContextItem> messageBackedItems,
        ContextPack pack,
        List<ContextPackAuditIssue> issues)
    {
        if (!highStakes && !requiresMessageEvidence) return;

        if (messageBackedItems.Count == 0)
        {
            if (!requiresMessageEvidence) return;

            issues.Add(new ContextPackAuditIssue
            {
                Code = "missing-direct-message-evidence",
                Severity = ContextPackAuditSeverity.Major,
                Message = "High-stakes context has no message-backed evidence items; source-level details may be missing.",
                SuggestedAction = "prioritize-message-evidence"
            });
            return;
        }

        if (pack.Items.Count > 2 && messageBackedItems.Count == 1 && LooksMultiSourceQuestion(request.Query))
        {
            issues.Add(new ContextPackAuditIssue
            {
                Code = "low-direct-message-evidence",
                Severity = ContextPackAuditSeverity.Warning,
                Message = "The question likely needs multiple source messages, but only one message-backed evidence item survived the pack."
            });
        }
    }

    private static void AuditIntentCoverage(
        string query,
        IReadOnlyList<ContextItem> directMessageItems,
        string evidenceText,
        List<ContextPackAuditIssue> issues)
    {
        var requiresAmounts = ContainsAny(query, ReceiptIntentTerms.Where(t => t is not ("invoice" or "invoices")))
            || Regex.IsMatch(query, @"\b(amount|amounts|cost|total|balance|how much|itemiz\w*)\b", RegexOptions.IgnoreCase);
        if (requiresAmounts && directMessageItems.Count > 0 && !MoneyRegex.IsMatch(evidenceText))
        {
            issues.Add(new ContextPackAuditIssue
            {
                Code = "receipt-intent-missing-money",
                Severity = ContextPackAuditSeverity.Major,
                Message = "A receipt/expense question has direct evidence, but the pack has no visible amounts."
            });
        }

        if (ContainsAny(query, ComparisonIntentTerms)
            && directMessageItems.Count > 0
            && CountItemsWithOfferSignals(directMessageItems) < Math.Min(2, directMessageItems.Count))
        {
            issues.Add(new ContextPackAuditIssue
            {
                Code = "comparison-intent-thin-options",
                Severity = ContextPackAuditSeverity.Warning,
                Message = "A comparison question has too little offer/quote/rate/amount evidence to rank options confidently."
            });
        }

        if (ContainsAny(query, DisputeIntentTerms)
            && directMessageItems.Count > 0
            && !(MoneyRegex.IsMatch(evidenceText) || DateRegex.IsMatch(evidenceText) || DeadlineRegex.IsMatch(evidenceText)))
        {
            issues.Add(new ContextPackAuditIssue
            {
                Code = "dispute-intent-thin-evidence",
                Severity = ContextPackAuditSeverity.Warning,
                Message = "A dispute/account question has message evidence, but lacks obvious dates, amounts, or deadline/status markers."
            });
        }
    }

    private static void AuditQueryAnchorAndOffTopicGrounding(
        string query,
        IReadOnlySet<string> queryTerms,
        IReadOnlySet<string> topicTerms,
        ContextQueryAnchors anchors,
        ContextTermFrequencies? termFrequencies,
        Func<string, bool>? isSuppressedTerm,
        IReadOnlyDictionary<string, ContextSource> sourceById,
        ContextPack pack,
        IReadOnlyList<ContextItem> directMessageItems,
        bool highStakes,
        bool enforceStrictGroundingGates,
        List<ContextPackAuditIssue> issues)
    {
        if (pack.Items.Count == 0) return;

        var flaggedOffTopicItemIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var itemTexts = new string[pack.Items.Count];
        for (var i = 0; i < pack.Items.Count; i++)
        {
            itemTexts[i] = BuildItemAndSourceText(pack.Items[i], sourceById);
        }

        // 1. Strict quoted-phrase and named-anchor grounding.
        if (enforceStrictGroundingGates && anchors.QuotedPhrases.Count > 0)
        {
            var matchedQuotedCount = 0;
            for (var i = 0; i < pack.Items.Count; i++)
            {
                if (ContextQueryAnalyzer.MatchesAnyQuotedPhrase(itemTexts[i], anchors.QuotedPhrases))
                {
                    matchedQuotedCount++;
                }
            }

            if (matchedQuotedCount == 0)
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "missing-quoted-anchor",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "None of the retrieved items match the query's quoted phrase/subject anchor."
                });
                foreach (var item in pack.Items)
                {
                    FlagOffTopic(item, ContextPackAuditSeverity.Critical,
                        "An item does not match the query's required quoted phrase/subject anchor.");
                }
                return;
            }

            if (anchors.HasQuotedOnlyAnchors)
            {
                for (var i = 0; i < pack.Items.Count; i++)
                {
                    var item = pack.Items[i];
                    if (ContextQueryAnalyzer.MatchesAnyQuotedPhrase(itemTexts[i], anchors.QuotedPhrases)
                        || HasTag(item, "thread-sibling")
                        || HasTag(item, "conversation-sibling"))
                    {
                        continue;
                    }

                    FlagOffTopic(item, ContextPackAuditSeverity.Major,
                        "An item does not match the query's quoted phrase/subject anchor.");
                }
            }
        }
        else if (enforceStrictGroundingGates && anchors.HasStrictNamedAnchors)
        {
            var matchedAnchorCount = 0;
            for (var i = 0; i < pack.Items.Count; i++)
            {
                if (ContextQueryAnalyzer.MatchesStrictAnchor(itemTexts[i], anchors, isSuppressedTerm)
                    || ContextQueryAnalyzer.MatchesAnyDistinctivePhrase(itemTexts[i], anchors.DistinctivePhrases))
                {
                    matchedAnchorCount++;
                }
            }

            if (matchedAnchorCount == 0)
            {
                issues.Add(new ContextPackAuditIssue
                {
                    Code = "ungrounded-query-anchor",
                    Severity = ContextPackAuditSeverity.Critical,
                    Message = "None of the retrieved items match any named entity or identifier anchor in the query."
                });
                foreach (var item in pack.Items)
                {
                    FlagOffTopic(item, ContextPackAuditSeverity.Critical,
                        "An item does not ground any named entity or identifier anchor in the query.");
                }
                return;
            }
        }

        // 2. Unanchored multi-term IDF / coherence grounding (catches general-knowledge
        //    or generic-word leaks that only hit high-frequency words like "point"/"level").
        //    Because corpus frequencies come from the Messages FTS5 index, apply this gate
        //    only to message-evidence items — never reject Notes/Docs/Facts/Matters/CRM
        //    using email-only vocabulary statistics.
        var groundingTerms = queryTerms.Count > 0 ? queryTerms : topicTerms;
        var evidenceTerms = ContextQueryAnalyzer.BuildEvidenceTermSet(query);
        if (enforceStrictGroundingGates && !anchors.HasStrictNamedAnchors && groundingTerms.Count >= 3 && directMessageItems.Count > 0)
        {
            var hasCorpusIdf = termFrequencies?.HasCorpus == true;
            if (hasCorpusIdf)
            {
                var groundedMessageCount = 0;
                for (var i = 0; i < pack.Items.Count; i++)
                {
                    var item = pack.Items[i];
                    if (!IsDirectMessageEvidence(item, sourceById)) continue;
                    var text = itemTexts[i];
                    var matchesPhrase = ContextQueryAnalyzer.MatchesAnyDistinctivePhrase(text, anchors.DistinctivePhrases);
                    var coverage = ContextQueryAnalyzer.ComputeIdfCoverage(text, groundingTerms, termFrequencies);
                    var matchesEvidenceDomain = evidenceTerms.Count > 0
                        && CountQueryOverlap(text, groundingTerms) >= 2
                        && ContextQueryAnalyzer.CountEvidenceTermOverlap(text, evidenceTerms) >= 2;
                    if (matchesPhrase || coverage.CoverageRatio >= 0.45 || matchesEvidenceDomain)
                    {
                        groundedMessageCount++;
                    }
                    else if (!HasTag(item, "thread-sibling") && !HasTag(item, "conversation-sibling"))
                    {
                        FlagOffTopic(item, ContextPackAuditSeverity.Major,
                            "An item matches only high-frequency words and fails IDF query grounding.");
                    }
                }

                if (groundedMessageCount == 0 && directMessageItems.Count == pack.Items.Count)
                {
                    issues.Add(new ContextPackAuditIssue
                    {
                        Code = "low-query-grounding",
                        Severity = ContextPackAuditSeverity.Critical,
                        Message = "No message-evidence item in the pack achieves sufficient corpus-IDF grounding for the query."
                    });
                }
            }
            else if (groundingTerms.Count >= 5)
            {
                var anyGrounded = false;
                for (var i = 0; i < pack.Items.Count; i++)
                {
                    var item = pack.Items[i];
                    if (!IsDirectMessageEvidence(item, sourceById)) continue;
                    var text = itemTexts[i];
                    var matchesEvidenceDomain = evidenceTerms.Count > 0
                        && CountQueryOverlap(text, groundingTerms) >= 2
                        && ContextQueryAnalyzer.CountEvidenceTermOverlap(text, evidenceTerms) >= 2;
                    if (ContextQueryAnalyzer.MatchesAnyDistinctivePhrase(text, anchors.DistinctivePhrases)
                        || ContextQueryAnalyzer.ComputeIdfCoverage(text, groundingTerms, null).CoverageRatio >= 0.50
                        || matchesEvidenceDomain)
                    {
                        anyGrounded = true;
                        break;
                    }
                }
                if (!anyGrounded)
                {
                    issues.Add(new ContextPackAuditIssue
                    {
                        Code = "low-query-grounding",
                        Severity = ContextPackAuditSeverity.Critical,
                        Message = "No message-evidence item matches a distinctive query phrase or at least half of the query's content terms."
                    });
                    foreach (var item in directMessageItems)
                    {
                        FlagOffTopic(item, ContextPackAuditSeverity.Major,
                            "A message-evidence item has weak term grounding for the multi-term query.");
                    }
                }
            }
        }

        // 3. Per-item lexical overlap audit:
        //    - Non-semantic keyword message-evidence with zero overlap is NEVER exempted
        //      by relevance or generic detail words (blocks off-topic mail leaks).
        //    - Semantic matches and non-message items (Facts, Notes, Docs, Matters, CRM)
        //      with strong relevance (>= 0.75) are NOT rejected solely for zero lexical
        //      overlap when the query has no unsatisfied literal anchor (preserves valid
        //      typo/synonym/semantic recall).
        if (queryTerms.Count == 0) return;

        var minimumOverlap = queryTerms.Count >= 4 ? 2 : 1;
        for (var i = 0; i < pack.Items.Count; i++)
        {
            var item = pack.Items[i];
            if (flaggedOffTopicItemIds.Contains(item.Id)) continue;

            var text = itemTexts[i];
            var overlap = CountQueryOverlap(text, queryTerms);
            var topicOverlap = topicTerms.Count > 0
                ? ContextQueryAnalyzer.CountSpecificTermOverlap(text, topicTerms)
                : overlap;
            var hasUsefulDetail = EvidenceDetailRegex.IsMatch(text)
                                  || MoneyRegex.IsMatch(text)
                                  || RateRegex.IsMatch(text)
                                  || DeadlineRegex.IsMatch(text);
            var hasTrustedSibling = HasTag(item, "thread-sibling")
                                    || HasTag(item, "conversation-sibling");
            var hasTrustedExpansion = hasTrustedSibling
                                      || (overlap > 0 && HasTag(item, "subject-supplement"));

            var isDirectMessageEvidence = IsMessageEvidenceKind(item);
            var isSemanticOrNonMessageStrongHit = item.Relevance >= 0.75
                && (!isDirectMessageEvidence || HasTag(item, "semantic"));
            var hasZeroOverlap = overlap == 0 && topicOverlap == 0;
            var isOffTopic = !hasTrustedExpansion
                && ((hasZeroOverlap && !isSemanticOrNonMessageStrongHit)
                    || (overlap < minimumOverlap
                        && (isDirectMessageEvidence
                            ? highStakes || (!hasUsefulDetail && item.Relevance < 0.7)
                            : highStakes || item.Relevance < 0.7)));
            if (isOffTopic)
            {
                var severity = highStakes
                    ? isDirectMessageEvidence
                        ? ContextPackAuditSeverity.Critical
                        : ContextPackAuditSeverity.Major
                    : hasZeroOverlap && isDirectMessageEvidence
                        ? ContextPackAuditSeverity.Major
                        : ContextPackAuditSeverity.Warning;
                var message = isDirectMessageEvidence && highStakes
                    ? "A message-evidence item appears unrelated to the high-stakes query."
                    : isDirectMessageEvidence
                    ? "A message-evidence item appears unrelated to the query and lacks useful detail signals."
                    : "A context item appears unrelated to the scoped query.";
                FlagOffTopic(item, severity, message);
            }
        }

        void FlagOffTopic(ContextItem item, ContextPackAuditSeverity severity, string message)
        {
            if (!flaggedOffTopicItemIds.Add(item.Id)) return;
            var isDirectMessageEvidence = IsMessageEvidenceKind(item);
            issues.Add(new ContextPackAuditIssue
            {
                Code = isDirectMessageEvidence ? "off-topic-message-evidence" : "off-topic-context-evidence",
                Severity = severity,
                Message = message,
                ItemId = item.Id,
                SuggestedAction = "remove-item"
            });
        }
    }

    private static void AuditThreadAggregates(
        IReadOnlyList<ContextItem> directMessageItems,
        List<ContextPackAuditIssue> issues)
    {
        var atomicEvidenceCount = directMessageItems.Count(i => !ContextQueryAnalyzer.LooksLikeQuotedThreadAggregate(i.Text));
        foreach (var item in directMessageItems.Where(i => ContextQueryAnalyzer.LooksLikeQuotedThreadAggregate(i.Text)))
        {
            issues.Add(new ContextPackAuditIssue
            {
                Code = "thread-aggregate-evidence",
                Severity = atomicEvidenceCount >= 2 ? ContextPackAuditSeverity.Info : ContextPackAuditSeverity.Warning,
                Message = "A quoted-thread aggregate survived in the pack; atomic source messages are usually safer evidence.",
                ItemId = item.Id,
                SuggestedAction = atomicEvidenceCount >= 2 ? "demote-item" : null
            });
        }
    }

    private static void AuditBudget(ContextPackRequest request, ContextPack pack, List<ContextPackAuditIssue> issues)
    {
        if (request.Policy.MaxTokens <= 0) return;

        if (pack.EstimatedTokens >= request.Policy.MaxTokens * 0.95
            && issues.Any(i => i.Severity >= ContextPackAuditSeverity.Warning))
        {
            issues.Add(new ContextPackAuditIssue
            {
                Code = "budget-saturated-with-issues",
                Severity = ContextPackAuditSeverity.Warning,
                Message = "The pack is near its token budget while audit issues are present; cleanup may improve answer quality."
            });
        }
    }

    private static bool IsDirectMessageEvidence(ContextItem item, IReadOnlyDictionary<string, ContextSource> sourceById)
        => IsMessageEvidenceKind(item)
           && item.SourceIds.Any(id => sourceById.TryGetValue(id, out var source)
                                       && source.Kind.Equals("message", StringComparison.OrdinalIgnoreCase));

    private static bool IsMessageEvidenceKind(ContextItem item)
        => item.Kind.Equals("message-evidence", StringComparison.OrdinalIgnoreCase);

    private static bool IsRepairableIssue(ContextPackAuditIssue issue)
        => issue.SuggestedAction is "remove-item" or "demote-item" or "prioritize-message-evidence";

    private static bool LooksHighStakes(string query)
        => ContainsAny(query, HighStakesTerms) || ContainsAny(query, ReceiptIntentTerms);

    private static bool LooksMultiSourceQuestion(string query)
        => ContainsAny(query, "all", "compare", "deals", "documents", "evidence", "history", "itemize", "offers", "receipts", "timeline");

    private static int CountItemsWithOfferSignals(IEnumerable<ContextItem> items)
        => items.Count(item => MoneyRegex.IsMatch(item.Text)
                               || RateRegex.IsMatch(item.Text)
                               || DeadlineRegex.IsMatch(item.Text)
                               || ContainsAny(item.Text, "offer", "quote", "deal", "terms", "financing", "discount"));

    private static string BuildCombinedEvidenceText(ContextPack pack, IReadOnlyDictionary<string, ContextSource> sourceById)
        => string.Join("\n", pack.Items.Select(i => BuildItemAndSourceText(i, sourceById)));

    private static string BuildItemAndSourceText(ContextItem item, IReadOnlyDictionary<string, ContextSource> sourceById)
    {
        var sourceText = string.Join(
            " ",
            item.SourceIds
                .Select(id => sourceById.TryGetValue(id, out var source)
                    ? $"{source.Title} {source.Excerpt}"
                    : string.Empty)
                .Where(static s => !string.IsNullOrWhiteSpace(s)));
        return $"{item.Text} {sourceText}";
    }

    private static IReadOnlySet<string> BuildQueryTerms(string query)
        => ContextQueryAnalyzer.BuildQueryGroundingTerms(query);

    private static int CountQueryOverlap(string text, IReadOnlySet<string> queryTerms)
    {
        if (queryTerms.Count == 0 || string.IsNullOrWhiteSpace(text)) return 0;

        return WordRegex.Matches(text)
            .Select(static m => NormalizeTerm(m.Value))
            .Where(queryTerms.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
    }

    private static string NormalizeTerm(string term)
        => ContextQueryAnalyzer.NormalizeGroundingTerm(term);

    private static bool HasTag(ContextItem item, string tag)
        => item.Tags.Any(t => t.Equals(tag, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsAny(string? text, params string[] terms)
        => ContainsAny(text, (IEnumerable<string>)terms);

    private static bool ContainsAny(string? text, IEnumerable<string> terms)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        var textTerms = WordRegex.Matches(text)
            .Select(static match => NormalizeTerm(match.Value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return terms.Select(NormalizeTerm).Any(textTerms.Contains);
    }

    private static double ComputeScore(IEnumerable<ContextPackAuditIssue> issues)
    {
        var score = 1.0;
        foreach (var issue in issues)
        {
            score -= issue.Severity switch
            {
                ContextPackAuditSeverity.Critical => 0.38,
                ContextPackAuditSeverity.Major => 0.20,
                ContextPackAuditSeverity.Warning => 0.075,
                _ => 0.015
            };
        }

        return Math.Clamp(score, 0, 1);
    }
}
