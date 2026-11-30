using SwarmCore.Abstractions.Security;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.RepositorySearch;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Commands;

public sealed record TaskProjectCommandDefinition(string Executable, IReadOnlyList<string> Arguments, string RelativeDirectory,
    IReadOnlyList<string> EnvironmentReferences, int TimeoutSeconds, ProjectCommandExpectedEvidence ExpectedEvidence)
{
    public static TaskProjectCommandDefinition From(ProjectCommandCandidate candidate) => new(candidate.Executable,
        candidate.Arguments.ToArray(), candidate.RelativeDirectory, [], checked((int)candidate.Timeout.TotalSeconds), candidate.ExpectedEvidence);

    public (string Path, string Identity) ObserveDirectory(string root)
    {
        if (!Path.IsPathFullyQualified(root) || Path.IsPathRooted(RelativeDirectory))
            throw new ArgumentException("Use a folder relative to this checkout.");
        var full = BackgroundShellTools.ResolveUnder(root, RelativeDirectory);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("The command's working folder is missing.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var path = Path.GetRelativePath(root, full);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(full, Path.TrimEndingDirectorySeparator(SandboxPathResolver.ResolvePhysicalPath(full)), comparison)
            || path.Split('/', '\\').Contains(".git", StringComparer.OrdinalIgnoreCase)
            || RepositoryFileEvidence.AncestorExclusion(root, Path.Combine(path, "command")) is not null)
            throw new ArgumentException("Choose a plain working folder inside this checkout. Linked folders and nested checkouts cannot run this command.");
        return (full, TaskCreationIdentity.Capture(full));
    }

    public CodingAcceptanceCommand Check(string displayName)
    {
        if (string.IsNullOrWhiteSpace(Executable) || Executable.Length > 1024 || Executable.Any(char.IsControl)
            || Arguments is null || Arguments.Count > 128 || Arguments.Any(a => a is null || a.Length > 8192 || a.Contains('\0'))
            || Arguments.Sum(a => (long)a.Length) > 32768 || TimeoutSeconds is < 1 or > 86400)
            throw new ArgumentException("Use an executable, up to 128 arguments and a timeout of 1–86400 seconds.");
        if (string.IsNullOrWhiteSpace(RelativeDirectory) || RelativeDirectory.Length > 1024 || Path.IsPathRooted(RelativeDirectory)
            || RelativeDirectory.Any(char.IsControl) || RelativeDirectory.Split('/','\\').Contains(".."))
            throw new ArgumentException("Use a folder relative to this checkout.");
        if (EnvironmentReferences is null || EnvironmentReferences.Count > 32
            || EnvironmentReferences.Distinct(StringComparer.OrdinalIgnoreCase).Count() != EnvironmentReferences.Count)
            throw new ArgumentException("Use up to 32 different environment reference names.");
        foreach (var name in EnvironmentReferences)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ShellExecTool.ValidateEnvironmentReferenceName(name);
        }
        if (CredentialPatterns.CredentialArgumentValues(Arguments).Count != 0
            || new[] { Executable, RelativeDirectory }.Concat(Arguments).Any(a => CredentialPatterns.Scrub(a, "[redacted]") != a
                || a.Contains("{{secret:", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Pass credentials through named environment references.");
        var check = new CodingAcceptanceCommand
        {
            Name = displayName, FileName = Executable, Arguments = Arguments.ToList(), WorkingDirectory = RelativeDirectory,
            TimeoutSeconds = TimeoutSeconds, ReportKind = ExpectedEvidence switch
            {
                ProjectCommandExpectedEvidence.ProcessExit => null,
                ProjectCommandExpectedEvidence.Trx => CodingTestReportKind.Trx,
                ProjectCommandExpectedEvidence.JUnit => CodingTestReportKind.JUnit,
                _ => throw new ArgumentException("Choose process exit, TRX or JUnit evidence."),
            },
        };
        if (check.ValidationError() is { } error) throw new ArgumentException(error);
        return check;
    }
}

/// <summary>The last correction saved for a candidate. Hosts own its storage and the lease protecting updates.</summary>
public sealed record SavedTaskProjectCommand(long Revision, string Fingerprint, string DirectoryIdentity, TaskProjectCommandDefinition Definition);

public sealed record TaskProjectCommandRevision(ProjectCommandCandidate Candidate, long Revision, TaskProjectCommandDefinition Definition)
{
    public string Scope { get; init; } = "";
    public string DirectoryIdentity { get; init; } = "";
    public bool RequiresSave { get; init; }

    public static TaskProjectCommandRevision Observe(ProjectCommandCandidate candidate, string scope, SavedTaskProjectCommand? saved,
        string checkoutRoot)
    {
        var definition = saved?.Definition ?? TaskProjectCommandDefinition.From(candidate);
        definition.Check(candidate.DisplayName);
        string directory;
        try { directory = definition.ObserveDirectory(checkoutRoot).Identity; }
        catch (Exception ex) when (saved is not null && ex is IOException or ArgumentException or UnauthorizedAccessException) { directory = ""; }
        return new(candidate, saved?.Revision ?? 0, definition)
        {
            Scope = scope, DirectoryIdentity = directory,
            RequiresSave = saved is not null && (saved.Fingerprint != candidate.MetadataFingerprint || saved.DirectoryIdentity != directory
                || string.IsNullOrEmpty(directory)),
        };
    }

    public void RequireBaseline(TaskProjectCommandRevision expected)
    {
        if (Scope != expected.Scope || Revision != expected.Revision || DirectoryIdentity != expected.DirectoryIdentity
            || Candidate.Id != expected.Candidate.Id || Candidate.RelativeDirectory != expected.Candidate.RelativeDirectory
            || Candidate.MetadataFingerprint != expected.Candidate.MetadataFingerprint || RequiresSave != expected.RequiresSave
            || Definition.Executable != expected.Definition.Executable || Definition.RelativeDirectory != expected.Definition.RelativeDirectory
            || Definition.TimeoutSeconds != expected.Definition.TimeoutSeconds || Definition.ExpectedEvidence != expected.Definition.ExpectedEvidence
            || !Definition.Arguments.SequenceEqual(expected.Definition.Arguments, StringComparer.Ordinal)
            || !Definition.EnvironmentReferences.SequenceEqual(expected.Definition.EnvironmentReferences, StringComparer.Ordinal))
            throw new InvalidOperationException("The command or its folder changed. Reload the current definition and review your edits.");
    }

    public void RequireRunnable()
    {
        if (Revision <= 0) throw new InvalidOperationException("Review and save the command definition before running it.");
        if (RequiresSave || string.IsNullOrEmpty(DirectoryIdentity) || string.IsNullOrEmpty(Scope) || string.IsNullOrEmpty(Candidate.MetadataFingerprint))
            throw new InvalidOperationException("The metadata or working folder changed. Review and save this definition before running it.");
    }

    internal string RequireCurrentDirectory(TaskCommandBinding binding)
    {
        try
        {
            var directory = Definition.ObserveDirectory(binding.WorkingDirectory);
            if (directory.Identity == DirectoryIdentity && TaskCreationIdentity.Capture(binding.WorkingDirectory) == binding.DirectoryIdentity)
                return directory.Path;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        throw new InvalidOperationException("The task checkout or command's working folder changed. Review and save the current definition.");
    }
}

public interface ITaskProjectCommandControl
{
    Task<ProjectCommandDiscoveryResult> DiscoverAsync(TaskCommandBinding binding, string relativeDirectory = ".", CancellationToken ct = default);
    Task<TaskProjectCommandRevision> LoadAsync(TaskCommandBinding binding, ProjectCommandCandidate candidate, CancellationToken ct = default);
    Task<TaskProjectCommandRevision> SaveAsync(TaskCommandBinding binding, TaskProjectCommandRevision expected, TaskProjectCommandDefinition definition, CancellationToken ct = default);
    Task<BackgroundShellInfo> RunAsync(TaskCommandBinding binding, TaskProjectCommandRevision expected, CancellationToken ct = default);
}
