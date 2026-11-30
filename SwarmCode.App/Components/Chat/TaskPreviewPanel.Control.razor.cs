using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using SwarmCode.Hosting.Projects;
using SwarmCore.Abstractions.Computer;
using SwarmCore.Coding.Projects;

namespace SwarmCode.App.Components.Chat;

public partial class TaskPreviewPanel
{
    [Parameter] public ITaskPreviewControl? Control { get; set; }

    private sealed record HumanView(TaskPreviewRun Run, long Epoch, TaskPreviewViewport Viewport, ComputerObservation Observation);

    private static readonly (string Value, string Label)[] PreviewKeys =
    [
        ("Tab", "Tab"), ("Shift+Tab", "Shift + Tab"), ("Enter", "Enter"), ("Space", "Space"), ("Escape", "Escape"),
        ("Up", "Arrow up"), ("Down", "Arrow down"), ("Left", "Arrow left"), ("Right", "Arrow right"),
        ("Backspace", "Backspace"), ("Home", "Home"), ("End", "End"), ("PageUp", "Page up"), ("PageDown", "Page down"),
    ];

    private ITaskPreviewControl? _control;
    private TaskPreviewControlState? _ownership;
    private HumanView? _input;
    private string _inputText = "", _inputKey = "Tab";

    private string OwnershipLabel => _ownership?.Owner switch
    {
        TaskPreviewOwner.Agent => "Agent controls the preview",
        TaskPreviewOwner.Human => "You control the preview",
        TaskPreviewOwner.TakingControl => "Waiting for agent input to finish",
        TaskPreviewOwner.Returning => "Returning control to the agent",
        _ => "Preview control unavailable",
    };

    private bool SetOwnership(TaskPreviewRun run, TaskPreviewControlState state)
    {
        var previous = _ownership;
        if (state.Run != run || previous is not null && previous.Run == run && state.Epoch < previous.Epoch)
            throw new InvalidOperationException("Preview control changed. Refresh before using it.");
        var changed = previous is null || previous.Run != run || previous.Epoch != state.Epoch || previous.Owner != state.Owner;
        if (changed || state.ActionInFlight) ClearInput();
        if (changed) ClearFrame();
        var update = _ownership != state;
        _ownership = state;
        return update;
    }

    private void ClearInput()
    {
        _input = null;
        _inputText = "";
    }

    private bool CurrentInput(HumanView view) => ReferenceEquals(_input, view) && _run == view.Run && _viewport == view.Viewport
        && _ownership is { Owner: TaskPreviewOwner.Human, ActionInFlight: false } state && state.Epoch == view.Epoch;

    private async Task RefreshViewAsync(TaskPreviewRun run, CancellationToken token)
    {
        if (_run != run || !Current(token)) return;
        ClearInput();
        ClearFrame();
        if (Control is not { } control) { await CaptureAsync(run, null, token); return; }
        var state = await Task.Run(() => control.StateAsync(run, token), token);
        if (!Current(token) || _run != run) return;
        SetOwnership(run, state);
        await ReadOwnedViewAsync(control, state, token);
    }

    private async Task ReadOwnedViewAsync(ITaskPreviewControl control, TaskPreviewControlState state, CancellationToken token)
    {
        if (state.Owner == TaskPreviewOwner.Agent)
            await CaptureAsync(state.Run, null, token);
        else if (state.Owner == TaskPreviewOwner.Human && !state.ActionInFlight)
        {
            var viewport = _viewport;
            var observation = await Task.Run(() => control.ObserveHumanAsync(state.Run, state.Epoch, viewport, token), token);
            if (!Current(token) || _run != state.Run || _ownership != state || _viewport != viewport) return;
            SetObservation(state, viewport, observation);
            _status = "Use the preview to click, scroll or type.";
        }
        else _status = state.ActionInFlight && state.Owner == TaskPreviewOwner.Human ? "Waiting for preview input to finish." : OwnershipLabel;
    }

    private void SetObservation(TaskPreviewControlState state, TaskPreviewViewport viewport, ComputerObservation observation)
    {
        if (observation.Width <= 0 || observation.Height <= 0 || string.IsNullOrWhiteSpace(observation.PngBase64) ||
            string.IsNullOrWhiteSpace(observation.ObservationId))
            throw new InvalidOperationException("A fresh preview image is unavailable. Refresh the preview.");
        _input = new(state.Run, state.Epoch, viewport, observation);
    }

