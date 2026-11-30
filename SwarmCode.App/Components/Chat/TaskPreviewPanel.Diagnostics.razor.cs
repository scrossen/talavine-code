using Microsoft.AspNetCore.Components;
using SwarmCore.Coding.Projects;

namespace SwarmCode.App.Components.Chat;

public partial class TaskPreviewPanel
{
    [Parameter] public Func<TaskPreviewRun, long, Func<bool>, CancellationToken, Task>? AddDiagnostic { get; set; }

    private TaskPreviewDiagnosticsSnapshot? _diagnostics;
    private string? _diagnosticNotice, _diagnosticReadFailure;
    private long _diagnosticRevision;
    private bool _diagnosticBusy, _diagnosticsUnavailable;

    private bool DiagnosticCurrent(TaskPreviewRun run, long revision, CancellationToken token) =>
        Current(token) && _run == run && _diagnosticRevision == revision;

    private void ResetDiagnostics()
    {
        ++_diagnosticRevision;
        _diagnostics = null;
        _diagnosticNotice = _diagnosticReadFailure = null;
        _diagnosticBusy = _diagnosticsUnavailable = false;
    }

    private async Task PollDiagnosticsAsync(CancellationToken token)
    {
        if (!Current(token) || _diagnosticBusy || _diagnosticsUnavailable || _busy || _run is not { } run) return;
        var revision = _diagnosticRevision;
        try
        {
            if (await ReadDiagnosticsAsync(run, revision, token)) StateHasChanged();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (IsDiagnosticFailure(ex))
        {
            if (!DiagnosticCurrent(run, revision, token)) return;
            var notice = DiagnosticFailure(ex);
            var changed = _diagnostics is not null || _diagnosticReadFailure != notice;
            _diagnostics = null;
            _diagnosticReadFailure = notice;
            _diagnosticsUnavailable = ex is NotSupportedException;
            if (changed) StateHasChanged();
        }
    }

    private async Task<bool> ReadDiagnosticsAsync(TaskPreviewRun run, long revision, CancellationToken token)
    {
        var service = Preview;
        var snapshot = await Task.Run(() => service.ReadDiagnosticsAsync(run, token), token);
        if (!DiagnosticCurrent(run, revision, token)) return false;
        if (snapshot.Run != run) throw new InvalidOperationException("The diagnostics belong to another preview. Refresh to try again.");
        var recovered = _diagnosticReadFailure is not null;
        _diagnosticReadFailure = null;
        if (_diagnostics is { } previous && previous.Summary == snapshot.Summary && previous.Entries.SequenceEqual(snapshot.Entries)) return recovered;
        _diagnostics = snapshot;
        return true;
    }

    private Task RefreshDiagnosticsAsync(TaskPreviewRun run) => RunDiagnosticActionAsync(run, async (revision, token) =>
    {
        _diagnosticsUnavailable = false;
        await ReadDiagnosticsAsync(run, revision, token);
    });

    private Task ClearDiagnosticsAsync(TaskPreviewRun run) => RunDiagnosticActionAsync(run, async (revision, token) =>
    {
        _diagnostics = null;
        var service = Preview;
        await Task.Run(() => service.ClearDiagnosticsAsync(run, token), token);
        if (!DiagnosticCurrent(run, revision, token)) return;
        await ReadDiagnosticsAsync(run, revision, token);
        if (DiagnosticCurrent(run, revision, token)) _diagnosticNotice = "Preview diagnostics cleared.";
    });

    private Task AddDiagnosticAsync(TaskPreviewRun run, TaskPreviewDiagnostic diagnostic) => RunDiagnosticActionAsync(run, async (revision, token) =>
    {
        if (AddDiagnostic is not { } add) return;
        if (_diagnostics?.Entries.Contains(diagnostic) != true)
            throw new InvalidOperationException("This diagnostic changed. Refresh the diagnostics and choose it again.");
        await add(run, diagnostic.Sequence, () => DiagnosticCurrent(run, revision, token), token);
        if (DiagnosticCurrent(run, revision, token)) _diagnosticNotice = "Diagnostic added to your draft.";
    });

    private async Task RunDiagnosticActionAsync(TaskPreviewRun run, Func<long, CancellationToken, Task> operation)
    {
        if (_busy || _diagnosticBusy || _run != run || _lifetime is not { } lifetime || !Current(lifetime.Token)) return;
        var token = lifetime.Token;
        var revision = ++_diagnosticRevision;
        _diagnosticBusy = true;
        _diagnosticNotice = null;
        try { await operation(revision, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (IsDiagnosticFailure(ex))
        {
            if (DiagnosticCurrent(run, revision, token)) _diagnosticNotice = DiagnosticFailure(ex);
        }
        finally { if (DiagnosticCurrent(run, revision, token)) _diagnosticBusy = false; }
    }

    private static bool IsDiagnosticFailure(Exception error) => error is InvalidOperationException or InvalidDataException or IOException
        or UnauthorizedAccessException or NotSupportedException or TimeoutException or OperationCanceledException or Microsoft.Playwright.PlaywrightException;

    private static string DiagnosticFailure(Exception error) => error switch
    {
        InvalidOperationException or InvalidDataException => error.Message,
        NotSupportedException => "Preview diagnostics are unavailable.",
        _ => "Could not read preview diagnostics. Refresh to try again.",
    };
}
