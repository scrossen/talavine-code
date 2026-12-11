using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using SwarmCore.Coding.Memory;

namespace SwarmCore.Coding.Outcomes;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TraceOutcomeKind
{
    GoalRetry = 0,
    GoalFailed = 1,
    GoalVerificationLoop = 2,
    UserSteerCorrection = 3,
    UserMarkedIncorrect = 4,
    ToolFailureCluster = 5,
}

public sealed record TraceToolStep(
    string ToolName,
    bool IsError,
    string? ErrorExcerpt = null);

public sealed record TraceOutcomeRecord
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string RepositoryRoot { get; init; }
    public required string ConversationId { get; init; }
    public required TraceOutcomeKind Kind { get; init; }
    public required string ObjectiveSummary { get; init; }
    public required string OutcomeReason { get; init; }
    public IReadOnlyList<TraceToolStep> Steps { get; init; } = [];
    public DateTimeOffset RecordedUtc { get; init; }
    public bool Reviewed { get; init; }
    public Guid? ProposalId { get; init; }
    public DateTimeOffset? ReviewedUtc { get; init; }
    public long Version { get; init; }
}

public sealed record TraceOutcomeOptions
{
    public int MaxRecordsPerRepo { get; init; } = 200;
    public TimeSpan MaxAge { get; init; } = TimeSpan.FromDays(30);
    public int MinRecordsForReview { get; init; } = 2;
    public int MaxBatchSize { get; init; } = 15;
}

public interface ITraceOutcomeStore
{
    Task<TraceOutcomeRecord> AddAsync(TraceOutcomeRecord record, CancellationToken ct = default);
    Task<IReadOnlyList<TraceOutcomeRecord>> ListUnreviewedAsync(string repositoryRoot, int take = 15, CancellationToken ct = default);
    Task<IReadOnlyList<TraceOutcomeRecord>> ListRecentAsync(string? repositoryRoot, int take = 50, CancellationToken ct = default);
    Task<TraceOutcomeRecord?> MarkReviewedAsync(Guid id, long expectedVersion, Guid? proposalId, CancellationToken ct = default);
}

public sealed class InMemoryTraceOutcomeStore(TraceOutcomeOptions? options = null, TimeProvider? time = null) : ITraceOutcomeStore
{
    private readonly TraceOutcomeOptions _options = options ?? new TraceOutcomeOptions();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, TraceOutcomeRecord> _records = new();
    private readonly object _gate = new();

    public Task<TraceOutcomeRecord> AddAsync(TraceOutcomeRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Version != 0) throw new ArgumentException("A new record must have version 0.", nameof(record));
        var now = _time.GetUtcNow();
        var stored = record with
        {
            RepositoryRoot = NormalizeRoot(record.RepositoryRoot),
            RecordedUtc = record.RecordedUtc == default ? now : record.RecordedUtc,
            Version = 1,
        };
        lock (_gate)
        {
            _records[stored.Id] = stored;
            PruneLocked(now);
        }
        return Task.FromResult(stored);
    }

    public Task<IReadOnlyList<TraceOutcomeRecord>> ListUnreviewedAsync(string repositoryRoot, int take = 15, CancellationToken ct = default)
    {
        var root = NormalizeRoot(repositoryRoot);
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            PruneLocked(now);
            IReadOnlyList<TraceOutcomeRecord> list = _records.Values
                .Where(r => !r.Reviewed && RepoMemoryProposals.SameRoot(r.RepositoryRoot, root))
                .OrderByDescending(r => r.RecordedUtc).ThenBy(r => r.Id)
                .Take(Math.Clamp(take, 1, 200))
                .ToList();
            return Task.FromResult(list);
        }
    }

    public Task<IReadOnlyList<TraceOutcomeRecord>> ListRecentAsync(string? repositoryRoot, int take = 50, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            PruneLocked(now);
            IReadOnlyList<TraceOutcomeRecord> list = _records.Values
                .Where(r => repositoryRoot is null || RepoMemoryProposals.SameRoot(r.RepositoryRoot, NormalizeRoot(repositoryRoot)))
                .OrderByDescending(r => r.RecordedUtc).ThenBy(r => r.Id)
                .Take(Math.Clamp(take, 1, 200))
                .ToList();
            return Task.FromResult(list);
        }
    }

    public Task<TraceOutcomeRecord?> MarkReviewedAsync(Guid id, long expectedVersion, Guid? proposalId, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!_records.TryGetValue(id, out var current) || current.Version != expectedVersion)
                return Task.FromResult<TraceOutcomeRecord?>(null);
            var updated = current with
            {
                Reviewed = true,
                ProposalId = proposalId,
                ReviewedUtc = now,
                Version = current.Version + 1,
            };
            _records[id] = updated;
            return Task.FromResult<TraceOutcomeRecord?>(updated);
        }
    }

    private void PruneLocked(DateTimeOffset now)
    {
        if (_options.MaxAge > TimeSpan.Zero)
        {
            var cutoff = now - _options.MaxAge;
            foreach (var old in _records.Values.Where(r => r.RecordedUtc < cutoff).Select(r => r.Id).ToList())
                _records.TryRemove(old, out _);
        }

        var cap = Math.Max(1, _options.MaxRecordsPerRepo);
        foreach (var group in _records.Values.GroupBy(r => r.RepositoryRoot, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var excess in group.OrderByDescending(r => r.RecordedUtc).ThenBy(r => r.Id).Skip(cap))
                _records.TryRemove(excess.Id, out _);
        }
    }

    private static string NormalizeRoot(string root)
        => string.IsNullOrWhiteSpace(root)
            ? string.Empty
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
}
