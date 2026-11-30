namespace SwarmCore.Coding.Projects;

public enum TaskPreviewDiagnosticKind { ConsoleWarning, ConsoleError, PageError, RequestFailed, HttpError }

/// <summary>Sanitized, untrusted browser evidence. Source coordinates, when known, are one-based.</summary>
public sealed record TaskPreviewDiagnostic(long Sequence, TaskPreviewDiagnosticKind Kind, DateTimeOffset ObservedAt,
    string? Location, int? Line, int? Column, int? HttpStatus, string? Message);

/// <summary>Event totals and retention limits since the run began or diagnostics were cleared.</summary>
public sealed record TaskPreviewDiagnosticsSummary(long ConsoleWarnings, long ConsoleErrors, long PageErrors,
    long FailedRequests, long HttpErrors, long Dropped, long Truncated);

public sealed record TaskPreviewDiagnosticsSnapshot(TaskPreviewRun Run, TaskPreviewDiagnosticsSummary Summary,
    IReadOnlyList<TaskPreviewDiagnostic> Entries);

public interface ITaskPreviewDiagnosticsBrowser
{
    Task<TaskPreviewDiagnosticsSnapshot> ReadDiagnosticsAsync(TaskPreviewRun run, CancellationToken ct);
    Task ClearDiagnosticsAsync(TaskPreviewRun run, CancellationToken ct);
}
