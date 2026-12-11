using SwarmCore.Abstractions.Security;

namespace SwarmCore.Coding.Outcomes;

public sealed record TraceOutcomeInput(
    string RepositoryRoot,
    string ConversationId,
    TraceOutcomeKind Kind,
    string ObjectiveSummary,
    string OutcomeReason,
    IReadOnlyList<TraceToolStep>? Steps = null);

public interface ITraceOutcomeRecorder
{
    Task RecordAsync(TraceOutcomeInput input, CancellationToken ct = default);
}

/// <summary>
/// Sanitizes and records clean failure/correction outcomes without blocking or failing caller turns.
/// </summary>
public sealed class TraceOutcomeRecorder(
    ITraceOutcomeStore store,
    TimeProvider? time = null) : ITraceOutcomeRecorder
{
    private const int MaxObjectiveChars = 400;
    private const int MaxReasonChars = 800;
    private const int MaxSteps = 16;
    private const int MaxErrorExcerptChars = 240;
    private const string RedactedMarker = "[redacted]";

    private readonly ITraceOutcomeStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task RecordAsync(TraceOutcomeInput input, CancellationToken ct = default)
    {
        if (input is null || string.IsNullOrWhiteSpace(input.RepositoryRoot) || string.IsNullOrWhiteSpace(input.ConversationId))
            return;

        try
        {
            var summary = ScrubBound(input.ObjectiveSummary, MaxObjectiveChars);
            var reason = ScrubBound(input.OutcomeReason, MaxReasonChars);
            if (string.IsNullOrWhiteSpace(reason) && string.IsNullOrWhiteSpace(summary))
                return;

            var steps = (input.Steps ?? [])
                .Take(MaxSteps)
                .Select(s => new TraceToolStep(
                    ScrubBound(s.ToolName, 120),
                    s.IsError,
                    string.IsNullOrWhiteSpace(s.ErrorExcerpt) ? null : ScrubBound(s.ErrorExcerpt, MaxErrorExcerptChars)))
                .Where(s => !string.IsNullOrWhiteSpace(s.ToolName))
                .ToArray();

            var record = new TraceOutcomeRecord
            {
                RepositoryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input.RepositoryRoot)),
                ConversationId = input.ConversationId.Trim(),
                Kind = input.Kind,
                ObjectiveSummary = string.IsNullOrWhiteSpace(summary) ? "(no summary)" : summary,
                OutcomeReason = string.IsNullOrWhiteSpace(reason) ? input.Kind.ToString() : reason,
                Steps = steps,
                RecordedUtc = _time.GetUtcNow(),
            };

            await _store.AddAsync(record, ct).ConfigureAwait(false);
        }
        catch
        {
            // Trace outcome recording is best-effort telemetry; never fail user or goal turns.
        }
    }

    internal static string ScrubBound(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var scrubbed = CredentialPatterns.Scrub(text.Trim(), RedactedMarker);
        return scrubbed.Length <= maxChars ? scrubbed : scrubbed[..maxChars];
    }
}
