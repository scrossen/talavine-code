using System.Security.Cryptography;
using System.Text;
using SwarmCore.Coding;
using SwarmCore.Coding.Routing;

namespace SwarmCode.Hosting.Tests;

public sealed class TestReportAttachmentTests : TempDirTest
{
    private static readonly byte[] Report = Encoding.UTF8.GetBytes("<testsuite><system-out>raw-fixture-only</system-out><testcase name=\"example\" /></testsuite>");

    [Fact]
    public async Task Raw_result_round_trips_with_its_task_and_digest_and_cannot_reappear_after_deletion()
    {
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(Tmp, "Fixture");
        var other = await catalog.CreateAsync(Tmp, "Other task");
        var owners = new FileTaskOwnership(Paths);
        var store = new AttachmentStore(Paths);
        var artifactSink = (ICodingTestReportArtifacts)store;
        var jobs = new FileConversationJobStore(Paths);
        var evidence = NewEvidence();
        var output = Encoding.UTF8.GetBytes("stdout:\nraw-fixture-command-output\nstderr:\nfixture error");

        using (var owner = owners.Acquire(task.Id))
        using (owners.Bind(owner))
        {
            var artifactId = await artifactSink.RetainAsync(task.Id, evidence, Report, default);
            Assert.Equal(evidence.RunId.ToString("N"), artifactId);
            evidence = evidence with { ReportArtifactId = artifactId, CommandOutputSha256 = Convert.ToHexString(SHA256.HashData(output)) };
            var outputId = await artifactSink.RetainOutputAsync(task.Id, evidence, output, default);
            Assert.Equal(evidence.RunId.ToString("N"), outputId);
            evidence = evidence with { CommandOutputArtifactId = outputId };
            jobs.Save(task.Id, new() { Acceptance = new(CodingAcceptanceStatus.Passed, "Checked", [new("Check", true, 0, false, "Passed") { TestEvidence = evidence }]) });
        }

        var saved = Assert.IsType<CodingTestEvidence>(Assert.Single(jobs.Load(task.Id)!.Acceptance!.Checks).TestEvidence);
        var job = File.ReadAllText(Path.Combine(Paths.SessionsDirectory, "jobs", task.Id + ".json"));
        Assert.Contains(saved.RawReportSha256!, job);
        Assert.DoesNotContain("raw-fixture-only", job);
        Assert.DoesNotContain(Convert.ToBase64String(Report), job);
        Assert.Contains(saved.CommandOutputSha256!, job);
        Assert.DoesNotContain("raw-fixture-command-output", job);
        Assert.DoesNotContain(Convert.ToBase64String(output), job);
        Assert.Equal(Report, await store.ReadTestReportAsync(task.Id, saved, default));
        Assert.Equal(output, await store.ReadTestCommandOutputAsync(task.Id, saved, default));
        Assert.Null(await store.ReadTestReportAsync(other.Id, saved, default));
        Assert.Null(await store.ReadTestCommandOutputAsync(other.Id, saved, default));
        Assert.Null(await store.ReadTestReportAsync(task.Id, saved with { RawReportSha256 = new string('0', 64) }, default));
        Assert.Null(await store.ReadTestCommandOutputAsync(task.Id, saved with { CommandOutputSha256 = new string('0', 64) }, default));
        Assert.Null(await store.ReadTestReportAsync(task.Id, saved with { ReportArtifactId = "../foreign" }, default));

        using (owners.Acquire(task.Id))
        {
            await Assert.ThrowsAsync<TaskOwnedElsewhereException>(() => artifactSink.RetainAsync(task.Id, NewEvidence(), Report, default));
            await Assert.ThrowsAsync<TaskOwnedElsewhereException>(() => catalog.DeleteAsync(task.Id));
        }
        await catalog.DeleteAsync(task.Id);
        Assert.Null(await store.ReadTestReportAsync(task.Id, saved, default));
        Assert.Null(await store.ReadTestCommandOutputAsync(task.Id, saved, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => artifactSink.RetainAsync(task.Id, NewEvidence(), Report, default));
        await catalog.FinishDeletedTaskCleanupAsync(task.Id);
        Assert.False(Directory.Exists(Path.Combine(Paths.SessionsDirectory, "attachments", task.Id)));
        Assert.Null(jobs.Load(task.Id));
    }

    [Fact]
    public async Task Report_attachment_retention_is_bounded_and_expired_content_is_unavailable()
    {
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(Tmp, "Fixture");
        var store = new AttachmentStore(Paths);
        var sink = (ICodingTestReportArtifacts)store;
        var owners = new FileTaskOwnership(Paths);
        using var owner = owners.Acquire(task.Id);
        using var scope = owners.Bind(owner);
        var folder = Path.Combine(Paths.SessionsDirectory, "attachments", task.Id, "test-reports");
        var previous = DateTime.UtcNow.AddMinutes(-30);
        CodingTestEvidence? first = null;
        CodingTestEvidence? last = null;
        for (var i = 0; i < 14; i++)
        {
            var next = NewEvidence();
            var artifactId = await sink.RetainAsync(task.Id, next, Report, default);
            Assert.NotNull(artifactId);
            File.SetLastWriteTimeUtc(Path.Combine(folder, artifactId + ".report"), previous.AddMinutes(i));
            last = next with { ReportArtifactId = artifactId };
            first ??= last;
        }
        Assert.Equal(12, Directory.EnumerateFiles(folder, "*.report").Count());
        Assert.Null(await store.ReadTestReportAsync(task.Id, first!, default));
        Assert.Equal(Report, await store.ReadTestReportAsync(task.Id, last!, default));

        var expired = Path.Combine(folder, last!.ReportArtifactId + ".report");
        File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-8));
        Assert.Null(await store.ReadTestReportAsync(task.Id, last, default));
        store.PruneTestReports();
        Assert.False(File.Exists(expired));
    }

    [Fact]
    public void Verification_settings_reject_missing_report_placeholder_and_keep_plain_command_fields()
    {
        var store = new UserSettingsFile(Paths);
        var check = new CodingAcceptanceCommand
        {
            Name = "Test", FileName = "dotnet", Arguments = ["test", "--logger", "trx;LogFileName={reportPath}"],
            WorkingDirectory = "tests", TimeoutSeconds = 45, RequiredOutput = "fixture", ReportKind = CodingTestReportKind.Trx,
        };
        store.WriteWorkSettings(new(), new() { Commands = [check] });
        var contents = File.ReadAllText(Paths.UserConfigPath);
        Assert.Contains("LogFileName={reportPath}", contents);
        Assert.Contains("fixture", contents);
        Assert.Throws<InvalidOperationException>(() => store.WriteWorkSettings(new(), new() { Commands = [check with { Arguments = ["test"] }] }));
        Assert.Equal(contents, File.ReadAllText(Paths.UserConfigPath));
    }

    private static CodingTestEvidence NewEvidence() => new(Guid.NewGuid(), CodingTestReportKind.JUnit,
        CodingTestRunStatus.Passed, "Passed", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
    { RawReportSha256 = Convert.ToHexString(SHA256.HashData(Report)) };
}
