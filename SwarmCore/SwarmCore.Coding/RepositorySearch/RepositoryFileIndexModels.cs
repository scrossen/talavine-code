namespace SwarmCore.Coding.RepositorySearch;

public enum RepositoryFileMatch { Exact, Fuzzy }
public enum RepositoryIndexState { NeedsRefresh, Ready, Limited }
public enum RepositoryFileExclusion { Ignored, Generated, Linked, Submodule, Binary, TooLarge, Missing, Unreadable, Limit }

/// <summary>Physical worktree and Git identities. Ref and commit describe the observed checkout.</summary>
public sealed record RepositoryIndexSource(string Key, string WorkingRoot, string CheckoutRoot, string GitDirectory,
    string CommonGitDirectory, string? Branch, string? Commit);

public sealed record RepositoryIndexedFile(string RelativePath, string Sha256, long Length);
public sealed record RepositoryIndexExclusions(RepositoryFileExclusion Reason, int Count, IReadOnlyList<string> Examples);

/// <summary>Disposable metadata only. A cache record grants no authority to read or open a path.</summary>
public sealed record RepositoryIndexSnapshot(int Schema, string Revision, RepositoryIndexSource Source, string InventoryHash,
    DateTimeOffset RefreshedAt, IReadOnlyList<RepositoryIndexedFile> Files, IReadOnlyList<RepositoryIndexExclusions> Exclusions, bool Limited);

public sealed record RepositoryFileSearchResult(RepositoryIndexSource Source, RepositoryIndexState State,
    DateTimeOffset? RefreshedAt, DateTimeOffset? MatchesCheckedAt, int IndexedCount, IReadOnlyList<RepositoryIndexedFile> Matches,
    IReadOnlyList<RepositoryIndexExclusions> Exclusions, bool MoreMatches, string? Message);

public interface IRepositoryFileIndexCache
{
    Task<RepositoryIndexSnapshot?> ReadAsync(string key, CancellationToken ct);
    Task<bool> TryCommitAsync(RepositoryIndexSnapshot snapshot, string? expectedRevision, CancellationToken ct);
}
