namespace SwarmCore.Coding.Routing;

public enum CodingTestReportKind { Trx, JUnit }

public enum CodingTestRunStatus
{
    Passed, FailedTests, NoTests, ProcessFailed, MissingReport, InvalidReport,
    InconsistentReport, SourceUnavailable, SourceChanged,
}

public enum CodingTestFreshness { Current, Stale, Unavailable }
public enum CodingTestFailureKind { Failed, Error }
public sealed record CodingTestWatchTarget(string Path, bool IsDirectory);

/// <summary>Failure and error counts may overlap when one test fails and also errors during cleanup.</summary>
public sealed record CodingTestCounts(int Total, int Executed, int Passed, int Failed, int Errors, int Skipped);
public sealed record CodingTestFailure(string Name, CodingTestFailureKind Kind, string Message, string? File, int? Line);

public sealed record CodingTestCommandIdentity(string Executable, IReadOnlyList<string> Arguments,
    string WorkingDirectory, string EnvironmentFingerprint);

public sealed record CodingTestSourceSnapshot(string CheckoutIdentity, string? Reference, string? Revision, string ContentSha256);

public sealed record CodingTestEvidence(Guid RunId, CodingTestReportKind ReportKind, CodingTestRunStatus Status,
    string Message, DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc)
{
    public CodingTestCounts? Counts { get; init; }
    public TimeSpan? Duration { get; init; }
    public IReadOnlyList<CodingTestFailure> Failures { get; init; } = [];
    public CodingTestCommandIdentity? Command { get; init; }
    public CodingTestSourceSnapshot? Source { get; init; }
    public CodingTestSourceSnapshot? SourceAfter { get; init; }
    public string? RawReportSha256 { get; init; }
    public string? ReportArtifactId { get; init; }
    public string? CommandOutputSha256 { get; init; }
    public string? CommandOutputArtifactId { get; init; }
}

/// <summary>Host-owned raw report retention. The runner never puts raw reports in the tool or repair transcript.</summary>
public interface ICodingTestReportArtifacts
{
    Task<string?> RetainAsync(string conversationId, CodingTestEvidence evidence, ReadOnlyMemory<byte> report, CancellationToken ct);
    Task<string?> RetainOutputAsync(string conversationId, CodingTestEvidence evidence, ReadOnlyMemory<byte> output, CancellationToken ct);
}
