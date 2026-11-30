using System.Text;
using System.Text.Json.Serialization;

namespace SwarmCore.Knowledge;

/// <summary>Untrusted drafting input. The host resolves every citation and conducts fresh reviews.
/// A model's readiness label is deliberately not part of this contract.</summary>
public sealed record FilingProposal(
    [property: JsonRequired] string Court,
    [property: JsonRequired] string CaseNumber,
    [property: JsonRequired] string Caption,
    [property: JsonRequired] string FilingType,
    [property: JsonRequired] string FilingParty,
    [property: JsonRequired] string Capacity,
    [property: JsonRequired] string Relief,
    [property: JsonRequired] IReadOnlyList<FilingParagraph> Paragraphs,
    [property: JsonRequired] IReadOnlyList<FilingCitation> Citations,
    [property: JsonRequired] IReadOnlyList<FilingRequirement> Requirements,
    [property: JsonRequired] IReadOnlyList<FilingArgument> Arguments,
    [property: JsonRequired] IReadOnlyList<FilingExhibit> Exhibits,
    FilingLayout? Layout = null,
    IReadOnlyList<string>? FilerContactLines = null,
    IReadOnlyList<FilingCollectionDecision>? CollectionDecisions = null);

/// <summary>Every unlinked attachment needs a reasoned exclusion or an exact-byte
/// duplicate reference. The host independently verifies these proposed decisions.</summary>
public sealed record FilingCollectionDecision(string Source, string Disposition, string Reason, string? DuplicateOf = null);

/// <summary>Layout selected from the applicable court requirements, not a jurisdiction guess.
/// Twips are 1/1440 inch; font sizes are half points; line spacing uses 240ths of a line.</summary>
public sealed record FilingLayout(string FontFamily, int FontHalfPoints, int PageWidthTwips,
    int PageHeightTwips, int TopMarginTwips, int BottomMarginTwips, int LeftMarginTwips,
    int RightMarginTwips, int LineSpacing, bool NumberLines = false,
    int CaptionLineSpacing = 240, int CourtSpaceBeforeTwips = 0, bool SplitCaption = false);

public sealed record FilingParagraph(string Id, string Heading, string Text, string Kind, IReadOnlyList<string> CitationIds);
public sealed record FilingCitation(string Id, string Kind, string Source, string Version, int Start, int End, string Quote, string Pinpoint);
public sealed record FilingRequirement(string Category, string Conclusion, string Explanation, IReadOnlyList<string> CitationIds);
public sealed record FilingArgument(string Id, string Proposition, string Elements, IReadOnlyList<string> SupportingCitationIds,
    IReadOnlyList<string> ContraryCitationIds, string ContraryAnalysis, string RequestedRelief);
public sealed record FilingExhibit(string Label, string SourceIdentity, string Description, string Authentication);

/// <summary>Actual host-resolved source, including the complete extracted text, not a model-supplied quotation.</summary>
public sealed record FilingOriginal(string Identity, string Version, string Text, string Link,
    DateTimeOffset RetrievedAt, bool IsAuthority);
public sealed record FilingIssue(string Subject, string Reason);
public sealed record FilingIndependentReview(
    [property: JsonRequired] IReadOnlyList<string> ReviewedIds,
    [property: JsonRequired] IReadOnlyList<FilingIssue> Issues);

/// <summary>Source-neutral deterministic checks, shared by every host and jurisdiction.
/// Semantic and procedural sufficiency require independent review of current originals.</summary>
public static class FilingPreparation
{
    public static readonly IReadOnlyList<string> RequiredCategories =
    ["court-and-jurisdiction", "case-and-posture", "filing-vehicle", "standing-and-capacity",
     "representation", "prior-orders-and-preclusion", "timing", "service", "format-and-length",
     "signature-and-verification", "privacy-and-redaction", "exhibits-and-authentication", "requested-relief",
     "immunities-and-prerequisites", "causation-and-damages", "related-proceedings-and-arbitration"];

