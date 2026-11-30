using SwarmCore.Coding.Projects;

namespace SwarmCode.Hosting.Projects;

public sealed partial class TaskPreviewService
{
    public Task<TaskPreviewDiagnosticsSnapshot> ReadDiagnosticsAsync(TaskPreviewRun run, CancellationToken ct)
        => WithDiagnosticsAsync(run, (browser, token) => browser.ReadDiagnosticsAsync(run, token), ct);

    public Task ClearDiagnosticsAsync(TaskPreviewRun run, CancellationToken ct)
        => WithDiagnosticsAsync(run, async (browser, token) =>
        {
            await browser.ClearDiagnosticsAsync(run, token).ConfigureAwait(false);
            return true;
        }, ct);

    public Task<TaskPreviewDiagnostic> SelectDiagnosticAsync(TaskPreviewRun run, long sequence, CancellationToken ct)
        => WithDiagnosticsAsync(run, async (browser, token) =>
        {
            // The browser's final snapshot is the selection point. Any liveness wait after it
            // would let buffer eviction race the selection and hand out an already-stale event.
            var snapshot = await browser.ReadDiagnosticsAsync(run, token).ConfigureAwait(false);
            return snapshot.Entries.SingleOrDefault(entry => entry.Sequence == sequence)
                ?? throw new InvalidOperationException("This diagnostic is no longer available. Refresh the preview diagnostics.");
        }, ct, recheckAfter: false);

    private async Task<T> WithDiagnosticsAsync<T>(TaskPreviewRun run,
        Func<ITaskPreviewDiagnosticsBrowser, CancellationToken, Task<T>> read, CancellationToken ct, bool recheckAfter = true)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var entry = Require(run);
            await CheckLiveAsync(entry, ct).ConfigureAwait(false);
            var browser = entry.Browser as ITaskPreviewDiagnosticsBrowser
                ?? throw new NotSupportedException("Preview diagnostics are unavailable.");
            var result = await read(browser, ct).ConfigureAwait(false);
            if (recheckAfter) await CheckLiveAsync(entry, ct).ConfigureAwait(false);
            return result;
        }
        finally { _gate.Release(); }
    }
}
