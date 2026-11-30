using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.IO;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Abstractions.Security;
using SwarmCore.Missions;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace SwarmCore.Coding.Routing;

public enum CodingAcceptanceStatus { Unverified, Passed, Failed }

/// <summary>Trusted host configuration, not executable text obtained from the repository or model.</summary>
public sealed class CodingAcceptanceOptions
{
    public List<CodingAcceptanceCommand> Commands { get; set; } = [];
    public int MaxRepairAttempts { get; set; } = 1;

    public void Validate()
    {
        if (MaxRepairAttempts is < 0 or > 10) throw new InvalidOperationException("Use 0–10 repair attempts.");
        foreach (var command in Commands)
            if (command.ValidationError() is { } error) throw new InvalidOperationException(error);
    }
}

public sealed record CodingAcceptanceCommand
{
    public const string ReportPathPlaceholder = "{reportPath}";
    public required string Name { get; init; }
    public required string FileName { get; init; }
    public List<string> Arguments { get; init; } = [];
    public string? WorkingDirectory { get; init; }
    public int TimeoutSeconds { get; init; } = 300;
    public int ExpectedExitCode { get; init; }
    public CodingTestReportKind? ReportKind { get; init; }
    /// <summary>Optional literal success evidence required in stdout, in addition to the exit code.</summary>
    public string? RequiredOutput { get; init; }

    public string? ValidationError()
    {
        if (string.IsNullOrWhiteSpace(Name) || string.IsNullOrWhiteSpace(FileName) || TimeoutSeconds <= 0 || ExpectedExitCode < 0)
            return "Checks need a name, executable, positive timeout and nonnegative exit code.";
        if (ReportKind is null) return null;
        if (!Enum.IsDefined(ReportKind.Value)) return "Choose TRX or JUnit for the test report.";
        if (ExpectedExitCode != 0) return "A test report check requires exit code 0 to pass.";
        var matches = 0;
        foreach (var argument in Arguments)
        {
            if (argument is null) return "Use text for each command argument.";
            var first = argument.IndexOf(ReportPathPlaceholder, StringComparison.Ordinal);
            if (first < 0) continue;
            if (++matches > 1 || argument.IndexOf(ReportPathPlaceholder, first + ReportPathPlaceholder.Length, StringComparison.Ordinal) >= 0)
                return "Use {reportPath} once in one command argument.";
        }
        return matches == 1 ? null : "Add {reportPath} to the command argument that writes the test report.";
    }
}

public sealed record CodingAcceptanceCheck(string Name, bool Passed, int? ExitCode, bool TimedOut, string Evidence)
{
    public CodingTestEvidence? TestEvidence { get; init; }
}
public sealed record CodingAcceptanceResult(CodingAcceptanceStatus Status, string Summary, IReadOnlyList<CodingAcceptanceCheck> Checks)
{
    public static CodingAcceptanceResult Unverified { get; } = new(CodingAcceptanceStatus.Unverified,
        "This step finished. Its result has not been independently checked.", []);
}

public sealed record CodingAcceptanceContext(string ConversationId, string RepositoryRoot, string OriginalRequest,
    string CandidateAnswer, CodingLane Lane)
{
    /// <summary>The workspace's own acceptance commands (<see cref="CodingWorkspace.AcceptanceChecks"/>); null uses the verifier's configuration.</summary>
    public IReadOnlyList<CodingAcceptanceCommand>? Commands { get; init; }
}

/// <summary>Hosts may replace the command verifier with artifact/UI/domain checks with deterministic proof.</summary>
public interface ICodingAcceptanceVerifier
{
    Task<CodingAcceptanceResult> VerifyAsync(CodingAcceptanceContext context, CancellationToken ct = default);
}

