namespace SwarmCore.Coding.RepositorySearch;

/// <summary>A local file-name index. Only checked metadata is cached, and every returned match is checked against live bytes.</summary>
public sealed class RepositoryFileIndex(IRepositoryFileIndexCache cache, string? localCacheRoot = null)
{
    public const int Schema = 2;
    public const int MaxIndexedFiles = 12_000;
    public const int MaxFileBytes = 512 * 1024;
    public const long MaxRefreshBytes = 192L * 1024 * 1024;
    public const int MaxResults = 60;
    public const int MaxQueryLength = 200;
    private const int ExclusionExamples = 8;

    public Task<RepositoryFileSearchResult> SearchAsync(CodingWorkspace workspace, string query, RepositoryFileMatch match,
        Func<CancellationToken, Task>? validateTask = null, CancellationToken ct = default)
        => WithinBudgetAsync(TimeSpan.FromSeconds(12), async token =>
        {
            query = query.Trim();
            if (query.Length > MaxQueryLength) throw new ArgumentException($"Use a file search of up to {MaxQueryLength} characters.");
            var source = await ReadCheckedSourceAsync(workspace, validateTask, token).ConfigureAwait(false);
            var snapshot = await ReadCacheAsync(source, token).ConfigureAwait(false);
            if (snapshot is null) return NeedsRefresh(source, null, "Refresh the file index to search this checkout.");
            if (snapshot.Source != source) return NeedsRefresh(source, snapshot, "The branch or commit changed. Refresh the file index.");
            var inventory = await RepositoryGitInventory.ReadAsync(source, localCacheRoot, token).ConfigureAwait(false);
            if (inventory.Hash != snapshot.InventoryHash)
                return NeedsRefresh(source, snapshot, "The checkout's file list changed. Refresh the file index.");
            if (snapshot.Files.Any(file => !inventory.Includes(file.RelativePath)))
                return NeedsRefresh(source, snapshot, "The index contains files outside the current inventory. Refresh the file index.");

            var ranked = snapshot.Files.Select(file => (File: file, Score: Score(file.RelativePath, query, match)))
                .Where(candidate => candidate.Score >= 0)
                .OrderBy(candidate => candidate.Score).ThenBy(candidate => candidate.File.RelativePath, StringComparer.Ordinal)
                .Take(MaxResults + 1).ToArray();
            var checkedFiles = new List<RepositoryIndexedFile>();
            foreach (var candidate in ranked.Take(MaxResults))
            {
                var file = candidate.File;
                var check = await RepositoryFileEvidence.ReadAsync(source.WorkingRoot, file.RelativePath, MaxFileBytes, MaxFileBytes, token).ConfigureAwait(false);
                if (check.File != file) return NeedsRefresh(source, snapshot, "A matching file changed. Refresh the file index.");
                checkedFiles.Add(file);
            }
            await VerifySourceAndInventoryAsync(workspace, source, inventory.Hash, validateTask, token).ConfigureAwait(false);
            return ToResult(snapshot, checkedFiles, DateTimeOffset.UtcNow, ranked.Length > MaxResults);
        }, ct);

    public Task<RepositoryIndexSnapshot> RefreshAsync(CodingWorkspace workspace, Func<CancellationToken, Task>? validateTask = null,
        CancellationToken ct = default)
        => WithinBudgetAsync(TimeSpan.FromSeconds(40), async token =>
        {
            var source = await ReadCheckedSourceAsync(workspace, validateTask, token).ConfigureAwait(false);
            var baseline = await ReadCacheAsync(source, token).ConfigureAwait(false);
            var inventory = await RepositoryGitInventory.ReadAsync(source, localCacheRoot, token).ConfigureAwait(false);
            var cached = baseline?.Files.ToDictionary(file => file.RelativePath, StringComparer.Ordinal) ?? [];
            var files = new List<RepositoryIndexedFile>();
            var excluded = new Dictionary<RepositoryFileExclusion, ExclusionBucket>();
            var bytesLeft = MaxRefreshBytes;
            var inspected = 0;
            foreach (var (relative, exclusion) in inventory.Entries)
            {
                token.ThrowIfCancellationRequested();
                var reason = exclusion;
                if (reason is null && (inspected >= MaxIndexedFiles || bytesLeft <= 0)) reason = RepositoryFileExclusion.Limit;
                if (reason is null)
                {
                    inspected++;
                    var evidence = await RepositoryFileEvidence.ReadAsync(source.WorkingRoot, relative, MaxFileBytes, bytesLeft, token).ConfigureAwait(false);
                    bytesLeft -= evidence.BytesRead;
                    if (evidence.File is { } file)
                    {
                        files.Add(cached.TryGetValue(relative, out var prior) && prior == file ? prior : file);
                        continue;
                    }
                    reason = evidence.Exclusion ?? RepositoryFileExclusion.Unreadable;
                }
                if (!excluded.TryGetValue(reason.Value, out var bucket)) excluded.Add(reason.Value, bucket = new());
                bucket.Count++;
                if (bucket.Examples.Count < ExclusionExamples) bucket.Examples.Add(relative.Length <= 512 ? relative : relative[..512] + "…");
            }
            await VerifySourceAndInventoryAsync(workspace, source, inventory.Hash, validateTask, token).ConfigureAwait(false);
            var snapshot = new RepositoryIndexSnapshot(Schema, Guid.NewGuid().ToString("N"), source, inventory.Hash, DateTimeOffset.UtcNow,
                files, excluded.OrderBy(entry => entry.Key).Select(entry => new RepositoryIndexExclusions(entry.Key, entry.Value.Count, entry.Value.Examples)).ToArray(),
                excluded.ContainsKey(RepositoryFileExclusion.Limit));
            if (!await cache.TryCommitAsync(snapshot, baseline?.Revision, token).ConfigureAwait(false))
                throw new InvalidOperationException("The file index was refreshed elsewhere. Search again to use the latest refresh.");
            return snapshot;
        }, ct);

