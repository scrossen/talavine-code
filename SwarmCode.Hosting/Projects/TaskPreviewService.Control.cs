using SwarmCore.Abstractions.Computer;
using SwarmCore.Agent.Catalog;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Projects;

namespace SwarmCode.Hosting.Projects;

public interface ITaskPreviewControl
{
    Task<TaskPreviewControlState> StateAsync(TaskPreviewRun run, CancellationToken ct);
    Task<TaskPreviewControlState> TakeAsync(TaskPreviewRun run, long epoch, CancellationToken ct);
    Task<TaskPreviewControlState> ReturnAsync(TaskPreviewRun run, long epoch, CancellationToken ct);
    Task<ComputerObservation> ObserveHumanAsync(TaskPreviewRun run, long epoch, TaskPreviewViewport viewport, CancellationToken ct);
    Task<ComputerActionResult> ActHumanAsync(TaskPreviewRun run, long epoch, string observationId, IReadOnlyList<ComputerAction> actions, CancellationToken ct);
}

public sealed partial class TaskPreviewService : ITaskPreviewControl, ITaskPreviewAgent
{
    public Task<TaskPreviewControlState> StateAsync(TaskPreviewRun run, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Require(run).Control.State);
    }
    public Task<TaskPreviewControlState> TakeAsync(TaskPreviewRun run, long epoch, CancellationToken ct)
        => TransferAsync(run, TaskPreviewOwner.Agent, epoch, ct);
    public Task<TaskPreviewControlState> ReturnAsync(TaskPreviewRun run, long epoch, CancellationToken ct)
        => TransferAsync(run, TaskPreviewOwner.Human, epoch, ct);
    private async Task<TaskPreviewControlState> TransferAsync(TaskPreviewRun run, TaskPreviewOwner from, long epoch, CancellationToken ct)
    {
        var entry = Require(run);
        await entry.Control.TransferAsync(from, epoch, ct).ConfigureAwait(false);
        await CheckLiveAsync(entry, ct).ConfigureAwait(false);
        return Require(run).Control.State;
    }
    public Task<ComputerObservation> ObserveHumanAsync(TaskPreviewRun run, long epoch, TaskPreviewViewport viewport, CancellationToken ct)
        => ObserveOwnedAsync(Require(run), TaskPreviewOwner.Human, epoch, viewport, ct);
    public Task<ComputerActionResult> ActHumanAsync(TaskPreviewRun run, long epoch, string observationId, IReadOnlyList<ComputerAction> actions, CancellationToken ct)
        => ActOwnedAsync(Require(run), TaskPreviewOwner.Human, epoch, observationId, actions, ct);

    private Entry AgentEntry(string conversationId, string workingRoot)
        => _active.TryGetValue(conversationId, out var entry) && CodingAppPaths.Same(workingRoot, entry.Run.Binding.WorkingRoot)
            ? entry : throw new ToolCallNotDispatchedException("There is no open preview for the current task checkout.");

    async Task<TaskPreviewAgentObservation> ITaskPreviewAgent.ObserveAsync(string conversationId, string workingRoot, TaskPreviewViewport? viewport, CancellationToken ct, TaskPreviewWaitProgress? waitProgress)
    {
        var entry = AgentEntry(conversationId, workingRoot);
        var epoch = await entry.Control.WaitForAgentAsync(ct, waitProgress).ConfigureAwait(false);
        var observation = await ObserveOwnedAsync(entry, TaskPreviewOwner.Agent, epoch, viewport ?? entry.InputViewport, ct).ConfigureAwait(false);
        return new(entry.Run.RunId, epoch, observation);
    }
    Task<ComputerActionResult> ITaskPreviewAgent.ActAsync(string conversationId, string workingRoot, TaskPreviewAgentAction action, CancellationToken ct)
    {
        var entry = AgentEntry(conversationId, workingRoot);
        if (entry.Run.RunId != action.RunId) return Task.FromResult(Held("The preview run changed. Observe this task's preview again."));
        return ActOwnedAsync(entry, TaskPreviewOwner.Agent, action.Epoch, action.ObservationId, action.Actions, ct);
    }

    private async Task CheckInputAsync(Entry entry, TaskPreviewInputOwnership.Lease lease, CancellationToken ct)
    {
        lease.Check();
        if (!_computerEnabled() || await BindAsync(entry.Run.Binding.TaskId, entry.Run.Binding.WorkingRoot, ct).ConfigureAwait(false) != entry.Run.Binding)
            throw new InvalidOperationException("This preview no longer matches the task checkout.");
        entry.Process.Check();
        lease.Check();
    }

    private async Task<ComputerObservation> ObserveOwnedAsync(Entry entry, TaskPreviewOwner owner, long epoch, TaskPreviewViewport viewport, CancellationToken ct)
    {
        using var lease = entry.Control.Begin(owner, epoch);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, entry.Lifetime.Token);
        var browser = entry.Browser as ITaskPreviewInputBrowser ?? throw new InvalidOperationException("Preview input is unavailable.");
        var observation = await browser.ObserveInputAsync(entry.Run, viewport, token => CheckInputAsync(entry, lease, token), lifetime.Token).ConfigureAwait(false);
        await CheckInputAsync(entry, lease, lifetime.Token).ConfigureAwait(false);
        entry.InputViewport = viewport;
        lease.Complete(observation);
        return observation;
    }

    private static ComputerActionResult Held(string reason) => new(false, 0, null, reason) { NoPhysicalAction = true };

    private async Task<ComputerActionResult> ActOwnedAsync(Entry entry, TaskPreviewOwner owner, long epoch, string observationId,
        IReadOnlyList<ComputerAction> actions, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(observationId) || actions is not { Count: > 0 and <= 16 })
            return Held("Use a fresh observation and one to sixteen preview actions.");
        TaskPreviewInputOwnership.Lease lease;
        try { lease = entry.Control.Begin(owner, epoch, observationId); }
        catch (InvalidOperationException ex) { return Held(ex.Message); }
        using (lease)
        {
            var seen = lease.Previous!;
            bool Inside(double x, double y) => double.IsFinite(x) && x >= 0 && x < seen.Width && double.IsFinite(y) && y >= 0 && y < seen.Height;
            if (actions.Any(a => a is null || a.Path is null || a.Keys is null || a.Path.Count > 256
                || a.Keys.Count > 16 || a.Keys.Any(key => string.IsNullOrEmpty(key) || key.Length > 24)
                || a.Text?.Length > 16000 || a.Path.Any(p => p is null || !Inside(p.X, p.Y))
                || !double.IsFinite(a.ScrollX) || !double.IsFinite(a.ScrollY) || Math.Abs(a.ScrollX) > seen.Width * 4 || Math.Abs(a.ScrollY) > seen.Height * 4
                || ((a.X is not null || a.Y is not null) && !(a.X is { } x && a.Y is { } y && Inside(x, y)))))
                return Held("Preview input exceeds the observed viewport or action limits.");
            var posted = false;
            ComputerActionResult? result = null;
            try
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, entry.Lifetime.Token);
                await CheckInputAsync(entry, lease, lifetime.Token).ConfigureAwait(false);
                var browser = entry.Browser as ITaskPreviewInputBrowser ?? throw new InvalidOperationException("Preview input is unavailable.");
                result = await browser.ActInputAsync(entry.Run, new(seen.SessionId, seen.SurfaceId, seen.ObservationId, actions),
                    token => CheckInputAsync(entry, lease, token), a =>
                    {
                        if (!_computerEnabled() || TaskCreationIdentity.Capture(entry.Run.Binding.WorkingRoot) != entry.Run.Binding.CheckoutIdentity)
                            throw new InvalidOperationException("The task checkout or browser access changed.");
                        entry.Process.Check();
                        lease.Check();
                        if (a.Type is not ("wait" or "screenshot")) posted = true;
                    }, lifetime.Token).ConfigureAwait(false);
                if (result.Observation is not null) await CheckInputAsync(entry, lease, lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The surface preserves its posted-event counts when available. A lost reply after
                // dispatch cannot tell the host whether an input took effect.
                result = result is null
                    ? new(false, 0, null, posted ? "The input outcome could not be confirmed. Observe before continuing." : "Preview input was held before dispatch.")
                        { OutcomeUncertain = posted }
                    : result with { Succeeded = false, Observation = null, Error = "Preview ownership or identity changed after the action." };
            }
            result = result with { NoPhysicalAction = !posted };
            lease.Complete(result.Succeeded ? result.Observation : null, new(result.Succeeded, result.CompletedActions, result.OutcomeUncertain, result.Error));
            return result;
        }
    }
}
