using SwarmCore.Abstractions.Security;
using SwarmCore.Coding.Memory;

namespace SwarmCore.Coding.Outcomes;

public sealed record TraceOutcomeProposalCandidate(
    string RelativePath,
    string? OldText,
    string NewText,
    string Rationale);

public sealed record TraceOutcomeReviewPrompt(
    string RepositoryRoot,
    IReadOnlyList<TraceOutcomeRecord> Outcomes,
    string? CurrentMemoryIndex);

public interface ITraceOutcomeProposalModel
{
    Task<IReadOnlyList<TraceOutcomeProposalCandidate>> ProposeRulesAsync(
        TraceOutcomeReviewPrompt prompt,
        CancellationToken ct = default);
}

public sealed record TraceOutcomeReviewResult(
    bool RanModel,
    int ReviewedOutcomeCount,
    int ProposalsCreated,
    int SkippedCandidates,
    IReadOnlyList<RepoMemoryProposal> CreatedProposals,
    string Message);

/// <summary>
/// Outer-loop reviewer that summarizes unreviewed failure/correction outcomes into pending,
/// human-reviewed <see cref="RepoMemoryProposal"/> entries without modifying repo files or system prompts.
/// </summary>
public sealed class TraceOutcomeReviewer(
    ITraceOutcomeStore outcomes,
    IRepoMemoryProposalStore proposals,
    ITraceOutcomeProposalModel? model = null,
    RepoMemoryOptions? memoryOptions = null,
    TraceOutcomeOptions? options = null)
{
    private const int MaxCandidatesPerRun = 5;
    private readonly ITraceOutcomeStore _outcomes = outcomes ?? throw new ArgumentNullException(nameof(outcomes));
    private readonly IRepoMemoryProposalStore _proposals = proposals ?? throw new ArgumentNullException(nameof(proposals));
    private readonly ITraceOutcomeProposalModel? _model = model;
    private readonly RepoMemoryOptions _memoryOptions = memoryOptions ?? new RepoMemoryOptions();
    private readonly TraceOutcomeOptions _options = options ?? new TraceOutcomeOptions();

    public async Task<TraceOutcomeReviewResult> ReviewAsync(
        string repositoryRoot,
        string? conversationId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot))
            return new(false, 0, 0, 0, [], "Repository root is required.");

        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        var unreviewed = await _outcomes.ListUnreviewedAsync(normalizedRoot, Math.Max(1, _options.MaxBatchSize), ct).ConfigureAwait(false);
        var minRequired = Math.Max(1, _options.MinRecordsForReview);

        if (unreviewed.Count < minRequired)
        {
            return new(false, 0, 0, 0, [],
                $"Found {unreviewed.Count} unreviewed outcome(s); at least {minRequired} are required before running review.");
        }

        if (_model is null)
            return new(false, 0, 0, 0, [], "No proposal model is configured for outcome review.");

        string? memoryIndex = null;
        var indexPath = Path.Combine(normalizedRoot, _memoryOptions.IndexFileName);
        if (File.Exists(indexPath))
        {
            try
            {
                var raw = await File.ReadAllTextAsync(indexPath, ct).ConfigureAwait(false);
                var maxChars = Math.Max(256, _memoryOptions.MaxIndexCharacters);
                memoryIndex = raw.Length <= maxChars ? raw : raw[..maxChars];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var candidates = await _model.ProposeRulesAsync(
            new TraceOutcomeReviewPrompt(normalizedRoot, unreviewed, memoryIndex), ct).ConfigureAwait(false);

        var created = new List<RepoMemoryProposal>();
        var skipped = 0;

        foreach (var candidate in (candidates ?? []).Take(MaxCandidatesPerRun))
        {
            if (candidate is null || string.IsNullOrWhiteSpace(candidate.NewText) || string.IsNullOrWhiteSpace(candidate.Rationale))
            {
                skipped++;
                continue;
            }

            if (ContainsSensitivePattern(candidate.NewText) || ContainsSensitivePattern(candidate.Rationale)
                || (!string.IsNullOrEmpty(candidate.OldText) && ContainsSensitivePattern(candidate.OldText)))
            {
                skipped++;
                continue;
            }

            var targetRel = string.IsNullOrWhiteSpace(candidate.RelativePath)
                ? _memoryOptions.IndexFileName
                : candidate.RelativePath.Trim();

            var result = await RepoMemoryProposals.ProposeAsync(
                _proposals,
                normalizedRoot,
                _memoryOptions,
                targetRel,
                candidate.OldText,
                candidate.NewText,
                candidate.Rationale,
                conversationId,
                ct).ConfigureAwait(false);

            if (result.Ok && result.Proposal is not null)
                created.Add(result.Proposal);
            else
                skipped++;
        }

        Guid? firstProposalId = created.Count > 0 ? created[0].Id : null;
        var markedCount = 0;
        foreach (var rec in unreviewed)
        {
            var marked = await _outcomes.MarkReviewedAsync(rec.Id, rec.Version, firstProposalId, ct).ConfigureAwait(false);
            if (marked is not null) markedCount++;
        }

        return new(
            RanModel: true,
            ReviewedOutcomeCount: markedCount,
            ProposalsCreated: created.Count,
            SkippedCandidates: skipped,
            CreatedProposals: created,
            Message: created.Count > 0
                ? $"Reviewed {markedCount} outcome(s) and created {created.Count} pending repository-memory proposal(s)."
                : $"Reviewed {markedCount} outcome(s); no new repository-memory proposals were added.");
    }

    private static bool ContainsSensitivePattern(string text)
        => CredentialPatterns.ContainsSourceCredentialLiteral(text)
           || !string.Equals(CredentialPatterns.Scrub(text, "[redacted]"), text, StringComparison.Ordinal);
}
