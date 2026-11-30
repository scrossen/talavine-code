using System.Globalization;
using Microsoft.Playwright;
using SwarmCore.Coding.Projects;

namespace SwarmCore.Coding.Computer;

public sealed partial class ChromeComputerSession : ITaskPreviewDiagnosticsBrowser
{
    private readonly TaskPreviewDiagnosticBuffer _previewDiagnostics = new();
    private Action? _stopPreviewDiagnostics;

    private void WatchPreviewDiagnostics(IPage page)
    {
        page.Console += OnConsole;
        page.PageError += OnPageError;
        page.RequestFailed += OnRequestFailed;
        page.Response += OnResponse;
        _stopPreviewDiagnostics = () =>
        {
            page.Console -= OnConsole;
            page.PageError -= OnPageError;
            page.RequestFailed -= OnRequestFailed;
            page.Response -= OnResponse;
        };

        void OnConsole(object? sender, IConsoleMessage message)
        {
            var kind = message.Type switch
            {
                "warning" => TaskPreviewDiagnosticKind.ConsoleWarning,
                "error" => TaskPreviewDiagnosticKind.ConsoleError,
                _ => (TaskPreviewDiagnosticKind?)null
            };
            if (kind is null) return;
            var (location, line, column) = ParseConsoleLocation(message.Location);
            _previewDiagnostics.Add(kind.Value, location, message.Text, line: line, column: column);
        }

        void OnPageError(object? sender, string message)
            => _previewDiagnostics.Add(TaskPreviewDiagnosticKind.PageError, page.Url, message);

        void OnRequestFailed(object? sender, IRequest request)
            => _previewDiagnostics.Add(TaskPreviewDiagnosticKind.RequestFailed, request.Url, request.Failure);

        void OnResponse(object? sender, IResponse response)
        {
            if (response.Status is >= 400 and <= 599)
                _previewDiagnostics.Add(TaskPreviewDiagnosticKind.HttpError, response.Url, httpStatus: response.Status);
        }
    }

    internal static (string Location, int? Line, int? Column) ParseConsoleLocation(string location)
    {
        var columnOffset = location.LastIndexOf(':');
        if (columnOffset <= 0) return (location, null, null);
        var lineOffset = location.AsSpan(0, columnOffset).LastIndexOf(':');
        if (lineOffset <= 0 || !TryPosition(location.AsSpan(lineOffset + 1, columnOffset - lineOffset - 1), out var line)
            || !TryPosition(location.AsSpan(columnOffset + 1), out var column)) return (location, null, null);
        return (location[..lineOffset], line + 1, column + 1);

        static bool TryPosition(ReadOnlySpan<char> text, out int index)
            => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index < int.MaxValue;
    }

    async Task<TaskPreviewDiagnosticsSnapshot> ITaskPreviewDiagnosticsBrowser.ReadDiagnosticsAsync(TaskPreviewRun run, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _ = PreviewTab(run.TargetId, run.Origin);
            return _previewDiagnostics.Snapshot(run);
        }
        finally { gate.Release(); }
    }

    async Task ITaskPreviewDiagnosticsBrowser.ClearDiagnosticsAsync(TaskPreviewRun run, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _ = PreviewTab(run.TargetId, run.Origin);
            _previewDiagnostics.Clear();
        }
        finally { gate.Release(); }
    }
}