    public static IReadOnlyList<FilingIssue> Validate(FilingProposal draft,
        IReadOnlyDictionary<string, FilingOriginal> originals, DateTimeOffset researchStarted)
    {
        var issues = new List<FilingIssue>();
        void Issue(string subject, string reason) => issues.Add(new(subject, reason));
        if (draft.Layout is not { } layout) Issue("layout", "Select the document layout from the applicable court requirements.");
        else if (string.IsNullOrWhiteSpace(layout.FontFamily) || layout.FontHalfPoints <= 0
            || layout.LineSpacing <= 0 || layout.CaptionLineSpacing <= 0 || layout.CourtSpaceBeforeTwips < 0
            || layout.TopMarginTwips < 0 || layout.BottomMarginTwips < 0
            || layout.LeftMarginTwips < 0 || layout.RightMarginTwips < 0
            || (long)layout.PageWidthTwips <= (long)layout.LeftMarginTwips + layout.RightMarginTwips
            || (long)layout.PageHeightTwips <= (long)layout.TopMarginTwips + layout.BottomMarginTwips)
            Issue("layout", "The font, spacing or page geometry is invalid.");
        foreach (var (name, value) in new[] { ("court", draft.Court), ("caseNumber", draft.CaseNumber),
            ("caption", draft.Caption), ("filingType", draft.FilingType), ("filingParty", draft.FilingParty),
            ("capacity", draft.Capacity), ("relief", draft.Relief) })
            if (string.IsNullOrWhiteSpace(value)) Issue(name, "Required filing information is missing.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var citation in draft.Citations)
        {
            if (string.IsNullOrWhiteSpace(citation.Id) || !ids.Add(citation.Id)) Issue(citation.Id, "Citation IDs must be unique and nonempty.");
            if (citation.Kind is not ("evidence" or "authority")) Issue(citation.Id, "Unknown citation kind.");
            if (!originals.TryGetValue(citation.Source, out var source)) { Issue(citation.Id, "Original source unavailable."); continue; }
            if (source.IsAuthority != (citation.Kind == "authority")) Issue(citation.Id, "Evidence and legal authority cannot be interchanged.");
            if (citation.Version != source.Version) Issue(citation.Id, "Original changed; reopen and recite the current source.");
            if (citation.Start < 0 || citation.End <= citation.Start || citation.End > source.Text.Length
                || string.IsNullOrWhiteSpace(citation.Quote)
                || (citation.End <= source.Text.Length && citation.Start >= 0 && citation.End > citation.Start
                    && !source.Text.AsSpan(citation.Start, citation.End - citation.Start).SequenceEqual(citation.Quote)))
                Issue(citation.Id, "Quotation does not match the exact original span.");
            if (string.IsNullOrWhiteSpace(citation.Pinpoint)) Issue(citation.Id, "A court-usable page, paragraph, section or dated message locator is required.");
            if (source.IsAuthority && source.RetrievedAt < researchStarted) Issue(citation.Id, "Legal source has not been refreshed for this filing review.");
        }
        void References(string subject, IEnumerable<string> references, bool required)
        {
            var refs = references.ToArray();
            if (required && refs.Length == 0) Issue(subject, "Supporting citations are missing.");
            foreach (var id in refs) if (!ids.Contains(id)) Issue(subject, $"Unknown citation: {id}.");
        }
        var paragraphIds = new HashSet<string>(StringComparer.Ordinal);
        if (draft.Paragraphs.Count == 0) Issue("draft", "The filing has no paragraphs.");
        foreach (var p in draft.Paragraphs)
        {
            if (string.IsNullOrWhiteSpace(p.Id) || !paragraphIds.Add(p.Id)) Issue(p.Id, "Paragraph IDs must be unique and nonempty.");
            if (p.Kind is not ("fact" or "argument" or "request" or "formal")) Issue(p.Id, "Unknown paragraph kind.");
            if (string.IsNullOrWhiteSpace(p.Text)) Issue(p.Id, "Empty filing paragraph.");
            References(p.Id, p.CitationIds, p.Kind is "fact" or "argument");
        }
        foreach (var category in RequiredCategories)
        {
            var checks = draft.Requirements.Where(r => r.Category == category).ToArray();
            if (checks.Length != 1) { Issue(category, "Exactly one applicability check is required."); continue; }
            var check = checks[0];
            if (check.Conclusion is not ("satisfied" or "not-applicable")) Issue(category, "Court requirement remains unresolved.");
            if (string.IsNullOrWhiteSpace(check.Explanation)) Issue(category, "The applicability reasoning is missing.");
            References(category, check.CitationIds, true);
        }
        foreach (var check in draft.Requirements.Where(r => !RequiredCategories.Contains(r.Category)))
            Issue(check.Category, "Unknown court requirement category.");
        if (draft.Arguments.Count == 0) Issue("arguments", "No argument and element analysis was supplied.");
        var argumentIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var argument in draft.Arguments)
        {
            if (string.IsNullOrWhiteSpace(argument.Id) || !argumentIds.Add(argument.Id)) Issue(argument.Id, "Argument IDs must be unique and nonempty.");
            References(argument.Id, argument.SupportingCitationIds, true);
            References(argument.Id, argument.ContraryCitationIds, false);
            if (string.IsNullOrWhiteSpace(argument.Elements) || string.IsNullOrWhiteSpace(argument.ContraryAnalysis)
                || string.IsNullOrWhiteSpace(argument.RequestedRelief)) Issue(argument.Id, "Elements, contrary evidence analysis and available relief are required.");
        }
        var exhibitLabels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var exhibit in draft.Exhibits)
        {
            if (string.IsNullOrWhiteSpace(exhibit.Label) || !exhibitLabels.Add(exhibit.Label)) Issue(exhibit.Label, "Exhibit labels must be unique and nonempty.");
            if (!originals.TryGetValue(exhibit.SourceIdentity, out var source) || source.IsAuthority) Issue(exhibit.Label, "Exhibit original unavailable.");
            if (string.IsNullOrWhiteSpace(exhibit.Authentication)) Issue(exhibit.Label, "Exhibit authentication has not been addressed.");
        }
        return issues;
    }

    public static IReadOnlyList<string> ReviewIds(FilingProposal draft) =>
        draft.Paragraphs.Select(p => "paragraph:" + p.Id)
            .Concat(draft.Requirements.Select(r => "requirement:" + r.Category))
            .Concat(draft.Arguments.Select(a => "argument:" + a.Id)).ToArray();

    public static IReadOnlyList<FilingIssue> ValidateReview(FilingIndependentReview review, IEnumerable<string> expected)
    {
        var ids = expected.ToHashSet(StringComparer.Ordinal);
        var issues = review.Issues.ToList();
        if (review.ReviewedIds.Count != ids.Count || !ids.SetEquals(review.ReviewedIds))
            issues.Add(new("independent-review", "Independent review did not cover exactly every assigned item."));
        return issues;
    }

    public static string Render(FilingProposal draft, IReadOnlyDictionary<string, FilingOriginal> originals)
    {
        var text = new StringBuilder();
        foreach (var line in draft.FilerContactLines ?? []) text.AppendLine(line);
        text.AppendLine().AppendLine(draft.Court).AppendLine().AppendLine(draft.Caption)
            .AppendLine().AppendLine("Case No. " + draft.CaseNumber).AppendLine()
            .AppendLine("# " + draft.FilingType).AppendLine();
        var citations = draft.Citations.GroupBy(c => c.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        string? heading = null;
        foreach (var paragraph in draft.Paragraphs)
        {
            if (paragraph.Heading != heading && !string.IsNullOrWhiteSpace(paragraph.Heading))
                text.AppendLine("## " + paragraph.Heading).AppendLine();
            heading = paragraph.Heading;
            text.Append(paragraph.Text);
            foreach (var id in paragraph.CitationIds)
                if (citations.TryGetValue(id, out var citation) && originals.TryGetValue(citation.Source, out var source))
                    text.Append($" [{citation.Pinpoint}]({source.Link})");
            text.AppendLine().AppendLine();
        }
        return text.ToString();
    }
}
