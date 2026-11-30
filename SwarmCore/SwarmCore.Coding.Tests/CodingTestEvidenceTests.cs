using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Routing;
using SwarmCore.Missions;
using SwarmCore.Testing;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed class CodingTestEvidenceTests
{
    private const string Passing = """
        <testsuites name="pytest tests"><testsuite tests="1" failures="0" errors="0" skipped="0" time="0.125">
        <testcase classname="test_fixture" name="test_true" time="0.110"/>
        </testsuite></testsuites>
        """;

    private const string Trx = """
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Times creation="2026-10-17T15:48:33.304Z" queuing="2026-10-17T15:48:33.304Z" start="2026-10-17T15:48:33.304Z" finish="2026-10-17T15:48:33.424Z" />
          <Results>
            <UnitTestResult executionId="e2b767fb-65ec-4d92-a239-0e178dd08365" testName="Fixture.Tests.Pass" duration="00:00:00.0032913" outcome="Passed" />
            <UnitTestResult executionId="5a118c2e-392e-4315-ba91-ed8e2b1478c5" testName="Fixture.Tests.Skip" duration="00:00:00" outcome="NotExecuted" />
          </Results>
          <ResultSummary outcome="Completed"><Counters total="2" executed="1" passed="1" failed="0" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" /></ResultSummary>
        </TestRun>
        """;

    [Fact]
    public void Trx_uses_results_and_summary_and_preserves_vstest_skip_semantics()
    {
        var parsed = Parse(Trx, CodingTestReportKind.Trx);
        Assert.Equal(CodingTestRunStatus.Passed, parsed.Status);
        Assert.Equal(new CodingTestCounts(2, 1, 1, 0, 0, 1), parsed.Counts);
        Assert.Equal(TimeSpan.FromMilliseconds(120), parsed.Duration);
        Assert.Equal(CodingTestRunStatus.InconsistentReport, Parse(Trx.Replace("executed=\"1\"", "executed=\"2\""), CodingTestReportKind.Trx).Status);
        Assert.Equal(CodingTestRunStatus.ProcessFailed, Parse(Trx.Replace("aborted=\"0\"", "aborted=\"1\""), CodingTestReportKind.Trx).Status);
        Assert.Equal(CodingTestRunStatus.InconsistentReport, Parse(Trx.Replace("outcome=\"NotExecuted\"", "outcome=\"Passed\""), CodingTestReportKind.Trx).Status);
    }

    [Theory]
    [InlineData("Passed", CodingTestRunStatus.Passed)]
    [InlineData("Aborted", CodingTestRunStatus.ProcessFailed)]
    [InlineData("Error", CodingTestRunStatus.ProcessFailed)]
    [InlineData("Pending", CodingTestRunStatus.ProcessFailed)]
    [InlineData("Failed", CodingTestRunStatus.InconsistentReport)]
    [InlineData("NotExecuted", CodingTestRunStatus.InconsistentReport)]
    public void Trx_parent_outcomes_must_agree_with_complete_child_results(string parent, CodingTestRunStatus status)
    {
        var xml = $"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results><UnitTestResult testName="Parent" outcome="{parent}">
                <InnerResults><UnitTestResult testName="Row" outcome="Passed" /></InnerResults>
              </UnitTestResult></Results>
              <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary>
            </TestRun>
            """;
        Assert.Equal(status, Parse(xml, CodingTestReportKind.Trx).Status);
    }

    [Fact]
    public void Pytest_call_failure_and_teardown_error_are_counted_for_the_same_test()
    {
        var parsed = Parse("""
            <testsuites name="pytest tests">
              <testsuite name="pytest" errors="1" failures="1" skipped="1" tests="3" time="0.344">
                <testcase classname="test_fixture" name="test_pass" time="0.100"/>
                <testcase classname="test_fixture" name="test_skip" time="0.020"><skipped type="pytest.skip" message="fixture skip">test_fixture.py:3: fixture skip</skipped></testcase>
                <testcase classname="test_fixture" name="test_twice" time="0.055"><failure message="intentional failure">test_fixture.py:7: AssertionError</failure></testcase>
                <testcase classname="test_fixture" name="test_twice" time="0.042"><error message="failed on teardown">test_fixture.py:5: RuntimeError</error></testcase>
              </testsuite>
            </testsuites>
            """);
        Assert.Equal(CodingTestRunStatus.FailedTests, parsed.Status);
        Assert.Equal(new CodingTestCounts(3, 2, 1, 1, 1, 1), parsed.Counts);
        Assert.Collection(parsed.Failures, x =>
        {
            Assert.Equal("test_fixture.py", x.File);
            Assert.Equal(7, x.Line);
            Assert.Equal("intentional failure", x.Message);
        }, x => Assert.Equal(CodingTestFailureKind.Error, x.Kind));
    }

    [Fact]
    public void Node_22_nested_suite_counters_cover_children_while_root_diagnostics_cover_leaf_tests()
    {
        var xml = """
            <testsuites>
              <testsuite name="outer" time="0.001293" disabled="0" errors="0" tests="2" failures="1" skipped="2" hostname="fixture">
                <testsuite name="inner" time="0.000930" disabled="0" errors="0" tests="2" failures="1" skipped="0" hostname="fixture">
                  <testcase name="pass" time="0.000368" classname="test"/>
                  <testcase name="fail" time="0.000099" classname="test" failure="fixture failed">
                    <failure type="testCodeFailure" message="fixture failed">
                  at TestContext.&lt;anonymous&gt; (fixture.cjs:2:90)
                    </failure>
                  </testcase>
                </testsuite>
                <testcase name="skip" time="0.000097" classname="test"><skipped type="skipped" message="true"/></testcase>
              </testsuite>
              <testcase name="todo" time="0.000044" classname="test"><skipped type="todo" message="true"/></testcase>
              <testcase name="outside" time="0.000101" classname="test"/>
              <!-- tests 5 -->
              <!-- suites 2 -->
              <!-- pass 2 -->
              <!-- fail 1 -->
              <!-- cancelled 0 -->
              <!-- skipped 1 -->
              <!-- todo 1 -->
              <!-- duration_ms 55.4924 -->
            </testsuites>
            """;
        var parsed = Parse(xml);
        Assert.Equal(CodingTestRunStatus.FailedTests, parsed.Status);
        Assert.Equal(new CodingTestCounts(5, 3, 2, 1, 0, 2), parsed.Counts);
        var failure = Assert.Single(parsed.Failures);
        Assert.Equal("fixture.cjs", failure.File);
        Assert.Equal(2, failure.Line);
        Assert.Equal(CodingTestRunStatus.InconsistentReport, Parse(xml.Replace("<!-- pass 2 -->", "<!-- pass 3 -->")).Status);
    }

    [Theory]
    [InlineData("<testsuites><testsuite tests=\"0\"/></testsuites>", CodingTestRunStatus.NoTests)]
    [InlineData("<testsuite tests=\"1\" skipped=\"1\"><testcase name=\"skip\"><skipped/></testcase></testsuite>", CodingTestRunStatus.NoTests)]
    [InlineData("<testsuite tests=\"1\" errors=\"1\"><testcase name=\"setup\"><error message=\"setup failed\"/></testcase></testsuite>", CodingTestRunStatus.ProcessFailed)]
    [InlineData("<testsuite tests=\"1\"/>", CodingTestRunStatus.InconsistentReport)]
    [InlineData("<testsuite tests=\"2\"><testcase name=\"only\"/></testsuite>", CodingTestRunStatus.InconsistentReport)]
    [InlineData("<testsuite><testcase name=\"only\"><flakyFailure/></testcase></testsuite>", CodingTestRunStatus.InconsistentReport)]
    [InlineData("<testsuite>", CodingTestRunStatus.InvalidReport)]
    [InlineData("<!DOCTYPE testsuite [<!ENTITY external SYSTEM 'file:///outside'>]><testsuite>&external;</testsuite>", CodingTestRunStatus.InvalidReport)]
    public void No_tests_incomplete_and_unsafe_reports_never_pass(string xml, CodingTestRunStatus status) => Assert.Equal(status, Parse(xml).Status);

    [Fact]
    public void Report_locations_remain_workspace_relative_and_failure_text_is_scrubbed()
    {
        var parsed = Parse("""
            <testsuite tests="1" failures="1"><testcase name="X" file="../../outside.cs" line="2">
            <failure message="token=known-fixture-value"/><system-out>arbitrary output omitted</system-out>
            </testcase></testsuite>
            """, scrub: text => text.Replace("known-fixture-value", "[redacted]", StringComparison.Ordinal));
        var item = Assert.Single(parsed.Failures);
        Assert.Null(item.File);
        Assert.Null(item.Line);
        Assert.Equal("token=[redacted]", item.Message);
    }

    [GitFact]
    public async Task Configured_runner_uses_fresh_results_and_stales_same_size_same_time_source_edits()
    {
        using var fixture = new Fixture();
        var first = await fixture.RunAsync();
        var firstEvidence = Assert.IsType<CodingTestEvidence>(Assert.Single(first.Checks).TestEvidence);
        Assert.True(first.Status == CodingAcceptanceStatus.Passed, firstEvidence.Message);
        Assert.Equal(new CodingTestCounts(1, 1, 1, 0, 0, 0), firstEvidence.Counts);
        Assert.Equal(firstEvidence.Source, firstEvidence.SourceAfter);
        Assert.NotNull(firstEvidence.Source?.Revision);
        Assert.Equal(64, firstEvidence.Command?.EnvironmentFingerprint.Length);
        Assert.Contains(CodingAcceptanceCommand.ReportPathPlaceholder, firstEvidence.Command!.Arguments);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(fixture.ResultFile))), firstEvidence.RawReportSha256);
        Assert.Equal(CodingTestFreshness.Current, (await fixture.FreshnessAsync(firstEvidence))[firstEvidence.RunId]);

        fixture.EditAndRestoreTimestamp();
        Assert.Equal(CodingTestFreshness.Stale, (await fixture.FreshnessAsync(firstEvidence))[firstEvidence.RunId]);
        var second = await fixture.RunAsync("missing");
        var secondEvidence = Assert.IsType<CodingTestEvidence>(Assert.Single(second.Checks).TestEvidence);
        Assert.NotEqual(firstEvidence.RunId, secondEvidence.RunId);
        Assert.Equal(CodingTestRunStatus.MissingReport, secondEvidence.Status);
        Assert.Equal(CodingAcceptanceStatus.Failed, second.Status);
        Assert.Null(secondEvidence.RawReportSha256);
        Assert.Empty(Directory.EnumerateDirectories(fixture.Scratch));
    }

    [GitFact]
    public async Task Configured_runner_holds_source_edited_by_the_test_or_a_later_plain_command()
    {
        using var fixture = new Fixture();
        var changed = await fixture.RunAsync("edit");
        var during = Assert.IsType<CodingTestEvidence>(Assert.Single(changed.Checks).TestEvidence);
        Assert.NotEqual(during.Source, during.SourceAfter);
        Assert.Equal(CodingTestRunStatus.SourceChanged, during.Status);
        Assert.Equal(CodingTestFreshness.Stale, (await fixture.FreshnessAsync(during))[during.RunId]);
        var after = await fixture.RunAsync("pass", followWithEdit: true);
        Assert.Equal(CodingAcceptanceStatus.Failed, after.Status);
        Assert.Equal(CodingTestRunStatus.SourceChanged, after.Checks[0].TestEvidence?.Status);
        Assert.True(after.Checks[1].Passed);
        Assert.Null(after.Checks[1].TestEvidence);
    }

    [GitFact]
    public async Task Source_changed_after_first_file_read_and_same_timestamp_cannot_be_certified()
    {
        using var fixture = new Fixture();
        var seen = false;
        var snapshot = await CodingTestEvidenceSource.TryCaptureAsync(fixture.Repo, CancellationToken.None, file =>
        {
            if (!string.Equals(file, "a.txt", StringComparison.Ordinal)) return;
            fixture.EditAndRestoreTimestamp();
            seen = true;
        });
        Assert.True(seen);
        Assert.Null(snapshot);
    }

    [GitFact]
    public async Task Shell_exit_zero_with_a_report_of_zero_tests_does_not_satisfy_acceptance()
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.ResultFile, "<testsuite tests=\"0\" />");
        var result = await fixture.RunAsync();
        var check = Assert.Single(result.Checks);
        Assert.Equal(0, check.ExitCode);
        Assert.False(check.Passed);
        Assert.Equal(CodingTestRunStatus.NoTests, check.TestEvidence?.Status);
    }

    [GitFact]
    public async Task External_git_ignore_controls_source_scope_and_is_an_exact_file_watch_target()
    {
        using var fixture = new Fixture();
        var ignore = fixture.ExternalIgnore;
        await File.WriteAllTextAsync(ignore, "noise.bin\n");
        TestGit.RunChecked(fixture.Repo, "config", "core.excludesFile", ignore);
        var noise = Path.Combine(fixture.Repo, "noise.bin");
        await File.WriteAllTextAsync(noise, "ignored content");
        var result = await fixture.RunAsync();
        var evidence = Assert.IsType<CodingTestEvidence>(Assert.Single(result.Checks).TestEvidence);
        Assert.Equal(CodingTestRunStatus.Passed, evidence.Status);
        await File.WriteAllTextAsync(noise, "edited ignored content");
        Assert.Equal(CodingTestFreshness.Current, (await fixture.FreshnessAsync(evidence))[evidence.RunId]);

        var watch = await CodingTestEvidenceSource.ReadWatchRootsAsync(fixture.Repo);
        Assert.Contains(new CodingTestWatchTarget(PhysicalPathIdentity.Resolve(ignore), IsDirectory: false), watch);
        Assert.DoesNotContain(watch, target => target.IsDirectory && target.Path == Path.GetDirectoryName(ignore));

        var time = File.GetLastWriteTimeUtc(ignore);
        await File.WriteAllTextAsync(ignore, "other.bin\n");
        File.SetLastWriteTimeUtc(ignore, time);
        Assert.Equal(CodingTestFreshness.Stale, (await fixture.FreshnessAsync(evidence))[evidence.RunId]);
    }

    [GitFact]
    public async Task Missing_and_empty_external_git_includes_are_exact_file_watch_targets()
    {
        using var fixture = new Fixture();
        var outside = Path.GetDirectoryName(fixture.Repo)!;
        var missing = Path.Combine(outside, "include.cfg");
        var empty = Path.Combine(outside, "empty.cfg");
        var inactive = Path.Combine(outside, "inactive.cfg");
        await File.WriteAllTextAsync(empty, "");
        TestGit.RunChecked(fixture.Repo, "config", "--local", "--add", "include.path", "../../include.cfg");
        TestGit.RunChecked(fixture.Repo, "config", "--local", "--add", "include.path", "../../empty.cfg");
        TestGit.RunChecked(fixture.Repo, "config", "--local", "--add", "includeIf.gitdir:./different-checkout/.path", "../../inactive.cfg");
        await File.WriteAllTextAsync(fixture.ExternalIgnore, "noise.bin\n");
        await File.WriteAllTextAsync(Path.Combine(fixture.Repo, "noise.bin"), "untracked content");

        var evidence = Assert.IsType<CodingTestEvidence>(Assert.Single((await fixture.RunAsync()).Checks).TestEvidence);
        Assert.Equal(CodingTestRunStatus.Passed, evidence.Status);
        var watch = await CodingTestEvidenceSource.ReadWatchRootsAsync(fixture.Repo);
        Assert.Contains(new CodingTestWatchTarget(PhysicalPathIdentity.Resolve(missing), IsDirectory: false), watch);
        Assert.Contains(new CodingTestWatchTarget(PhysicalPathIdentity.Resolve(empty), IsDirectory: false), watch);
        Assert.Contains(new CodingTestWatchTarget(PhysicalPathIdentity.Resolve(inactive), IsDirectory: false), watch);
        Assert.DoesNotContain(watch, item => item.IsDirectory && item.Path == outside);

        TestGit.RunChecked(fixture.Repo, "config", "--file", missing, "core.excludesFile", fixture.ExternalIgnore);
        Assert.Equal(CodingTestFreshness.Stale, (await fixture.FreshnessAsync(evidence))[evidence.RunId]);
    }

    [GitFact]
    public async Task Working_directory_must_be_a_physical_subdirectory_of_the_same_checkout()
    {
        using var fixture = new Fixture();
        fixture.CreateCommandFolder("normal", embeddedCheckout: false);
        fixture.CreateCommandFolder("embedded", embeddedCheckout: true);
        await File.WriteAllTextAsync(Path.Combine(fixture.Repo, ".gitignore"), "embedded/\n");

        var accepted = await fixture.RunAsync(workingDirectory: "normal");
        Assert.Equal(CodingAcceptanceStatus.Passed, accepted.Status);
        var held = await fixture.RunAsync(workingDirectory: "embedded");
        var check = Assert.Single(held.Checks);
        Assert.Equal(CodingTestRunStatus.SourceUnavailable, check.TestEvidence?.Status);
        Assert.Null(check.ExitCode);
        Assert.Null(check.TestEvidence?.Command);

        var parent = Path.GetDirectoryName(fixture.Repo)!;
        Assert.False(CodingTestEvidenceSource.WithinWorkingFolder(Path.Combine(parent, "Checkout", "normal"), fixture.Repo));
    }

    [GitFact]
    public async Task Sensitive_xml_field_values_prevent_raw_report_retention()
    {
        using var fixture = new Fixture();
        const string sensitive = """
            <testsuite tests="1"><properties><property name="password" value="opaque-fixture-report" /></properties>
            <testcase name="X"/></testsuite>
            """;
        var sink = new RecordingArtifacts();
        await File.WriteAllTextAsync(fixture.ResultFile, sensitive);
        var evidence = Assert.IsType<CodingTestEvidence>(Assert.Single((await fixture.RunAsync("echo-report", artifacts: sink)).Checks).TestEvidence);
        Assert.Equal(CodingTestRunStatus.Passed, evidence.Status);
        Assert.NotNull(evidence.RawReportSha256);
        Assert.Null(evidence.ReportArtifactId);
        Assert.Null(evidence.CommandOutputArtifactId);
        Assert.Null(evidence.CommandOutputSha256);
        Assert.Null(sink.Raw);
        Assert.Null(sink.Output);

        await File.WriteAllTextAsync(fixture.ResultFile, sensitive.Replace("<property name=\"password\" value=\"opaque-fixture-report\" />",
            "<apiKey><![CDATA[opaque-fixture-report]]></apiKey>", StringComparison.Ordinal));
        var namedElement = Assert.IsType<CodingTestEvidence>(Assert.Single((await fixture.RunAsync(artifacts: sink)).Checks).TestEvidence);
        Assert.Null(namedElement.ReportArtifactId);
        Assert.Null(sink.Raw);

        await File.WriteAllTextAsync(fixture.ResultFile, """
            <testsuite tests="1" failures="1"><testcase name="X"><failure><password>opaque-fixture-report</password></failure></testcase></testsuite>
            """);
        var sensitiveFailure = Assert.IsType<CodingTestEvidence>(Assert.Single((await fixture.RunAsync(artifacts: sink)).Checks).TestEvidence);
        Assert.Null(sensitiveFailure.ReportArtifactId);
        Assert.DoesNotContain("opaque-fixture-report", Assert.Single(sensitiveFailure.Failures).Message);

        await File.WriteAllTextAsync(fixture.ResultFile, sensitive.Replace("opaque-fixture-report", "{{secret:fixture}}", StringComparison.Ordinal));
        var reference = Assert.IsType<CodingTestEvidence>(Assert.Single((await fixture.RunAsync(artifacts: sink)).Checks).TestEvidence);
        Assert.NotNull(reference.ReportArtifactId);
        Assert.NotNull(sink.Raw);
    }

    [GitFact]
    public async Task Paired_credential_argument_is_redacted_from_metadata_and_private_output_after_process_failure()
    {
        using var fixture = new Fixture();
        var sink = new RecordingArtifacts();
        const string sentinel = "opaque-fixture-cli";
        var result = await fixture.RunAsync("fail-output", artifacts: sink, extraArguments: ["--password", sentinel]);
        var check = Assert.Single(result.Checks);
        var evidence = Assert.IsType<CodingTestEvidence>(check.TestEvidence);
        Assert.Equal(CodingTestRunStatus.ProcessFailed, evidence.Status);
        Assert.Equal(9, check.ExitCode);
        Assert.Null(evidence.ReportArtifactId);
        Assert.DoesNotContain("process fixture", check.Evidence);
        Assert.DoesNotContain(evidence.Command!.Arguments, argument => argument.Contains(sentinel, StringComparison.Ordinal));
        Assert.Contains("--password", evidence.Command.Arguments);
        Assert.Contains("[redacted]", evidence.Command.Arguments);
        var output = Encoding.UTF8.GetString(Assert.IsType<byte[]>(sink.Output));
        Assert.Contains("stdout:\n", output);
        Assert.Contains("process fixture", output);
        Assert.Contains("stderr:\n", output);
        Assert.Contains("fixture diagnostic", output[(output.IndexOf("stderr:\n", StringComparison.Ordinal) + "stderr:\n".Length)..]);
        Assert.Contains("[redacted]", output);
        Assert.DoesNotContain(sentinel, output);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(sink.Output!)), evidence.CommandOutputSha256);
        Assert.Equal(evidence.RunId.ToString("N"), evidence.CommandOutputArtifactId);
    }

    [Fact]
    public void Structured_report_configuration_requires_a_single_owned_argument()
    {
        var command = new CodingAcceptanceCommand { Name = "Tests", FileName = "runner", ReportKind = CodingTestReportKind.Trx };
        Assert.NotNull(command.ValidationError());
        Assert.NotNull((command with { Arguments = ["{reportPath}{reportPath}"] }).ValidationError());
        Assert.NotNull((command with { Arguments = ["{reportPath}", "{reportPath}"] }).ValidationError());
        Assert.Null((command with { Arguments = ["--logger", "trx;LogFileName={reportPath}"] }).ValidationError());
        Assert.Null((command with { ReportKind = null }).ValidationError());
    }

    private static CodingTestReportReader.Report Parse(string xml, CodingTestReportKind kind = CodingTestReportKind.JUnit, Func<string, string>? scrub = null)
    {
        using var directory = TestTempDirectory.Create("test-report-parser");
        return CodingTestReportReader.Read(Encoding.UTF8.GetBytes(xml), kind, directory.Path, directory.Path, scrub ?? (value => value));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TestTempDirectory _directory = TestTempDirectory.Create("acceptance-test-run");
        private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
        public string Repo { get; }
        public string Scratch => _directory.Combine("scratch");
        public string ExternalIgnore => _directory.Combine("global-ignore");
        public string ResultFile => Path.Combine(Repo, "result-fixture.xml");

        public Fixture()
        {
            Repo = Directory.CreateDirectory(_directory.Combine("checkout")).FullName;
            TestGit.InitRepository(Repo);
            File.WriteAllText(Path.Combine(Repo, "a.txt"), "first");
            File.WriteAllText(ResultFile, Passing);
            File.WriteAllText(Path.Combine(Repo, "run-check.cmd"), """
                @echo off
                if "%~2"=="missing" exit /b 0
                if "%~2"=="fail-output" (
                  echo process fixture %~4
                  echo fixture diagnostic 1>&2
                  exit /b 9
                )
                if "%~2"=="echo-report" (
                  type result-fixture.xml
                  type result-fixture.xml 1>&2
                )
                if "%~2"=="edit" echo edit>>a.txt
                if "%~2"=="plain" (
                  echo later>>a.txt
                  exit /b 0
                )
                type result-fixture.xml > "%~1"
                """);
            File.WriteAllText(Path.Combine(Repo, "run-check.sh"), """
                case "$2" in
                  missing) exit 0;;
                  fail-output) printf 'process fixture %s\n' "$4"; printf 'fixture diagnostic\n' >&2; exit 9;;
                  echo-report) cat result-fixture.xml; cat result-fixture.xml >&2;;
                  edit) printf edit >> a.txt;;
                  plain) printf later >> a.txt; exit 0;;
                esac
                cat result-fixture.xml > "$1"
                """);
            TestGit.RunChecked(Repo, "add", ".");
            TestGit.RunChecked(Repo, "commit", "-qm", "Fixture");
        }

        public void EditAndRestoreTimestamp()
        {
            var source = Path.Combine(Repo, "a.txt");
            var before = File.GetLastWriteTimeUtc(source);
            File.WriteAllText(source, "other");
            File.SetLastWriteTimeUtc(source, before);
        }

        public void CreateCommandFolder(string name, bool embeddedCheckout)
        {
            var cwd = Directory.CreateDirectory(Path.Combine(Repo, name)).FullName;
            if (embeddedCheckout) TestGit.InitRepository(cwd);
            foreach (var file in new[] { "run-check.cmd", "run-check.sh", "result-fixture.xml" }) File.Copy(Path.Combine(Repo, file), Path.Combine(cwd, file));
        }

        public Task<CodingAcceptanceResult> RunAsync(string mode = "pass", bool followWithEdit = false,
            string? workingDirectory = null, ICodingTestReportArtifacts? artifacts = null, IReadOnlyList<string>? extraArguments = null)
        {
            var options = Options.Create(new CodingOptions());
            var sandbox = new SandboxPathResolver(Options.Create(new SandboxOptions { Root = Repo }));
            var runner = new CodingCommandAcceptanceVerifier(new ShellExecTool(sandbox, _services), options, artifacts, scratchRoot: Scratch);
            var command = Command(mode) with { WorkingDirectory = workingDirectory };
            if (extraArguments is not null) command.Arguments.AddRange(extraArguments);
            return runner.VerifyAsync(new("fixture", Repo, "", "", new("API", "test", "test"))
            {
                Commands = followWithEdit ? [command, Command("plain")] : [command],
            });
        }

        private static CodingAcceptanceCommand Command(string mode)
        {
            var command = new CodingAcceptanceCommand
            {
                Name = "Fixture", FileName = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh",
                ReportKind = mode == "plain" ? null : CodingTestReportKind.JUnit, TimeoutSeconds = 10,
            };
            var destination = mode == "plain" ? "unused" : CodingAcceptanceCommand.ReportPathPlaceholder;
            return command with { Arguments = OperatingSystem.IsWindows() ? ["/d", "/c", "run-check.cmd", destination, mode] : ["run-check.sh", destination, mode] };
        }

        public void Dispose() { _services.Dispose(); _directory.Dispose(); }

        public Task<IReadOnlyDictionary<Guid, CodingTestFreshness>> FreshnessAsync(CodingTestEvidence evidence)
            => CodingTestEvidenceSource.CheckFreshnessAsync(Repo, [evidence]);
    }

    private sealed class RecordingArtifacts : ICodingTestReportArtifacts
    {
        public byte[]? Raw { get; private set; }
        public byte[]? Output { get; private set; }

        public Task<string?> RetainAsync(string conversationId, CodingTestEvidence evidence, ReadOnlyMemory<byte> report, CancellationToken ct)
        {
            Raw = report.ToArray();
            return Task.FromResult<string?>(evidence.RunId.ToString("N"));
        }

        public Task<string?> RetainOutputAsync(string conversationId, CodingTestEvidence evidence, ReadOnlyMemory<byte> output, CancellationToken ct)
        {
            Output = output.ToArray();
            return Task.FromResult<string?>(evidence.RunId.ToString("N"));
        }
    }
}