/// <summary>Executes only explicitly configured structured commands, using the existing secret-aware process runner.</summary>
public sealed class CodingCommandAcceptanceVerifier(ShellExecTool shell, IOptions<CodingOptions> options,
    ICodingTestReportArtifacts? artifacts = null, string? scratchRoot = null) : ICodingAcceptanceVerifier
{
    public async Task<CodingAcceptanceResult> VerifyAsync(CodingAcceptanceContext context, CancellationToken ct = default)
    {
        var commands = context.Commands ?? options.Value.Acceptance.Commands;
        if (commands.Count == 0) return CodingAcceptanceResult.Unverified;
        var checks = new List<CodingAcceptanceCheck>();
        foreach (var command in commands)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (command.ValidationError() is { } error)
                {
                    checks.Add(new(command.Name, false, null, false, error));
                    continue;
                }
                var workingDirectory = string.IsNullOrWhiteSpace(command.WorkingDirectory) ? context.RepositoryRoot
                    : Path.IsPathRooted(command.WorkingDirectory) ? command.WorkingDirectory
                    : Path.GetFullPath(command.WorkingDirectory, context.RepositoryRoot);
                if (command.ReportKind is { } kind)
                {
                    checks.Add(await VerifyReportAsync(context.ConversationId, context.RepositoryRoot, command, kind, workingDirectory,
                        shell.RunConfiguredCommandAsync, artifacts, scratchRoot, ct).ConfigureAwait(false));
                    continue;
                }
                var result = (ShellExecTool.Output)(await shell.Descriptor.Invoke(new ShellExecTool.Input
                {
                    FileName = command.FileName, ArgumentList = command.Arguments, WorkingDirectory = workingDirectory,
                    TimeoutSeconds = command.TimeoutSeconds,
                }, ct).ConfigureAwait(false))!;
                if (result.Refused)
                {
                    // Refused before launch: no process ran, so there is no exit code or output to judge. Same reticence as the exception
                    // path below: the configured command may refer to credentials, so the check records only that it did not execute.
                    checks.Add(new(command.Name, false, null, false, "Acceptance check could not execute (refused before launch)."));
                    continue;
                }
                var passed = !result.TimedOut && result.ExitCode == command.ExpectedExitCode
                    && (command.RequiredOutput is null || result.Stdout.Contains(command.RequiredOutput, StringComparison.Ordinal));
                var evidence = "stdout:\n" + result.Stdout + "\nstderr:\n" + result.Stderr;
                checks.Add(new(command.Name, passed, result.ExitCode, result.TimedOut, Bound(evidence)));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // Config may refer to credentials; never return exception details which could expose an expanded argument.
                checks.Add(new(command.Name, false, null, false, "Acceptance check could not execute (" + ex.GetType().Name + ")."));
            }
        }
        // A later configured command may have edited the source checked by an earlier command.
        var passedTests = checks.Take(checks.Count - 1).Where(check => check.Passed && check.TestEvidence is not null)
            .Select(check => check.TestEvidence!).ToArray();
        if (passedTests.Length != 0)
        {
            var freshness = await CodingTestEvidenceSource.CheckFreshnessAsync(context.RepositoryRoot, passedTests, ct).ConfigureAwait(false);
            for (var i = 0; i < checks.Count - 1; i++)
            {
                if (!checks[i].Passed || checks[i].TestEvidence is not { } evidence || freshness[evidence.RunId] == CodingTestFreshness.Current) continue;
                var status = freshness[evidence.RunId] == CodingTestFreshness.Stale ? CodingTestRunStatus.SourceChanged : CodingTestRunStatus.SourceUnavailable;
                var message = Message(status);
                checks[i] = checks[i] with { Passed = false, Evidence = message, TestEvidence = evidence with { Status = status, Message = message } };
            }
        }
        var allPassed = checks.All(c => c.Passed);
        return new(allPassed ? CodingAcceptanceStatus.Passed : CodingAcceptanceStatus.Failed,
            allPassed ? $"Passed all {checks.Count} configured acceptance checks."
                : $"Failed {checks.Count(c => !c.Passed)} of {checks.Count} configured acceptance checks.", checks);
    }

    internal static async Task<CodingAcceptanceCheck> VerifyReportAsync(string conversationId, string repositoryRoot, CodingAcceptanceCommand command,
        CodingTestReportKind kind, string workingDirectory, Func<ShellExecTool.Input, CancellationToken, Task<ShellExecTool.Output>> launchProcess,
        ICodingTestReportArtifacts? artifacts, string? scratchRoot, CancellationToken ct, Guid? invocation = null)
    {
        var runId = invocation ?? Guid.NewGuid();
        var started = DateTimeOffset.UtcNow;
        var cwd = PhysicalPathIdentity.Resolve(workingDirectory);
        var root = PhysicalPathIdentity.Resolve(repositoryRoot);
        if (!CodingTestEvidenceSource.WithinWorkingFolder(cwd, root))
            return FailedBeforeRun("The test command folder must be inside the task workspace.", CodingTestRunStatus.SourceUnavailable);
        var before = await CodingTestEvidenceSource.TryCaptureAsync(repositoryRoot, ct, commandDirectory: cwd).ConfigureAwait(false);
        if (before is null) return FailedBeforeRun(Message(CodingTestRunStatus.SourceUnavailable), CodingTestRunStatus.SourceUnavailable);

        var scratchParent = PhysicalPathIdentity.Resolve(scratchRoot ?? Path.Combine(Path.GetTempPath(), "swarmcore-acceptance-reports"));
        ManagedScratch.Sweep(scratchParent);
        using var scratch = ManagedScratch.Create(scratchParent, "test-report");
        var path = Path.Combine(scratch.Path, kind == CodingTestReportKind.Trx ? "result.trx" : "result.xml");
        var arguments = command.Arguments.Select(argument => argument.Replace(CodingAcceptanceCommand.ReportPathPlaceholder, path, StringComparison.Ordinal)).ToArray();
        started = DateTimeOffset.UtcNow;
        ShellExecTool.Output result;
        try
        {
            result = await launchProcess(new()
            {
                FileName = command.FileName, ArgumentList = arguments, WorkingDirectory = cwd, TimeoutSeconds = command.TimeoutSeconds,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return FailedBeforeRun(Message(CodingTestRunStatus.ProcessFailed), CodingTestRunStatus.ProcessFailed);
        }
        var finished = DateTimeOffset.UtcNow;
        if (result.Refused || result.HostEvidence is not { } launch)
            return FailedBeforeRun("The test command was refused before launch.", CodingTestRunStatus.ProcessFailed);

        byte[]? bytes = null;
        CodingTestReportReader.Report? parsed = null;
        CodingTestRunStatus status;
        if (result.TimedOut) status = CodingTestRunStatus.ProcessFailed;
        else
        {
            var report = await ReadOwnedReportAsync(scratch.Path, path, started, ct).ConfigureAwait(false);
            bytes = report.Bytes;
            if (bytes is null) status = report.Status == CodingTestRunStatus.MissingReport && result.ExitCode != 0
                ? CodingTestRunStatus.ProcessFailed : report.Status;
            else
            {
                parsed = CodingTestReportReader.Read(bytes, kind, root, cwd, launch.Scrub);
                status = parsed.Status;
                if (status == CodingTestRunStatus.Passed && (result.ExitCode != 0
                    || command.RequiredOutput is { } required && !result.Stdout.Contains(required, StringComparison.Ordinal))) status = CodingTestRunStatus.ProcessFailed;
                if (status == CodingTestRunStatus.FailedTests && result.ExitCode == 0) status = CodingTestRunStatus.InconsistentReport;
            }
        }

        var after = await CodingTestEvidenceSource.TryCaptureAsync(repositoryRoot, ct, commandDirectory: cwd).ConfigureAwait(false);
        if (after is null) status = CodingTestRunStatus.SourceUnavailable;
        else if (before != after) status = CodingTestRunStatus.SourceChanged;
        var message = Message(status);
        if (status == CodingTestRunStatus.ProcessFailed && result.TimedOut) message = "The test process timed out.";
        var sensitiveReport = bytes is not null && parsed?.Status is not (null or CodingTestRunStatus.InvalidReport)
            && ContainsDetectedCredentials(bytes, launch.Scrub);
        var details = sensitiveReport ? (parsed?.Failures ?? []).Select(failure => new CodingTestFailure(
            "Test", failure.Kind, "Failure details withheld because the report includes a credential field.", null, null)).ToArray()
            : parsed?.Failures ?? [];
        var evidence = new CodingTestEvidence(runId, kind, status, message, started, finished)
        {
            Counts = parsed?.Counts, Duration = parsed?.Duration, Failures = details,
            Source = before, SourceAfter = after,
            Command = new(BoundField(launch.Scrub(command.FileName), 512), command.Arguments.Select(argument => BoundField(launch.Scrub(argument), 640)).ToArray(),
                BoundField(launch.Scrub(launch.WorkingDirectory), 1024), launch.EnvironmentFingerprint),
            RawReportSha256 = bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes)),
        };
        if (bytes is not null && artifacts is not null && parsed?.Status is not (null or CodingTestRunStatus.InvalidReport) && !sensitiveReport)
        {
            try { evidence = evidence with { ReportArtifactId = await artifacts.RetainAsync(conversationId, evidence, bytes, ct).ConfigureAwait(false) }; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { /* Optional local copy could not be retained. */ }
        }
        // A runner may echo the report, including opaque values the command scrubber never received.
        if (artifacts is not null && !sensitiveReport && (!string.IsNullOrWhiteSpace(result.Stdout) || !string.IsNullOrWhiteSpace(result.Stderr)))
        {
            var output = Encoding.UTF8.GetBytes(Bound("stdout:\n" + result.Stdout + "\nstderr:\n" + result.Stderr));
            evidence = evidence with { CommandOutputSha256 = Convert.ToHexString(SHA256.HashData(output)) };
            try { evidence = evidence with { CommandOutputArtifactId = await artifacts.RetainOutputAsync(conversationId, evidence, output, ct).ConfigureAwait(false) }; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { /* Optional local copy could not be retained. */ }
        }
        return new(launch.Scrub(command.Name), status == CodingTestRunStatus.Passed, result.ExitCode, result.TimedOut, message) { TestEvidence = evidence };

        CodingAcceptanceCheck FailedBeforeRun(string reason, CodingTestRunStatus outcome) => new(
            CredentialPatterns.Scrub(command.Name, "[redacted]"), false, null, false, reason)
        {
            TestEvidence = new(runId, kind, outcome, reason, started, DateTimeOffset.UtcNow),
        };
    }

    private static bool ContainsDetectedCredentials(byte[] bytes, Func<string, string> scrub)
    {
        // Validate decoded XML text/attributes too, so XML escapes and UTF-16 don't conceal a recognized credential.
        using var source = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = CodingTestReportReader.MaxReportBytes });
        var scope = new Stack<bool>();
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.EndElement) { scope.Pop(); continue; }
            var sensitiveOwner = scope.TryPeek(out var parentSensitive) && parentSensitive;
            if (reader.NodeType == XmlNodeType.Element)
            {
                var key = reader.LocalName is "property" or "setting" or "param" or "add"
                    ? reader.GetAttribute("name") ?? reader.GetAttribute("key") : null;
                var sensitive = sensitiveOwner || CredentialPatterns.IsCredentialProperty(reader.LocalName)
                    || key is not null && CredentialPatterns.IsCredentialProperty(key);
                if (!reader.IsEmptyElement) scope.Push(sensitive);
                while (reader.MoveToNextAttribute())
                {
                    if (scrub(reader.Value) != reader.Value || (CredentialPatterns.IsCredentialProperty(reader.LocalName)
                        || sensitive && reader.LocalName is not ("name" or "key" or "type")) && IsLiteralCredential(reader.Value)) return true;
                }
                reader.MoveToElement();
            }
            else if (reader.HasValue && (scrub(reader.Value) != reader.Value || sensitiveOwner && IsLiteralCredential(reader.Value))) return true;
        }
        return false;

        static bool IsLiteralCredential(string text) => !string.IsNullOrWhiteSpace(CredentialPatterns.BlankSecretReferences(text));
    }

    private static async Task<(byte[]? Bytes, CodingTestRunStatus Status)> ReadOwnedReportAsync(string directory, string path,
        DateTimeOffset started, CancellationToken ct)
    {
        try
        {
            var file = new FileInfo(path);
            var attributes = file.Attributes;
            if (attributes == (FileAttributes)(-1)) return (null, CodingTestRunStatus.MissingReport);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0
                || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0
                || !string.Equals(PhysicalPathIdentity.Resolve(path), path, StringComparison.Ordinal)) return (null, CodingTestRunStatus.InvalidReport);
            if (file.Length is 0 or > CodingTestReportReader.MaxReportBytes || file.LastWriteTimeUtc < started.UtcDateTime)
                return (null, CodingTestRunStatus.InvalidReport);
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 16 * 1024, FileOptions.Asynchronous);
            if (OperatingSystem.IsWindows() && (!WindowsFileIdentity.HasOneLink(input.SafeFileHandle)
                || !string.Equals(WindowsFileIdentity.TryCanonicalize(input.SafeFileHandle), path, StringComparison.OrdinalIgnoreCase)))
                return (null, CodingTestRunStatus.InvalidReport);
            if (input.Length is 0 or > CodingTestReportReader.MaxReportBytes) return (null, CodingTestRunStatus.InvalidReport);
            var bytes = new byte[(int)input.Length];
            await input.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            if (input.Length != bytes.Length) return (null, CodingTestRunStatus.InvalidReport);
            return (bytes, CodingTestRunStatus.Passed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, CodingTestRunStatus.InvalidReport); }
    }

    private static string Message(CodingTestRunStatus status) => status switch
    {
        CodingTestRunStatus.Passed => "The test run passed.",
        CodingTestRunStatus.FailedTests => "The report contains failed tests.",
        CodingTestRunStatus.NoTests => "No tests executed. Check discovery and filters.",
        CodingTestRunStatus.ProcessFailed => "The test process did not complete successfully.",
        CodingTestRunStatus.MissingReport => "The test command did not write the expected report.",
        CodingTestRunStatus.InvalidReport => "The test report is malformed, stale, oversized or unreadable.",
        CodingTestRunStatus.InconsistentReport => "The test report contains conflicting counters or unsupported results.",
        CodingTestRunStatus.SourceUnavailable => "The checkout source could not be verified. Use an available Git checkout.",
        CodingTestRunStatus.SourceChanged => "The checkout changed during verification. Run the checks again.",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    private static string BoundField(string value, int max) => value.Length <= max ? value : value[..max] + "…";

    private static string Bound(string evidence) => evidence.Length <= 12_000 ? evidence
        : evidence[..6000] + "\n[Middle of verification output omitted]\n" + evidence[^6000..];
}
