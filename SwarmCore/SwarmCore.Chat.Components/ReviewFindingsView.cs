namespace SwarmCore.Chat.Components;

public sealed record ReviewReviewerLane(string Name, string Provider, string DefaultModel);
public sealed record ReviewReviewerPick(string Lane, string Provider, string Model);

public sealed record ReviewReviewerChoices(ReviewReviewerPick? Primary = null, ReviewReviewerPick? Second = null,
    bool UseSecond = false);

public sealed record ReviewReviewerCatalog(string Lane, IReadOnlyList<string> Models, string? Notice = null);

public enum ReviewFindingsFreshness { Current, Stale, Unknown }
public enum ReviewOpinionState { Findings, Empty, Refused, Malformed, Timeout, Unavailable, Held }

public sealed record ReviewFindingView(string Severity, string File, string SourceSide, int StartLine, int EndLine,
    string Explanation, string Evidence, string Confidence, string SuggestedTest);

public sealed record ReviewOpinionView(ReviewReviewerPick Requested, string? OperationalRoute, string? ReportedModel,
    ReviewOpinionState State, IReadOnlyList<ReviewFindingView> Findings, string? Notice);

public sealed record ReviewFindingsRunView(string SourceRevision, int HunkCount, int LineCount,
    IReadOnlyList<ReviewOpinionView> Opinions);

public sealed record ReviewFindingsView(bool HasCurrentRevision, bool Viewed, bool CanChangeViewed, ReviewFindingsFreshness Freshness,
    ReviewFindingsRunView? LatestRun);
