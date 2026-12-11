using SwarmCore.Coding.Memory;
using SwarmCore.Coding.Outcomes;
using Talavine.TestSupport;
using Xunit;

namespace SwarmCore.Coding.Tests;

public class TraceOutcomeTests : IDisposable
{
    private readonly TestTempDirectory _repo = TestTempDirectory.Create("trace-outcomes");

    public void Dispose() => _repo.Dispose();

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        public DateTimeOffset NowUtc { get; set; } = initialUtc;
        public override DateTimeOffset GetUtcNow() => NowUtc;
    }

    private sealed class StubProposalModel(Func<TraceOutcomeReviewPrompt, IReadOnlyList<TraceOutcomeProposalCandidate>> produce)
        : ITraceOutcomeProposalModel
    {
        public int Calls { get; private set; }
        public TraceOutcomeReviewPrompt? LastPrompt { get; private set; }

        public Task<IReadOnlyList<TraceOutcomeProposalCandidate>> ProposeRulesAsync(TraceOutcomeReviewPrompt prompt, CancellationToken ct = default)
        {
            Calls++;
            LastPrompt = prompt;
            return Task.FromResult(produce(prompt));
        }
    }

    [Fact]
    public async Task Recorder_ScrubsCredentials_AndStoreEnforcesRetentionAndCas()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));
        var opts = new TraceOutcomeOptions { MaxRecordsPerRepo = 2, MaxAge = TimeSpan.FromHours(2) };
        var store = new InMemoryTraceOutcomeStore(opts, time);
        var recorder = new TraceOutcomeRecorder(store, time);

        await recorder.RecordAsync(new TraceOutcomeInput(
            _repo.Path,
            "conv-1",
            TraceOutcomeKind.UserSteerCorrection,
            "Deploy script with sk-ant-api03-123456789012345678901234567890",
            "User corrected: use password=SuperSecretPassword!123 from vault",
            [new TraceToolStep("shell.exec", true, "Failed with token=ghp_123456789012345678901234567890123456")]));

        var list1 = await store.ListUnreviewedAsync(_repo.Path);
        var first = Assert.Single(list1);
        Assert.DoesNotContain("sk-ant-api03", first.ObjectiveSummary);
        Assert.DoesNotContain("SuperSecretPassword!123", first.OutcomeReason);
        Assert.DoesNotContain("ghp_1234567890", first.Steps[0].ErrorExcerpt);
        Assert.Contains("[redacted]", first.ObjectiveSummary);

        // CAS mismatch returns null; exact version succeeds.
        Assert.Null(await store.MarkReviewedAsync(first.Id, first.Version + 1, null));
        var marked = await store.MarkReviewedAsync(first.Id, first.Version, null);
        Assert.NotNull(marked);
        Assert.True(marked.Reviewed);
        Assert.Equal(2, marked.Version);

        // Age & count retention prunes oldest records.
        time.NowUtc = time.NowUtc.AddHours(3);
        await recorder.RecordAsync(new TraceOutcomeInput(_repo.Path, "conv-2", TraceOutcomeKind.GoalRetry, "Build A", "Missing test"));
        time.NowUtc = time.NowUtc.AddMinutes(1);
        await recorder.RecordAsync(new TraceOutcomeInput(_repo.Path, "conv-3", TraceOutcomeKind.GoalFailed, "Build B", "Lint failed"));
        time.NowUtc = time.NowUtc.AddMinutes(1);
        await recorder.RecordAsync(new TraceOutcomeInput(_repo.Path, "conv-4", TraceOutcomeKind.GoalFailed, "Build C", "Compile failed"));

        var recent = await store.ListRecentAsync(_repo.Path);
        Assert.Equal(2, recent.Count);
        Assert.DoesNotContain(recent, r => r.ConversationId == "conv-1");
        Assert.DoesNotContain(recent, r => r.ConversationId == "conv-2");
    }

    [Fact]
    public async Task Reviewer_SkipsBelowThreshold_CreatesPendingProposalWithoutTouchingRepo_AndRejectsUnsafeCandidates()
    {
        var memoryPath = Path.Combine(_repo.Path, "MEMORY.md");
        const string originalMemory = "# Repo Notes\n- Keep builds deterministic.\n";
        await File.WriteAllTextAsync(memoryPath, originalMemory);

        var store = new InMemoryTraceOutcomeStore();
        var recorder = new TraceOutcomeRecorder(store);
        var proposals = new InMemoryRepoMemoryProposalStore();
        var model = new StubProposalModel(_ =>
        [
            new TraceOutcomeProposalCandidate(
                "MEMORY.md",
                null,
                "- Always run `./scripts/dotnet11-mac.sh test` before reporting a pass.",
                "Two recent outcomes failed because raw dotnet test was used on macOS."),
            new TraceOutcomeProposalCandidate(
                "MEMORY.md",
                null,
                "- Use api_key=sk-ant-api03-123456789012345678901234567890",
                "Unsafe credential leak that must be rejected."),
            new TraceOutcomeProposalCandidate(
                "../outside.md",
                null,
                "- Escaped path",
                "Unsafe path traversal."),
        ]);
        var reviewer = new TraceOutcomeReviewer(store, proposals, model, new RepoMemoryOptions(), new TraceOutcomeOptions { MinRecordsForReview = 2 });

        await recorder.RecordAsync(new TraceOutcomeInput(_repo.Path, "c1", TraceOutcomeKind.GoalRetry, "Run mac tests", "Used plain dotnet"));

        // Below threshold (1 < 2): model must not be called.
        var below = await reviewer.ReviewAsync(_repo.Path);
        Assert.False(below.RanModel);
        Assert.Equal(0, model.Calls);

        // Add second outcome -> reviewer runs and creates 1 safe Pending proposal, skips 2 unsafe ones.
        await recorder.RecordAsync(new TraceOutcomeInput(_repo.Path, "c2", TraceOutcomeKind.UserSteerCorrection, "Test mac", "User steered to scripts/dotnet11-mac.sh"));

        var reviewed = await reviewer.ReviewAsync(_repo.Path, conversationId: "review-sess");
        Assert.True(reviewed.RanModel);
        Assert.Equal(1, model.Calls);
        Assert.Equal(2, reviewed.ReviewedOutcomeCount);
        Assert.Equal(1, reviewed.ProposalsCreated);
        Assert.Equal(2, reviewed.SkippedCandidates);

        var pending = await proposals.ListAsync(_repo.Path, includeClosed: false);
        var prop = Assert.Single(pending);
        Assert.Equal(RepoMemoryProposalStatus.Pending, prop.Status);
        Assert.Equal("MEMORY.md", prop.RelativePath);
        Assert.Contains("dotnet11-mac.sh", prop.NewText);

        // Repository MEMORY.md on disk must remain untouched until user applies proposal.
        Assert.Equal(originalMemory, await File.ReadAllTextAsync(memoryPath));

        // Outcomes are now marked reviewed with the proposal ID.
        Assert.Empty(await store.ListUnreviewedAsync(_repo.Path));
        var all = await store.ListRecentAsync(_repo.Path);
        Assert.All(all, r => Assert.Equal(prop.Id, r.ProposalId));
    }
}
