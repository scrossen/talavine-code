using Bunit;
using Microsoft.AspNetCore.Components.Web;
using SwarmCode.App.Components.Chat;
using SwarmCore.Coding.Routing;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class CodingVerificationCardTests
{
    private static readonly DateTimeOffset Recorded = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_pass_requires_current_source_and_a_checkout_write_invalidates_it()
    {
        using var scratch = TestTempDirectory.Create("verification-watch");
        var source = scratch.Combine("source.txt");
        await File.WriteAllTextAsync(source, "old");
        var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var screen = new BunitContext();
        var evidence = Evidence(CodingTestRunStatus.Passed) with { Counts = new(4, 3, 3, 0, 0, 1) };
        var view = screen.Render<CodingVerificationCard>(p => p
            .Add(c => c.Result, Result(evidence))
            .Add(c => c.WatchRoots, (_, _) => Roots(scratch))
            .Add(c => c.ReadFreshness, async (_, ct) =>
            {
                await initial.Task.WaitAsync(ct);
                var text = await File.ReadAllTextAsync(source, ct);
                return Fresh(evidence, text == "old" ? CodingTestFreshness.Current : CodingTestFreshness.Stale);
            }));

        Assert.Contains("Recorded pass", view.Find("summary").TextContent);
        Assert.DoesNotContain("Tests passed", view.Find("summary").TextContent);
        initial.TrySetResult();
        view.WaitForAssertion(() => Assert.Contains("Tests passed", view.Find("summary").TextContent), Wait);
        Assert.Contains("4 total · 3 executed · 3 passed · 0 failed · 0 errors · 1 skipped", view.Markup);

        await File.WriteAllTextAsync(source, "new");
        view.WaitForAssertion(() => Assert.Contains("Previous pass · source changed", view.Find("summary").TextContent), Wait);
        Assert.Contains("Source changed since the run", view.Markup);
    }

    [Fact]
    public async Task A_missing_external_ignore_parent_is_rebound_to_an_exact_file_watch()
    {
        using var checkout = TestTempDirectory.Create("verification-checkout");
        using var external = TestTempDirectory.Create("verification-external");
        using var screen = new BunitContext();
        var ignore = external.Combine("missing", "nested", "global-ignore");
        var evidence = Evidence(CodingTestRunStatus.Passed);
        var reads = 0;
        var view = screen.Render<CodingVerificationCard>(p => p
            .Add(c => c.Result, Result(evidence))
            .Add(c => c.WatchRoots, (_, _) => Task.FromResult<IReadOnlyList<CodingTestWatchTarget>>(
                [new(checkout.Path, IsDirectory: true), new(ignore, IsDirectory: false)]))
            .Add(c => c.ReadFreshness, (_, _) =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult(Fresh(evidence, File.Exists(ignore) ? CodingTestFreshness.Stale : CodingTestFreshness.Current));
            }));
        view.WaitForAssertion(() => Assert.Contains("Tests passed", view.Find("summary").TextContent), Wait);

        var parent = Path.GetDirectoryName(ignore)!;
        Directory.CreateDirectory(parent);
        view.WaitForAssertion(() =>
        {
            Assert.True(Volatile.Read(ref reads) >= 2);
            Assert.Contains("Tests passed", view.Find("summary").TextContent);
        }, Wait);
        var afterRebind = Volatile.Read(ref reads);
        await File.WriteAllTextAsync(Path.Combine(parent, "unrelated"), "noise");
        await Task.Delay(400);
        Assert.Equal(afterRebind, Volatile.Read(ref reads));
        Assert.Contains("Tests passed", view.Find("summary").TextContent);

        var replacement = Path.Combine(parent, "replacement");
        await File.WriteAllTextAsync(replacement, "*.new");
        File.Move(replacement, ignore);
        view.WaitForAssertion(() => Assert.Contains("Previous pass · source changed", view.Find("summary").TextContent), Wait);
    }

    [Fact]
    public async Task A_redirected_dependency_is_rebound_before_any_current_source_claim()
    {
        using var scratch = TestTempDirectory.Create("verification-dependency-redirect");
        using var screen = new BunitContext();
        var oldPath = scratch.Combine("first-ignore");
        var newPath = scratch.Combine("redirected-ignore");
        var verificationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var redirect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var evidence = Evidence(CodingTestRunStatus.Passed);
        var discoveries = 0;
        var reads = 0;
        var view = screen.Render<CodingVerificationCard>(p => p
            .Add(c => c.Result, Result(evidence))
            .Add(c => c.WatchRoots, async (_, ct) =>
            {
                var discovery = Interlocked.Increment(ref discoveries);
                if (discovery == 2)
                {
                    verificationStarted.TrySetResult();
                    await redirect.Task.WaitAsync(ct);
                }
                return [new(discovery == 1 ? oldPath : newPath, IsDirectory: false)];
            })
            .Add(c => c.ReadFreshness, (_, _) =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult(Fresh(evidence, File.Exists(newPath) ? CodingTestFreshness.Stale : CodingTestFreshness.Current));
            }));

        await verificationStarted.Task.WaitAsync(Wait);
        Assert.Equal(0, Volatile.Read(ref reads));
        Assert.DoesNotContain("Tests passed", view.Find("summary").TextContent);
        redirect.TrySetResult();
        view.WaitForAssertion(() => Assert.Contains("Tests passed", view.Find("summary").TextContent), Wait);
        Assert.Equal(3, Volatile.Read(ref discoveries));
        Assert.Equal(1, Volatile.Read(ref reads));

        await File.WriteAllTextAsync(newPath, "*.changed");
        view.WaitForAssertion(() => Assert.Contains("Previous pass · source changed", view.Find("summary").TextContent), Wait);
    }

    [Fact]
    public void Continuously_changing_dependencies_leave_current_source_unverified_after_one_rebind()
    {
        using var scratch = TestTempDirectory.Create("verification-dependency-churn");
        using var screen = new BunitContext();
        var evidence = Evidence(CodingTestRunStatus.Passed);
        var discoveries = 0;
        var reads = 0;
        var view = screen.Render<CodingVerificationCard>(p => p
            .Add(c => c.Result, Result(evidence))
            .Add(c => c.WatchRoots, (_, _) => Task.FromResult<IReadOnlyList<CodingTestWatchTarget>>(
                [new(scratch.Combine($"ignore-{Interlocked.Increment(ref discoveries)}"), IsDirectory: false)]))
            .Add(c => c.ReadFreshness, (_, _) =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult(Fresh(evidence, CodingTestFreshness.Current));
            }));

        view.WaitForAssertion(() => Assert.Contains("Current source could not be verified", view.Markup), Wait);
        Assert.DoesNotContain("Tests passed", view.Find("summary").TextContent);
        Assert.Equal(3, Volatile.Read(ref discoveries));
        Assert.Equal(0, Volatile.Read(ref reads));
    }

    [Fact]
    public async Task Late_freshness_for_a_replaced_result_cannot_update_the_new_card()
    {
        using var scratch = TestTempDirectory.Create("verification-generation");
        using var screen = new BunitContext();
        var old = Evidence(CodingTestRunStatus.Passed);
        var next = Evidence(CodingTestRunStatus.Passed);
        var oldResult = Result(old);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<IReadOnlyDictionary<Guid, CodingTestFreshness>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = screen.Render<CodingVerificationCard>(p => p
            .Add(c => c.Result, oldResult)
            .Add(c => c.WatchRoots, (_, _) => Roots(scratch))
            .Add(c => c.ReadFreshness, (record, _) =>
            {
                if (!ReferenceEquals(record, oldResult)) return Task.FromResult(Fresh(next, CodingTestFreshness.Current));
                started.TrySetResult();
                return late.Task;
            }));

        await started.Task.WaitAsync(Wait);
        view.Render(p => p.Add(c => c.Result, Result(next)));
        view.WaitForAssertion(() => Assert.Contains("Tests passed", view.Find("summary").TextContent), Wait);
        var rendered = view.RenderCount;
        late.TrySetResult(Fresh(old, CodingTestFreshness.Stale));
        view.WaitForState(() => view.RenderCount > rendered, Wait);
        Assert.Contains("Tests passed", view.Find("summary").TextContent);
    }

    [Theory]
    [InlineData(CodingTestRunStatus.NoTests, 0, "No tests discovered")]
    [InlineData(CodingTestRunStatus.NoTests, 2, "No tests executed")]
    [InlineData(CodingTestRunStatus.ProcessFailed, 0, "Test command failed")]
    [InlineData(CodingTestRunStatus.MissingReport, 0, "Test report missing")]
    [InlineData(CodingTestRunStatus.InvalidReport, 0, "Test report unreadable")]
    [InlineData(CodingTestRunStatus.InconsistentReport, 0, "Test report disagrees with the run")]
    [InlineData(CodingTestRunStatus.SourceChanged, 0, "Source changed during tests")]
    public void Typed_outcomes_have_distinct_labels(CodingTestRunStatus status, int skipped, string label)
    {
        using var screen = new BunitContext();
        var evidence = Evidence(status) with { Counts = new(skipped, 0, 0, 0, 0, skipped) };
        var view = screen.Render<CodingVerificationCard>(p => p
            .Add(c => c.Result, Result(evidence))
            .Add(c => c.WatchRoots, (_, _) => Task.FromResult<IReadOnlyList<CodingTestWatchTarget>>([]))
            .Add(c => c.ReadFreshness, (_, _) => Task.FromResult(Fresh(evidence, CodingTestFreshness.Current))));
        Assert.Contains(label, view.Find("summary").TextContent);
        Assert.DoesNotContain("Tests passed", view.Find("summary").TextContent);
    }

    [Fact]
    public void Reported_failure_locations_are_text_and_build_only_checks_are_command_checks()
    {
        using var screen = new BunitContext();
        var evidence = Evidence(CodingTestRunStatus.FailedTests) with
        {
            Counts = new(2, 2, 0, 1, 1, 0),
            Command = new("dotnet", ["test", "fixture.tests"], "fixture checkout", "environment-hash"),
            Failures = [new("fixture case", CodingTestFailureKind.Error, "<script>fixture</script>", "fixture.cs", 12)],
        };
        var view = screen.Render<CodingVerificationCard>(p => p
            .Add(c => c.Result, new CodingAcceptanceResult(CodingAcceptanceStatus.Failed, "Two checks",
                [new("Build", true, 0, false, ""), new("Unit tests", false, 1, false, "") { TestEvidence = evidence }]))
            .Add(c => c.WatchRoots, (_, _) => Task.FromResult<IReadOnlyList<CodingTestWatchTarget>>([]))
            .Add(c => c.ReadFreshness, (_, _) => Task.FromResult(Fresh(evidence, CodingTestFreshness.Current))));

        Assert.Contains("Command check passed", view.Find("[aria-label='Build']").TextContent);
        Assert.DoesNotContain("tests", view.Find("[aria-label='Build']").TextContent, StringComparison.OrdinalIgnoreCase);
        var tests = view.Find("[aria-label='Unit tests']");
        Assert.Contains("Tests failed", tests.TextContent);
        Assert.Contains("1 failed · 1 errors", tests.TextContent);
        Assert.Contains("fixture.cs:12", tests.TextContent);
        Assert.Equal("<script>fixture</script>", tests.QuerySelector("li p")?.TextContent);
        Assert.Null(tests.QuerySelector("li a, li button, script"));
        Assert.Contains("fixture checkout", tests.TextContent);
    }

    [Fact]
    public async Task A_saved_report_is_loaded_on_request_and_rendered_as_bounded_text()
    {
        using var screen = new BunitContext();
        var evidence = Evidence(CodingTestRunStatus.FailedTests) with { ReportArtifactId = "private-report" };
        var result = Result(evidence);
        var reads = 0;
        var view = screen.Render<CodingVerificationCard>(p => p
            .Add(c => c.Result, result)
            .Add(c => c.WatchRoots, (_, _) => Task.FromResult<IReadOnlyList<CodingTestWatchTarget>>([]))
            .Add(c => c.ReadFreshness, (_, _) => Task.FromResult(Fresh(evidence, CodingTestFreshness.Unavailable)))
            .Add(c => c.ReadReport, (expected, runId, _) =>
            {
                Assert.Same(result, expected);
                Assert.Equal(evidence.RunId, runId);
                Interlocked.Increment(ref reads);
                return Task.FromResult<byte[]?>(System.Text.Encoding.UTF8.GetBytes("<script>fixture</script>" + new string('x', 65_000)));
            }));
        Assert.Equal(0, reads);
        await view.InvokeAsync(() => view.FindAll("button").Single(button => button.TextContent == "View report")
            .ClickAsync(new MouseEventArgs()));
        view.WaitForAssertion(() =>
        {
            var preview = view.Find("[aria-label='Raw test report preview']");
            var text = preview.QuerySelector("pre")!.TextContent;
            Assert.StartsWith("<script>fixture</script>", text);
            Assert.Equal(64_000, text.Length);
            Assert.Null(preview.QuerySelector("script"));
        }, Wait);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task A_failed_process_can_show_its_private_output_without_a_report()
    {
        using var screen = new BunitContext();
        var evidence = Evidence(CodingTestRunStatus.ProcessFailed) with { CommandOutputArtifactId = "private-output" };
        var result = Result(evidence) with
        {
            Checks = [new("Tests", false, 1, false, "Generic verification status.") { TestEvidence = evidence }],
        };
        const string output = "stdout:\nFixture output\nstderr:\n<img src='https://example.invalid/'>\n";
        var reads = 0;
        var view = screen.Render<CodingVerificationCard>(p => p
            .Add(c => c.Result, result)
            .Add(c => c.WatchRoots, (_, _) => Task.FromResult<IReadOnlyList<CodingTestWatchTarget>>([]))
            .Add(c => c.ReadFreshness, (_, _) => Task.FromResult(Fresh(evidence, CodingTestFreshness.Unavailable)))
            .Add(c => c.ReadCommandOutput, (expected, runId, _) =>
            {
                Assert.Same(result, expected);
                Assert.Equal(evidence.RunId, runId);
                Interlocked.Increment(ref reads);
                return Task.FromResult<byte[]?>(System.Text.Encoding.UTF8.GetBytes(output));
            }));
        Assert.DoesNotContain("Generic verification status.", view.Markup);
        Assert.DoesNotContain("View report", view.Markup);
        Assert.DoesNotContain("Fixture output", view.Markup);
        Assert.Equal(0, reads);

        await view.InvokeAsync(() => view.FindAll("button").Single(button => button.TextContent == "View command output")
            .ClickAsync(new MouseEventArgs()));
        view.WaitForAssertion(() =>
        {
            var preview = view.Find("[aria-label='Command output preview']");
            Assert.Equal(output, preview.QuerySelector("pre")!.TextContent);
            Assert.Null(preview.QuerySelector("img"));
        }, Wait);
        Assert.Equal(1, reads);
    }

    private static CodingTestEvidence Evidence(CodingTestRunStatus status) =>
        new(Guid.NewGuid(), CodingTestReportKind.Trx, status, "Recorded evidence.", Recorded, Recorded.AddSeconds(2))
        {
            Source = new("checkout-id", "refs/heads/fixture", "fixture-revision", "content-fingerprint"),
            Duration = TimeSpan.FromSeconds(2),
        };

    private static CodingAcceptanceResult Result(CodingTestEvidence test)
    {
        var passed = test.Status == CodingTestRunStatus.Passed;
        return new(passed ? CodingAcceptanceStatus.Passed : CodingAcceptanceStatus.Failed,
            "Recorded verification.", [new("Unit tests", passed, passed ? 0 : 1, false, "") { TestEvidence = test }]);
    }

    private static Task<IReadOnlyList<CodingTestWatchTarget>> Roots(TestTempDirectory scratch) =>
        Task.FromResult<IReadOnlyList<CodingTestWatchTarget>>([new(scratch.Path, IsDirectory: true)]);

    private static IReadOnlyDictionary<Guid, CodingTestFreshness> Fresh(CodingTestEvidence evidence, CodingTestFreshness freshness) =>
        new Dictionary<Guid, CodingTestFreshness> { [evidence.RunId] = freshness };
}
