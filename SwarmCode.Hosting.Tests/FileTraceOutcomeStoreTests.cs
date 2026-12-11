using SwarmCode.Hosting.Outcomes;
using SwarmCore.Coding.Outcomes;
using Talavine.TestSupport;
using Xunit;

namespace SwarmCode.Hosting.Tests;

public class FileTraceOutcomeStoreTests : IDisposable
{
    private readonly TestTempDirectory _dir = TestTempDirectory.Create("file-trace-outcomes");

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Concurrent_writers_and_reviewers_preserve_each_repository_after_reload()
    {
        var path = Path.Combine(_dir.Path, "outcomes.json");
        var roots = new[] { Path.Combine(_dir.Path, "one"), Path.Combine(_dir.Path, "two") };
        var writers = Enumerable.Range(0, 8).Select(_ => new FileTraceOutcomeStore(path)).ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 64).Select(async i =>
        {
            await start.Task;
            return await writers[i % writers.Length].AddAsync(new TraceOutcomeRecord
            {
                RepositoryRoot = roots[i % roots.Length],
                ConversationId = $"job-{i}",
                Kind = TraceOutcomeKind.GoalRetry,
                ObjectiveSummary = "Verify build",
                OutcomeReason = "Pending test",
            });
        }).ToArray();
        start.SetResult();
        var saved = await Task.WhenAll(tasks);
        var record = saved[0];
        var reviewsStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviews = writers.Select(async writer =>
        {
            await reviewsStart.Task;
            return await writer.MarkReviewedAsync(record.Id, record.Version, Guid.NewGuid());
        }).ToArray();
        reviewsStart.SetResult();
        var winner = Assert.Single((await Task.WhenAll(reviews)).OfType<TraceOutcomeRecord>());

        var reopened = new FileTraceOutcomeStore(path);
        foreach (var root in roots)
        {
            var expected = saved.Where(r => r.RepositoryRoot == root).Select(r => r.Id).Order();
            var recent = await reopened.ListRecentAsync(root);
            Assert.Equal(expected, recent.Select(r => r.Id).Order());
            foreach (var item in recent)
            {
                Assert.Equal(item.Id == record.Id, item.Reviewed);
                Assert.Equal(item.Id == record.Id ? winner.ProposalId : null, item.ProposalId);
                Assert.Equal(item.Id == record.Id ? 2 : 1, item.Version);
            }
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        public DateTimeOffset NowUtc { get; set; } = initialUtc;
        public override DateTimeOffset GetUtcNow() => NowUtc;
    }

    [Fact]
    public async Task PersistsReloadsEnforcesCasAndPrunesRetention()
    {
        var storePath = Path.Combine(_dir.Path, "memory", "trace-outcomes.json");
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero));
        var opts = new TraceOutcomeOptions { MaxRecordsPerRepo = 2, MaxAge = TimeSpan.FromHours(3) };

        var store1 = new FileTraceOutcomeStore(storePath, opts, time);
        var r1 = await store1.AddAsync(new TraceOutcomeRecord
        {
            RepositoryRoot = "/tmp/repo-a",
            ConversationId = "c1",
            Kind = TraceOutcomeKind.GoalFailed,
            ObjectiveSummary = "Task 1",
            OutcomeReason = "Failed 1",
        });

        // Reload in a separate instance.
        var store2 = new FileTraceOutcomeStore(storePath, opts, time);
        var loaded = await store2.ListUnreviewedAsync("/tmp/repo-a");
        var only = Assert.Single(loaded);
        Assert.Equal(r1.Id, only.Id);
        Assert.Equal(1, only.Version);

        // Competing CAS fails with wrong version, succeeds with current version.
        Assert.Null(await store2.MarkReviewedAsync(only.Id, expectedVersion: 99, proposalId: null));
        var propId = Guid.NewGuid();
        var marked = await store2.MarkReviewedAsync(only.Id, expectedVersion: 1, proposalId: propId);
        Assert.NotNull(marked);
        Assert.True(marked.Reviewed);
        Assert.Equal(propId, marked.ProposalId);
        Assert.Equal(2, marked.Version);

        // Age & count retention prunes old entries.
        time.NowUtc = time.NowUtc.AddHours(4);
        await store2.AddAsync(new TraceOutcomeRecord
        {
            RepositoryRoot = "/tmp/repo-a",
            ConversationId = "c2",
            Kind = TraceOutcomeKind.GoalRetry,
            ObjectiveSummary = "Task 2",
            OutcomeReason = "Retry 2",
        });
        time.NowUtc = time.NowUtc.AddMinutes(1);
        await store2.AddAsync(new TraceOutcomeRecord
        {
            RepositoryRoot = "/tmp/repo-a",
            ConversationId = "c3",
            Kind = TraceOutcomeKind.UserSteerCorrection,
            ObjectiveSummary = "Task 3",
            OutcomeReason = "Steer 3",
        });
        time.NowUtc = time.NowUtc.AddMinutes(1);
        await store2.AddAsync(new TraceOutcomeRecord
        {
            RepositoryRoot = "/tmp/repo-a",
            ConversationId = "c4",
            Kind = TraceOutcomeKind.GoalVerificationLoop,
            ObjectiveSummary = "Task 4",
            OutcomeReason = "Loop 4",
        });

        var store3 = new FileTraceOutcomeStore(storePath, opts, time);
        var recent = await store3.ListRecentAsync("/tmp/repo-a");
        Assert.Equal(2, recent.Count);
        Assert.Contains(recent, r => r.ConversationId == "c4");
        Assert.Contains(recent, r => r.ConversationId == "c3");
    }

    [Fact]
    public async Task CorruptFileIsNeverOverwrittenByAddOrMarkReviewed()
    {
        var storePath = Path.Combine(_dir.Path, "memory", "trace-outcomes.json");
        Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
        const string corruptPayload = "{corrupt json";
        await File.WriteAllTextAsync(storePath, corruptPayload);

        var store = new FileTraceOutcomeStore(storePath);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.AddAsync(new TraceOutcomeRecord
        {
            RepositoryRoot = "/tmp/repo-a",
            ConversationId = "c-corrupt",
            Kind = TraceOutcomeKind.GoalFailed,
            ObjectiveSummary = "Task",
            OutcomeReason = "Failed",
        }));
        Assert.Equal(corruptPayload, await File.ReadAllTextAsync(storePath));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.MarkReviewedAsync(Guid.NewGuid(), 1, null));
        Assert.Equal(corruptPayload, await File.ReadAllTextAsync(storePath));

        // TraceOutcomeRecorder catches exceptions without overwriting corrupt state on disk.
        var recorder = new TraceOutcomeRecorder(store);
        await recorder.RecordAsync(new TraceOutcomeInput(
            "/tmp/repo-a", "c-corrupt", TraceOutcomeKind.GoalFailed, "Task", "Failed"));
        Assert.Equal(corruptPayload, await File.ReadAllTextAsync(storePath));
    }
}
