namespace SwarmCore.Coding.Review;

public sealed record StructuredReviewPick(string Lane, string Provider, string Model);
public enum StructuredReviewOutcome { Findings, Empty, Refused, Malformed, Timeout, Unavailable, Held }
public enum StructuredReviewFreshness { Current, Stale, Unknown }
public enum StructuredReviewLineSide { Before, After }

public sealed record StructuredReviewFinding(string Severity, string File, StructuredReviewLineSide Side, int StartLine,
    int EndLine, string Explanation, string Evidence, decimal Confidence, string SuggestedTest);

public sealed record StructuredReviewOpinion(StructuredReviewPick Requested, string? OperationalRoute, string? ReportedModel,
    StructuredReviewOutcome Outcome, IReadOnlyList<StructuredReviewFinding> Findings, string Status);

public sealed record StructuredReviewRun(GitReviewRevision Revision, GitReviewSide Side, int HunkCount, int LineCount,
    IReadOnlyList<StructuredReviewOpinion> Opinions);

public sealed record StructuredReviewView(GitReviewRevision? Revision, GitReviewSide Side, bool Viewed, long ViewedVersion,
    long RunVersion, StructuredReviewRun? LatestRun, StructuredReviewFreshness Freshness);

/// <summary>One task, physical checkout, path and diff side. Viewed and run fields have independent baselines.</summary>
public sealed record StructuredReviewState(long RunVersion = 0, StructuredReviewRun? LatestRun = null,
    long ViewedVersion = 0, GitReviewRevision? ViewedRevision = null, bool Viewed = false)
{
    public StructuredReviewState Begin(long expected, long next)
    {
        if (RunVersion != expected) throw new InvalidOperationException("Another review started. Refresh changes before starting again.");
        return this with { RunVersion = next };
    }

    public StructuredReviewState Publish(long expected, long next, StructuredReviewRun run)
    {
        if (RunVersion != expected || expected == 0) throw new InvalidOperationException("A newer review replaced this request.");
        // Consume the reservation so a duplicate publication cannot replace a completed review.
        return this with { RunVersion = next, LatestRun = run };
    }

    public StructuredReviewState SetViewed(GitReviewRevision revision, long expected, long next, bool viewed)
    {
        if (ViewedVersion != expected) throw new InvalidOperationException("Viewed changed in another window. Refresh before saving.");
        return this with { ViewedVersion = next, ViewedRevision = revision, Viewed = viewed };
    }

    public StructuredReviewView Observe(GitReviewRevision? revision, GitReviewSide side, bool verified)
    {
        var freshness = !verified || revision is null ? StructuredReviewFreshness.Unknown
            : LatestRun is not null && LatestRun.Revision != revision ? StructuredReviewFreshness.Stale : StructuredReviewFreshness.Current;
        return new(revision, side, verified && revision is not null && ViewedRevision == revision && Viewed,
            ViewedVersion, RunVersion, LatestRun, freshness);
    }
}
