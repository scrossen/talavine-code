using SwarmCore.Abstractions.Crm;
using SwarmCore.Coding.Forge;

namespace SwarmCore.Coding.Improvement;

/// <summary>
/// Idempotently creates or reuses a GitHub pull request for a verified improvement repair branch.
/// </summary>
public static class ImprovementPullRequestPublisher
{
    public static async Task<PullRequestSummary> EnsurePullRequestAsync(
        IGitHubForge forge,
        ForgeRepository repository,
        ImprovementTicket ticket,
        string branchName,
        string? baseBranch,
        string commitSha,
        string evidence,
        bool draft,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(forge);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentException.ThrowIfNullOrWhiteSpace(branchName);
        ArgumentException.ThrowIfNullOrWhiteSpace(commitSha);

        var existing = await forge.FindPullRequestForBranchAsync(repository, branchName, ct).ConfigureAwait(false);
        if (existing is not null && string.Equals(existing.State, "open", StringComparison.OrdinalIgnoreCase))
            return existing;

        var @base = string.IsNullOrWhiteSpace(baseBranch)
            ? await forge.GetDefaultBranchAsync(repository, ct).ConfigureAwait(false)
            : baseBranch.Trim();

        var rawTitle = $"Fix {ticket.TicketNumber}: {ticket.Report.Title}"
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        var title = rawTitle.Length <= 200 ? rawTitle : rawTitle[..200];

        var body = string.Join("\n",
            $"Automated fix candidate for **{ticket.TicketNumber}** (`{ticket.Report.Product}` {ticket.Report.AppVersion}, `{ticket.Report.Platform}`).",
            "",
            $"- **Defect fingerprint:** `{ticket.Report.Fingerprint}`",
            $"- **Verified commit:** `{commitSha}`",
            $"- **Verification evidence:** {evidence}",
            "",
            "> Generated and verified in an isolated checkout by the improvement repair worker. Awaiting human review and merge.");

        return await forge.CreatePullRequestAsync(repository, title, body, branchName, @base, draft, ct).ConfigureAwait(false);
    }
}
