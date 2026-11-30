using SwarmCore.Coding.RepositorySearch;

namespace SwarmCore.Coding.Review;

public enum GitReviewSide { Staged, Unstaged }
public enum GitReviewAction { Stage, Unstage, Undo }

/// <summary>What the user actually reviewed. Only the selected path and source revision authorize an action.</summary>
public sealed record GitReviewRevision(RepositoryIndexSource Source, string Path, string? OriginalPath,
    string? HeadEntry, string? IndexEntry, string? WorktreeHash, string? WorktreeMode, string RulesHash)
{
    public string? CheckoutIdentity { get; init; }
}

public sealed record GitReviewHunk(string Id, string Header, string Text);

public sealed record GitReviewDiff(GitReviewSide Side, string Text, IReadOnlyList<GitReviewHunk> Hunks,
    bool Truncated, string? Limitation, IReadOnlyList<GitReviewAction> Actions)
{
    public bool CanApplyHunks { get; init; }
}

public sealed record GitChangeReview(GitReviewRevision Revision, GitReviewDiff Staged, GitReviewDiff Unstaged, string? Limitation);

public sealed record GitReviewCommand(GitReviewRevision Revision, GitReviewSide Side, GitReviewAction Action, string? HunkId = null);

public sealed record GitReviewOutcome(string Message, string? RecoveryPath = null);
