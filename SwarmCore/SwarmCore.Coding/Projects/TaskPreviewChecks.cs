using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Projects;

public sealed record TaskPreviewCheckDefinition(string Title, TaskPreviewViewport Viewport, string Role, string Name, string? ExactText = null);
public sealed record TaskPreviewCheckOverrides(TaskPreviewViewport? Viewport = null, string? Name = null, string? ExactText = null);
public enum TaskPreviewCheckSource { Unavailable, Stable, Changed }
public sealed record TaskPreviewCheckRevision(Guid Id, TaskPreviewCheckDefinition Definition, DateTimeOffset VerifiedAt,
    string EvidenceHash, string? SourceFingerprint);
public sealed record TaskPreviewSavedCheck(Guid Id, long Version, Guid? ActiveRevisionId, IReadOnlyList<TaskPreviewCheckRevision> Revisions);

/// <summary>Observation of a single running document. Location excludes query and fragment. Source snapshots
/// describe surrounding checkout reads, independently of the bytes served by the listener.</summary>
public sealed record TaskPreviewCheckObservation(bool Matched, string Message, long Document, string Location, string PathHash,
    TaskPreviewViewport Viewport, int Width, int Height, DateTimeOffset ObservedAt);
public sealed record TaskPreviewCheckReceipt(Guid CheckId, Guid? RevisionId, TaskPreviewRun Run, bool Passed,
    string Message, TaskPreviewCheckObservation Observation, TaskPreviewCheckSource SourceState,
    CodingTestSourceSnapshot? SourceBefore, CodingTestSourceSnapshot? SourceAfter, string LaunchPlanHash, string EvidenceHash);

public interface ITaskPreviewChecks
{
    Task<IReadOnlyList<TaskPreviewSavedCheck>> ListAsync(TaskPreviewRun run, CancellationToken ct);
    Task<TaskPreviewCheckReceipt> VerifyAndSaveAsync(TaskPreviewRun run, long humanEpoch, Guid checkId, long expectedVersion,
        TaskPreviewCheckDefinition definition, CancellationToken ct);
    Task<TaskPreviewCheckReceipt> RunAsync(TaskPreviewRun run, long humanEpoch, Guid checkId, long expectedVersion,
        TaskPreviewCheckOverrides? inputs, CancellationToken ct);
    Task RollbackAsync(TaskPreviewRun run, long humanEpoch, Guid checkId, long expectedVersion, Guid revisionId, CancellationToken ct);
}

public interface ITaskPreviewCheckBrowser
{
    Task<TaskPreviewCheckObservation> AssertAsync(TaskPreviewRun run, TaskPreviewCheckDefinition assertion,
        Func<CancellationToken, Task> authorize, CancellationToken ct);
    Task ValidateDocumentAsync(TaskPreviewRun run, TaskPreviewCheckObservation observation, CancellationToken ct);
}
