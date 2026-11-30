using System.Net;
using SwarmCode.Hosting.Projects;
using SwarmCore.Coding.Projects;

namespace SwarmCode.Hosting.Tests;

public sealed partial class MyAppsTests
{
    [Fact]
    public async Task Task_preview_diagnostic_selection_checks_liveness_before_its_final_retention_lookup()
    {
        var app = App();
        var port = Port();
        var url = new Uri($"http://127.0.0.1:{port}/");
        Manifest(app, Worker("http", port.ToString(), "0") with { Url = url.AbsoluteUri });
        var sessions = new WorkspaceSessionCatalog(Paths);
        var task = await sessions.CreateAsync(app.Root);
        var browser = new DiagnosticsSelectionBrowser();
        await using var service = new TaskPreviewService(sessions, Paths, () => true, async (_, _, authorize, ct) =>
        {
            await authorize(ct);
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return new(Guid.NewGuid(), url, 1, DateTime.UnixEpoch, 1, DateTime.UnixEpoch, () => { },
                () => { exited.TrySetResult(); return Task.CompletedTask; }, exited.Task);
        }, () => browser);
        var plan = await service.ReviewAsync(task.Id, app.Root, default);
        var run = await service.OpenAsync(plan, _ => Task.CompletedTask, default);

        browser.Operations.Clear();
        Assert.Same(browser.Diagnostic, await service.SelectDiagnosticAsync(run, browser.Diagnostic.Sequence, default));
        Assert.Equal(["check", "read"], browser.Operations.ToArray());

        browser.EvictOnCheck = true;
        browser.Operations.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SelectDiagnosticAsync(run, browser.Diagnostic.Sequence, default));
        Assert.Equal(["check", "read"], browser.Operations.ToArray());
    }

    private sealed class DiagnosticsSelectionBrowser : ITaskPreviewBrowser, ITaskPreviewDiagnosticsBrowser
    {
        public TaskPreviewDiagnostic Diagnostic { get; } = new(1, TaskPreviewDiagnosticKind.ConsoleError,
            DateTimeOffset.UnixEpoch, null, null, null, null, "Fixture diagnostic");
        public List<string> Operations { get; } = [];
        public bool EvictOnCheck { get; set; }
        private bool evicted;

        public Task<string> OpenAsync(Uri url, CancellationToken ct) => Task.FromResult("fixture-target");
        public Task CheckAsync(TaskPreviewRun run, CancellationToken ct)
        {
            Operations.Add("check");
            evicted |= EvictOnCheck;
            return Task.CompletedTask;
        }
        public Task<TaskPreviewDiagnosticsSnapshot> ReadDiagnosticsAsync(TaskPreviewRun run, CancellationToken ct)
        {
            Operations.Add("read");
            return Task.FromResult(new TaskPreviewDiagnosticsSnapshot(run, new(0, 1, 0, 0, 0, evicted ? 1 : 0, 0),
                evicted ? [] : [Diagnostic]));
        }
        public Task ClearDiagnosticsAsync(TaskPreviewRun run, CancellationToken ct) => throw new NotSupportedException();
        public Task CheckObservationAsync(TaskPreviewFrame frame, CancellationToken ct) => throw new NotSupportedException();
        public Task<TaskPreviewFrame> CaptureAsync(TaskPreviewRun run, TaskPreviewViewport viewport, TaskPreviewPoint? point,
            TaskPreviewFrame? previous, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [InstalledPreviewChromeFact]
    public async Task Task_preview_diagnostics_are_sanitized_and_scoped_to_the_live_run()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(70));
        var ct = deadline.Token;
        var app = App();
        var port = Port();
        using var secondary = new HttpListener();
        var errorOrigin = $"http://127.0.0.1:{Port()}";
        secondary.Prefixes.Add(errorOrigin + "/");
        secondary.Start();
        var failedOrigin = $"http://127.0.0.1:{Port()}";
        var file = Path.Combine(app.Root, "page.html");
        File.WriteAllText(file, $$"""
            <!doctype html><script>
            console.warn('Fixture warning https://fixture-user:fixture-pass@example.invalid/list?query=private-query#private-fragment');
            console.error('Fixture console error password=fixture-secret');
            fetch('{{errorOrigin}}/unavailable?query=private-request', {mode:'no-cors'}).catch(()=>{});
            fetch('{{failedOrigin}}/failed?query=private-failed', {mode:'no-cors'}).catch(()=>{});
            throw new Error('Fixture page error');
            </script>
            """);
        Manifest(app, Worker("http", port.ToString(), "0", "page.html") with { Url = $"http://127.0.0.1:{port}/" });
        await using var runtime = Runtime();
        var sessions = new WorkspaceSessionCatalog(Paths);
        var task = await sessions.CreateAsync(app.Root);
        await using var service = new TaskPreviewService(runtime, sessions, Paths, () => true);
        var plan = await service.ReviewAsync(task.Id, app.Root, ct);
        var response = RespondAsync();
        var run = await service.OpenAsync(plan, _ => Task.CompletedTask, ct);
        await response;

        var diagnosticsWait = System.Diagnostics.Stopwatch.StartNew();
        TaskPreviewDiagnosticsSnapshot snapshot;
        do
        {
            snapshot = await service.ReadDiagnosticsAsync(run, ct);
            if (snapshot.Summary is { ConsoleWarnings: > 0, ConsoleErrors: > 0, PageErrors: > 0, FailedRequests: > 0, HttpErrors: > 0 }) break;
            await Task.Delay(25, ct);
        } while (diagnosticsWait.Elapsed < TimeSpan.FromSeconds(15));
        Assert.True(snapshot.Summary is { ConsoleWarnings: > 0, ConsoleErrors: > 0, PageErrors: > 0, FailedRequests: > 0, HttpErrors: > 0 },
            $"Expected all fixture diagnostic kinds. Observed: {snapshot.Summary}");

        Assert.Equal(run, snapshot.Run);
        var warning = Assert.Single(snapshot.Entries, entry => entry.Kind == TaskPreviewDiagnosticKind.ConsoleWarning);
        Assert.Equal("Fixture warning https://example.invalid/list", warning.Message);
        Assert.True(warning.Line > 0);
        Assert.Equal(run.Origin + "/", warning.Location);
        Assert.Contains(snapshot.Entries, entry => entry.Kind == TaskPreviewDiagnosticKind.ConsoleError
            && entry.Message == "Fixture console error password=[redacted]");
        Assert.Contains(snapshot.Entries, entry => entry.Kind == TaskPreviewDiagnosticKind.PageError
            && entry.Message!.Contains("Fixture page error", StringComparison.Ordinal));
        Assert.Contains(snapshot.Entries, entry => entry.Kind == TaskPreviewDiagnosticKind.HttpError
            && entry.Location == errorOrigin + "/unavailable" && entry.HttpStatus == 503);
        Assert.Contains(snapshot.Entries, entry => entry.Kind == TaskPreviewDiagnosticKind.RequestFailed
            && entry.Location == failedOrigin + "/failed");
        Assert.Equal(warning, await service.SelectDiagnosticAsync(run, warning.Sequence, ct));
        await service.ClearDiagnosticsAsync(run, ct);
        Assert.Equal(0, (await service.ReadDiagnosticsAsync(run, ct)).Summary.ConsoleWarnings);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SelectDiagnosticAsync(run, warning.Sequence, ct));

        await service.StopAsync(run, ct);
        File.WriteAllText(file, "<!doctype html><h1>Fresh preview</h1>");
        var fresh = await service.OpenAsync(plan, _ => Task.CompletedTask, ct);
        Assert.NotEqual(run.RunId, fresh.RunId);
        Assert.Empty((await service.ReadDiagnosticsAsync(fresh, ct)).Entries);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReadDiagnosticsAsync(run, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ClearDiagnosticsAsync(run, ct));

        async Task RespondAsync()
        {
            var request = await secondary.GetContextAsync().WaitAsync(ct);
            request.Response.StatusCode = 503;
            request.Response.Close();
        }
    }
}
