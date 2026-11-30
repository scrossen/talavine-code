namespace SwarmCore.Coding.Commands;

public enum ProjectCommandPurpose { Build, Run, Test }

public enum ProjectCommandExpectedEvidence { ProcessExit, Trx, JUnit }

/// <summary>A suggestion inferred from static project metadata. Only a task's command control may launch it.</summary>
public sealed record ProjectCommandCandidate(string Id, ProjectCommandPurpose Purpose, string DisplayName, string SourcePath,
    string Reason, string Executable, IReadOnlyList<string> Arguments, string RelativeDirectory, TimeSpan Timeout,
    ProjectCommandExpectedEvidence ExpectedEvidence, string MetadataFingerprint);

public sealed record ProjectCommandDiscoveryIssue(string SourcePath, string Message);

public sealed record ProjectCommandDiscoveryResult(string RelativeDirectory, IReadOnlyList<ProjectCommandCandidate> Candidates,
    IReadOnlyList<ProjectCommandDiscoveryIssue> Issues, string MetadataFingerprint);
