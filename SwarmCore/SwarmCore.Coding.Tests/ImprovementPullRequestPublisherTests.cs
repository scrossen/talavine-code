using SwarmCore.Abstractions.Crm;
using SwarmCore.Coding.Forge;
using SwarmCore.Coding.Improvement;

namespace SwarmCore.Coding.Tests;

public sealed class ImprovementPullRequestPublisherTests
{
    private static readonly ForgeRepository Repo = new("github.com", "example", "talavine", ForgeTransport.Https);
    private static readonly ImprovementTicket Ticket = new(
        12, "TKT-12",
        new("Fix null check on startup", new string('a', 64), "Starts cleanly", "Throws NullReferenceException", "Steps", "Test", "Talavine", "1.0.10", Platform: "mac-arm64"),
        ImprovementStage.Fixing);

    [Fact]
    public async Task CreatesPullRequestAgainstDefaultBranchWhenNoneExists()
    {
        var forge = new FakeForge { DefaultBranch = "main" };
        var pr = await ImprovementPullRequestPublisher.EnsurePullRequestAsync(
            forge, Repo, Ticket, "codex/improvement-12-abc", baseBranch: null,
            commitSha: new string('b', 40), evidence: "1/1 baseline failed; 1/1 candidate passed.", draft: true, default);

        Assert.Equal(77, pr.Number);
        Assert.Equal("https://github.com/example/talavine/pull/77", pr.Url);
        Assert.Equal("main", forge.LastBase);
        Assert.Equal("codex/improvement-12-abc", forge.LastHead);
        Assert.True(forge.LastDraft);
        Assert.StartsWith("Fix TKT-12:", forge.LastTitle);
        Assert.Equal(1, forge.CreateCalls);
    }

    [Fact]
    public async Task ReusesExistingOpenPullRequestIdempotently()
    {
        var existing = new PullRequestSummary(42, "Fix TKT-12: existing", "open", false, false,
            "codex/improvement-12-abc", new string('b', 40), "main", "https://github.com/example/talavine/pull/42", "bot");
        var forge = new FakeForge { Existing = existing };

        var pr = await ImprovementPullRequestPublisher.EnsurePullRequestAsync(
            forge, Repo, Ticket, "codex/improvement-12-abc", baseBranch: "main",
            commitSha: new string('b', 40), evidence: "proof", draft: false, default);

        Assert.Equal(42, pr.Number);
        Assert.Equal(0, forge.CreateCalls);
    }

    private sealed class FakeForge : IGitHubForge
    {
        public string DefaultBranch { get; set; } = "main";
        public PullRequestSummary? Existing { get; set; }
        public int CreateCalls { get; private set; }
        public string? LastTitle { get; private set; }
        public string? LastHead { get; private set; }
        public string? LastBase { get; private set; }
        public bool LastDraft { get; private set; }

        public Task<string> GetDefaultBranchAsync(ForgeRepository repository, CancellationToken ct) => Task.FromResult(DefaultBranch);
        public Task<PullRequestSummary?> FindPullRequestForBranchAsync(ForgeRepository repository, string branch, CancellationToken ct) => Task.FromResult(Existing);
        public Task<PullRequestStatus> GetPullRequestStatusAsync(ForgeRepository repository, int number, CancellationToken ct) => throw new NotSupportedException();
        public Task<PullRequestComment> CommentAsync(ForgeRepository repository, int number, string body, CancellationToken ct) => throw new NotSupportedException();
        public Task<PullRequestComment> ReplyToReviewCommentAsync(ForgeRepository repository, int number, long commentId, string body, CancellationToken ct) => throw new NotSupportedException();

        public Task<PullRequestSummary> CreatePullRequestAsync(ForgeRepository repository, string title, string? body, string head, string @base, bool draft, CancellationToken ct)
        {
            CreateCalls++;
            LastTitle = title;
            LastHead = head;
            LastBase = @base;
            LastDraft = draft;
            return Task.FromResult(new PullRequestSummary(77, title, "open", draft, false, head, new string('b', 40), @base,
                $"https://github.com/{repository.Owner}/{repository.Name}/pull/77", "bot"));
        }
    }
}