    public Task<string> ValidateOpenAsync(CodingWorkspace workspace, RepositoryIndexSource expectedSource, RepositoryIndexedFile match,
        Func<CancellationToken, Task>? validateTask = null, CancellationToken ct = default)
        => WithinBudgetAsync(TimeSpan.FromSeconds(12), async token =>
        {
            var source = await ReadCheckedSourceAsync(workspace, validateTask, token).ConfigureAwait(false);
            if (source != expectedSource) throw new InvalidOperationException("The checkout changed. Search again before opening this file.");
            var snapshot = await ReadCacheAsync(source, token).ConfigureAwait(false);
            if (snapshot?.Source != source || !snapshot.Files.Contains(match))
                throw new InvalidOperationException("Search again before opening this file.");
            var inventory = await RepositoryGitInventory.ReadAsync(source, localCacheRoot, token).ConfigureAwait(false);
            if (inventory.Hash != snapshot.InventoryHash || !inventory.Includes(match.RelativePath))
                throw new InvalidOperationException("This file is no longer in the current index. Refresh before opening it.");
            var evidence = await RepositoryFileEvidence.ReadAsync(source.WorkingRoot, match.RelativePath, MaxFileBytes, MaxFileBytes, token).ConfigureAwait(false);
            if (evidence.File != match) throw new InvalidOperationException("This file changed. Refresh the file index before opening it.");
            await VerifySourceAndInventoryAsync(workspace, source, snapshot.InventoryHash, validateTask, token).ConfigureAwait(false);
            return Path.GetFullPath(match.RelativePath, source.WorkingRoot);
        }, ct);

    private async Task<RepositoryIndexSnapshot?> ReadCacheAsync(RepositoryIndexSource source, CancellationToken ct)
    {
        var snapshot = await cache.ReadAsync(source.Key, ct).ConfigureAwait(false);
        return snapshot is { Schema: Schema } && snapshot.Source.Key == source.Key ? snapshot : null;
    }

    private static async Task<RepositoryIndexSource> ReadCheckedSourceAsync(CodingWorkspace workspace,
        Func<CancellationToken, Task>? validateTask, CancellationToken ct)
    {
        if (validateTask is not null) await validateTask(ct).ConfigureAwait(false);
        return await RepositoryGitInventory.ReadSourceAsync(workspace, ct).ConfigureAwait(false);
    }

    private async Task VerifySourceAndInventoryAsync(CodingWorkspace workspace, RepositoryIndexSource expected, string inventoryHash,
        Func<CancellationToken, Task>? validateTask, CancellationToken ct)
    {
        var source = await ReadCheckedSourceAsync(workspace, validateTask, ct).ConfigureAwait(false);
        if (source != expected || (await RepositoryGitInventory.ReadAsync(source, localCacheRoot, ct).ConfigureAwait(false)).Hash != inventoryHash
            || await ReadCheckedSourceAsync(workspace, validateTask, ct).ConfigureAwait(false) != source)
            throw new InvalidOperationException("The checkout changed while checking its files. Refresh the file index and try again.");
    }

    private static RepositoryFileSearchResult NeedsRefresh(RepositoryIndexSource source, RepositoryIndexSnapshot? snapshot, string reason)
        => new(source, RepositoryIndexState.NeedsRefresh, snapshot?.RefreshedAt, null, snapshot?.Files.Count ?? 0, [], snapshot?.Exclusions ?? [], false, reason);

    private static RepositoryFileSearchResult ToResult(RepositoryIndexSnapshot snapshot, IReadOnlyList<RepositoryIndexedFile> matches,
        DateTimeOffset checkedAt, bool more)
        => new(snapshot.Source, snapshot.Limited ? RepositoryIndexState.Limited : RepositoryIndexState.Ready, snapshot.RefreshedAt, checkedAt,
            snapshot.Files.Count, matches, snapshot.Exclusions, more, snapshot.Limited ? "The scan limit was reached. Results cover the files indexed." : null);

    private static int Score(string path, string query, RepositoryFileMatch match)
    {
        if (query.Length == 0) return 0;
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (string.Equals(path, query, StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase)) return 1;
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 2;
        if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 3;
        if (path.Contains(query, StringComparison.OrdinalIgnoreCase)) return 4;
        if (match == RepositoryFileMatch.Exact) return -1;
        var fuzzyName = SubsequenceCost(name, query);
        if (fuzzyName >= 0) return 5 + fuzzyName;
        var fuzzyPath = SubsequenceCost(path, query);
        return fuzzyPath < 0 ? -1 : 520 + fuzzyPath;
    }

    private static int SubsequenceCost(string text, string query)
    {
        var position = -1;
        var first = -1;
        foreach (var character in query)
        {
            position = text.IndexOf(character.ToString(), position + 1, StringComparison.OrdinalIgnoreCase);
            if (position < 0) return -1;
            if (first < 0) first = position;
        }
        return position - first - query.Length + 1 + first;
    }

    private static async Task<T> WithinBudgetAsync<T>(TimeSpan timeout, Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);
        try { return await action(budget.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Checking the file index took too long. Try again or open a smaller Git folder."); }
    }

    private sealed class ExclusionBucket
    {
        public int Count;
        public List<string> Examples { get; } = [];
    }
}
