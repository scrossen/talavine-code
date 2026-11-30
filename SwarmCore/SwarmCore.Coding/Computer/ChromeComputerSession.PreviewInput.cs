using SwarmCore.Abstractions.Computer;
using SwarmCore.Coding.Projects;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Computer;

public sealed partial class ChromeComputerSession : ITaskPreviewInputBrowser
{
    private PlaywrightComputerSurface? _previewInput;
    private Func<CancellationToken, Task>? _inputAuthorization;
    private Action<ComputerAction>? _beforePreviewInput;

    private void RequireGenericInput()
    {
        if (_previewProfile is not null) throw new ComputerOperationException("Use the task's checked preview controls.");
    }

    async Task<ComputerObservation> ITaskPreviewInputBrowser.ObserveInputAsync(TaskPreviewRun run, TaskPreviewViewport viewport,
        Func<CancellationToken, Task> authorize, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tab = PreviewTab(run.TargetId, run.Origin);
            _inputAuthorization = authorize;
            _previewInput ??= new PlaywrightComputerSurface(tab.Page, token =>
            {
                _ = PreviewTab(run.TargetId, run.Origin);
                return (_inputAuthorization ?? throw new InvalidOperationException("Preview input is unavailable."))(token);
            }, readLifetime: readLifetime, readTimeout: readTimeout, beforeInput: action =>
            {
                _ = PreviewTab(run.TargetId, run.Origin);
                (_beforePreviewInput ?? throw new InvalidOperationException("Preview control changed."))(action);
            }, reportCancelledAction: true);
            await authorize(ct).ConfigureAwait(false);
            var (width, height) = viewport switch
            {
                TaskPreviewViewport.Desktop => (1280, 800), TaskPreviewViewport.Mobile => (390, 844),
                _ => throw new ArgumentOutOfRangeException(nameof(viewport))
            };
            await tab.Page.SetViewportSizeAsync(width, height).WaitAsync(readTimeout, ct).ConfigureAwait(false);
            var observation = await _previewInput.ObserveAsync(ct).ConfigureAwait(false);
            CheckInputObservation(run, observation);
            return observation;
        }
        finally { _inputAuthorization = null; gate.Release(); }
    }

    async Task<ComputerActionResult> ITaskPreviewInputBrowser.ActInputAsync(TaskPreviewRun run, ComputerActionBatch batch,
        Func<CancellationToken, Task> authorize, Action<ComputerAction> beforeInput, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _ = PreviewTab(run.TargetId, run.Origin);
            _inputAuthorization = authorize;
            _beforePreviewInput = beforeInput;
            if (_previewInput is null) return new(false, 0, null, "Observe the preview before acting.") { NoPhysicalAction = true };
            var result = await _previewInput.ExecuteBatchAsync(batch, ct).ConfigureAwait(false);
            if (result.Observation is not null)
            {
                try { CheckInputObservation(run, result.Observation); }
                catch (InvalidOperationException)
                { return result with { Succeeded = false, Observation = null, Error = "The preview changed after the action." }; }
            }
            return result;
        }
        finally { _inputAuthorization = null; _beforePreviewInput = null; gate.Release(); }
    }

    private void CheckInputObservation(TaskPreviewRun run, ComputerObservation observation)
    {
        _ = PreviewTab(run.TargetId, run.Origin);
        if (!SameOrigin(observation.Url, run.Origin) || observation.PngBase64 is not { Length: > 0 and <= 16_777_216 }
            || observation.Width is < 1 or > 4096 || observation.Height is < 1 or > 4096)
            throw new InvalidOperationException("The preview observation could not be verified.");
    }
}