    private Task ChangeOwnerAsync(TaskPreviewControlState displayed, bool take) => RunAsync(
        take ? "Waiting for agent input to finish…" : "Returning control to the agent…", async token =>
        {
            if (Control is not { } control || _run != displayed.Run || _ownership is not { } current || current.Epoch != displayed.Epoch ||
                current.Owner != (take ? TaskPreviewOwner.Agent : TaskPreviewOwner.Human)) return;
            ClearInput();
            ClearFrame();
            TaskPreviewControlState next;
            try
            {
                next = await Task.Run(() => take ? control.TakeAsync(displayed.Run, displayed.Epoch, token)
                    : control.ReturnAsync(displayed.Run, displayed.Epoch, token), token);
            }
            catch
            {
                if (Current(token) && _run == displayed.Run) _ownership = null;
                throw;
            }
            if (!Current(token) || _run != displayed.Run) return;
            SetOwnership(displayed.Run, next);
            await ReadOwnedViewAsync(control, next, token);
        });

    private Task CaptureForDraftAsync(TaskPreviewControlState displayed) => RunAsync("Capturing a draft reference…", async token =>
    {
        if (_ownership is not { Owner: TaskPreviewOwner.Human, ActionInFlight: false } state || state.Epoch != displayed.Epoch || _run != displayed.Run) return;
        ClearInput();
        await CaptureAsync(displayed.Run, null, token);
        if (Current(token) && _frame is not null) _status = "Preview captured. Attach it to your draft or resume input.";
    });

    private Task ClickHumanImageAsync(HumanView view, MouseEventArgs args) => RunAsync("Clicking in the preview…", async token =>
    {
        if (!CurrentInput(view)) return;
        var point = await JS.InvokeAsync<double[]>("swarmcode.previewPoint", token, _screen, args.ClientX, args.ClientY);
        if (!Current(token) || !CurrentInput(view) || point is not [var x, var y]) return;
        await SendInputAsync(view, Click(view, x * view.Observation.Width, y * view.Observation.Height), token);
    });

    private Task ClickHumanPointAsync(HumanView view) => RunAsync("Clicking in the preview…", token =>
        CurrentInput(view) ? SendInputAsync(view, Click(view, _x, _y), token) : Task.CompletedTask);

    private static ComputerAction Click(HumanView view, double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0 || x >= view.Observation.Width || y >= view.Observation.Height)
            throw new InvalidOperationException("Choose a point inside the current preview.");
        return new("click") { X = x, Y = y, Button = "left" };
    }

    private Task ScrollHumanAsync(HumanView view, int direction) => RunAsync("Scrolling the preview…", token =>
        SendInputAsync(view, new("scroll") { X = view.Observation.Width / 2.0, Y = view.Observation.Height / 2.0, ScrollY = direction * 360 }, token));

    private Task TypeHumanAsync(HumanView view) => RunAsync("Typing in the preview…", token =>
        _inputText.Length is > 0 and <= 16000 ? SendInputAsync(view, new("type") { Text = _inputText }, token) : Task.CompletedTask);

    private Task PreviewTextKeyAsync(HumanView view, KeyboardEventArgs args) =>
        args.Key == "Enter" && !args.Repeat && !args.IsComposing && !args.CtrlKey && !args.MetaKey && !args.AltKey && !args.ShiftKey
            ? TypeHumanAsync(view) : Task.CompletedTask;

    private Task PressHumanKeyAsync(HumanView view) => RunAsync("Sending a key to the preview…", token =>
        PreviewKeys.Any(key => key.Value == _inputKey) ? SendInputAsync(view, new("keypress") { Keys = _inputKey.Split('+') }, token) : Task.CompletedTask);

    private async Task SendInputAsync(HumanView view, ComputerAction action, CancellationToken token)
    {
        if (!Current(token) || !CurrentInput(view) || Control is not { } control) return;
        ClearInput();
        ComputerActionResult result;
        try { result = await Task.Run(() => control.ActHumanAsync(view.Run, view.Epoch, view.Observation.ObservationId, [action], token), token); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or Microsoft.Playwright.PlaywrightException)
        {
            if (Current(token) && _run == view.Run) _status = "The input outcome is uncertain. Refresh the preview and check what happened.";
            return;
        }
        if (!Current(token) || _run != view.Run) return;
        if (result.OutcomeUncertain)
        {
            _status = "The input outcome is uncertain. Refresh the preview and check what happened.";
            return;
        }
        var state = await Task.Run(() => control.StateAsync(view.Run, token), token);
        if (!Current(token) || _run != view.Run) return;
        SetOwnership(view.Run, state);
        if (!result.Succeeded)
        {
            _status = result.CompletedActions > 0 ? "Some input was applied. Refresh and check the preview." : "Input did not complete. Refresh before continuing.";
            return;
        }
        if (state.Owner == TaskPreviewOwner.Human && !state.ActionInFlight && state.Epoch == view.Epoch && _viewport == view.Viewport &&
            result.Observation is { } observation && observation.ObservationId != view.Observation.ObservationId)
        {
            SetObservation(state, view.Viewport, observation);
            _status = "Preview updated.";
        }
        else _status = "Input was applied. Refresh to see the current preview.";
    }
}
