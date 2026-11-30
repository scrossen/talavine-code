using SwarmCode.Hosting;
using SwarmCode.Hosting.Supervision;
using SwarmCode.Hosting.Scheduling;
using SwarmCode.Hosting.Improvement;
using SwarmCore.Coding.SelfImprovement;
using SwarmCore.Coding.Supervision;

namespace SwarmCode.App.Services;

public sealed class DesktopGoalObservationDefaults;
public sealed record DesktopGoalMaintenance(Func<CancellationToken, Task> CheckAsync);

public sealed partial class AppState
{
    public bool SupervisorSourceRepairBuild
    {
        get
        {
#if DEBUG
            return true;
#else
            return false;
#endif
        }
    }
    public SupervisionStore Supervision { get; private set; } = null!;
    public SupervisorRuntime SupervisorRuntime { get; private set; } = null!;
    public SupervisionState SupervisorState { get; private set; } = new();
    private readonly Dictionary<string, ScheduledRunnerLease> _supervisedRunners = new(StringComparer.Ordinal);

    private void StartSupervisor(Task<bool> startupAcknowledgment, bool observeGoalsByDefault)
    {
        Supervision = new(Paths);
        var attention = new SupervisorAttention(Supervision, (message, ct) => DesktopPlatform.NotifyAttentionAsync(message).WaitAsync(ct),
            ct => DesktopPlatform.ClearAttentionAsync().WaitAsync(ct));
        var supervisor = new GoalSupervisor(Supervision, Goals, ContinueSupervisedAsync, async ct =>
        {
            if (SelfImprovementRebuild?.ReadStatus() is { InProgress: true }) return;
            if (SelfImprovementReporter is { } reporter && AutomaticGoalRepairEnabled())
            {
                var capture = new GoalSelfImprovementCoordinator(reporter, Goals,
                    new SwarmCode.Hosting.Improvement.RelaunchInstalledFixVerifier(Paths), paused: () => Preferences.Current.SelfImprovementPaused);
                var state = await Supervision.ReadAsync(ct).ConfigureAwait(false);
                foreach (var binding in state.Goals)
                    if (await Goals.GetAsync(binding.Id, ct).ConfigureAwait(false) is { } goal
                        && SupervisionPolicy.Intent(goal) == binding.WorkIntentDigest)
                        await capture.ObserveAsync(goal, ct).ConfigureAwait(false);
            }
            TryApplyGoalRepair();
        }, observeGoalsByDefault ? ReadLocalObservationBindingsAsync : null);
        SupervisorRuntime = new(Supervision, DesktopPlatform.InvokeAsync, async ct =>
        {
            await PruneSupervisedRunnersAsync().ConfigureAwait(false);
            var admission = await Supervision.ReadAsync(ct).ConfigureAwait(false);
            if (observeGoalsByDefault && admission is { Mode: SupervisionMode.Off, Generation: 0, ExternalOwner: null })
                admission = await Supervision.UpdateAsync(state =>
                    state is { Mode: SupervisionMode.Off, Generation: 0, ExternalOwner: null }
                        ? SupervisionPolicy.Event(state with { Mode = SupervisionMode.Shadow, Generation = 1 },
                            "Supervision is observing goal progress.", DateTimeOffset.UtcNow)
                        : null, ct).ConfigureAwait(false);
            if (admission.Mode == SupervisionMode.Active && !SupervisorArtifact.Matches(admission))
            {
                await Supervision.UpdateAsync(s => s.Status == "Installed app verification is required." ? null
                    : SupervisionPolicy.Event(s, "Installed app verification is required.", DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
                await supervisor.TickAsync(ct, executionEnabled: false,
                    hostBlocker: "The installed app could not be verified. Automatic continuation is held; saved actions and results are kept.").ConfigureAwait(false);
            }
            else if (SelfImprovementRebuild?.ReadStatus() is not { InProgress: true })
                await supervisor.TickAsync(ct).ConfigureAwait(false);
            await RefreshSupervisionAsync(ct).ConfigureAwait(false);
            if (admission.Mode != SupervisionMode.Off && SupervisorRuntime.OwnsProfile
                && SelfImprovementRebuild?.ReadStatus() is not { InProgress: true } && _goalMaintenance is not null)
                await _goalMaintenance.CheckAsync(ct).ConfigureAwait(false);
        }, () => _broker.PendingRequestIds.Count > 0, ct => SupervisorRepairStartup.VerifyAsync(Paths, startupAcknowledgment, ct), attention.CheckAsync);
    }
    private async Task<IReadOnlyList<SupervisedGoal>> ReadLocalObservationBindingsAsync(CancellationToken ct)
    {
        var bindings = new List<SupervisedGoal>();
        foreach (var contact in (await GoalMailbox.ListAsync(ct).ConfigureAwait(false)).Take(64))
            if (await Goals.GetAsync(contact.GoalId, ct).ConfigureAwait(false) is { Mission: null } goal)
                bindings.Add(new(goal.Id, goal.ConversationId, SupervisionPolicy.Intent(goal)));
        return bindings;
    }
    public async Task RefreshSupervisionAsync(CancellationToken ct = default)
    {
        SupervisorState = await Supervision.ReadAsync(ct).ConfigureAwait(false);
        Changed?.Invoke();
    }
    public async Task ConfigureSupervisionAsync(long generation, SupervisionMode mode, IReadOnlyList<Guid>? goalIds = null,
        string? handoffDigest = null, string? externalOwner = null, CancellationToken ct = default)
    {
        if (mode == SupervisionMode.Off)
        {
            // Stopping must remain possible after an adopted goal was deleted, edited or superseded.
            var stopped = await Supervision.ControlAsync(generation, mode, ct: ct).ConfigureAwait(false);
            await WatchdogRegistration.UninstallAsync(Paths.RootDirectory, stopped.Generation, ct).ConfigureAwait(false);
            await RefreshSupervisionAsync(ct).ConfigureAwait(false);
            return;
        }
        var state = await Supervision.ReadAsync(ct).ConfigureAwait(false);
        if (mode == SupervisionMode.Active && state.ExternalOwner is not null && !state.ExternalOwnerReleased)
            throw new InvalidOperationException("The previous controller has not released supervision.");
        var bindings = new List<SupervisedGoal>();
        foreach (var id in (goalIds ?? state.Goals.Select(g => g.Id).ToArray()).Distinct().Take(65))
        {
            var goal = await Goals.GetAsync(id, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("An adopted goal was removed.");
            if (goal.Mission is not null || (await Goals.GetLatestForConversationAsync(goal.PartitionKey, goal.ConversationId, ct).ConfigureAwait(false))?.Id != id)
                throw new InvalidOperationException("Only a current saved Code goal can be adopted.");
            bindings.Add(new(id, goal.ConversationId, SupervisionPolicy.Intent(goal)));
        }
        if (bindings.Count > 64 || mode == SupervisionMode.Active && bindings.Count == 0)
            throw new InvalidOperationException("Choose between one and 64 existing goals.");
        if (mode == SupervisionMode.Active)
        {
            if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("External watchdog activation is currently verified on macOS.");
            await SupervisorRuntime.PinCurrentArtifactAsync(ct).ConfigureAwait(false);
        }
        if (mode == SupervisionMode.Active)
        {
            // Start the independent observer first. Only a fresh watchdog pulse allows takeover.
            var shadow = await Supervision.ControlAsync(generation, SupervisionMode.Shadow, bindings, handoffDigest, externalOwner, ct).ConfigureAwait(false);
            var registeredAt = DateTimeOffset.UtcNow;
            await WatchdogRegistration.InstallAsync(Environment.ProcessPath!, Paths.RootDirectory, ct).ConfigureAwait(false);
            var until = DateTimeOffset.UtcNow.AddSeconds(20);
            while (DateTimeOffset.UtcNow < until)
            {
                var observed = await Supervision.ReadAsync(ct).ConfigureAwait(false);
                if (observed.Generation != shadow.Generation) throw new InvalidOperationException("A newer control superseded takeover.");
                if (observed.WatchdogAt >= registeredAt && observed.WatchdogGeneration == shadow.Generation && observed.WatchdogHost is { } watchdog
                    && watchdog.Executable == observed.WatchdogExecutable && SupervisorWatchdog.ExactProcess(watchdog))
                {
                    await Supervision.ControlAsync(shadow.Generation, SupervisionMode.Active, ct: ct).ConfigureAwait(false);
                    await RefreshSupervisionAsync(ct).ConfigureAwait(false);
                    return;
                }
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            throw new InvalidOperationException("No fresh watchdog acknowledgment arrived; supervision remains in observation mode.");
        }
        await Supervision.ControlAsync(generation, mode, bindings, handoffDigest, externalOwner, ct).ConfigureAwait(false);
        await RefreshSupervisionAsync(ct).ConfigureAwait(false);
    }
    private async Task<bool> ContinueSupervisedAsync(SupervisedGoal binding, long generation, CancellationToken ct)
    {
        if (_disposing) return false;
        if (TryGetRunner(binding.ConversationId) is { } existing)
            return existing.IsGoalRunning || await existing.TryContinueUnderSupervisionAsync(binding, generation, ct).ConfigureAwait(false);
        var session = await Sessions.GetAsync(binding.ConversationId, ct).ConfigureAwait(false);
        if (session is null) return false;
        lock (_gate) if (_supervisedRunners.Count >= 64) throw new InvalidOperationException("Waiting for existing supervised runners to finish before opening another workspace.");
        var lease = await ScheduledRuns.AcquireAsync(session.RepositoryRoot, session.Id, ct).ConfigureAwait(false);
        lock (_gate) _supervisedRunners[binding.ConversationId] = lease;
        return lease.Runner.IsGoalRunning || await lease.Runner.TryContinueUnderSupervisionAsync(binding, generation, ct).ConfigureAwait(false);
    }
    private async Task PruneSupervisedRunnersAsync()
    {
        ScheduledRunnerLease[] idle;
        lock (_gate) idle = _supervisedRunners.Values.Where(l => !l.Runner.HasActiveOrQueuedWork).ToArray();
        if (idle.Length == 0) return;
        // A user may open/resume a cached background runner. Quiesce admission before disposing it.
        using var admission = _runAdmission.TryQuiesce();
        if (admission is null) return;
        foreach (var lease in idle)
        {
            lock (_gate) _supervisedRunners.Remove(lease.Runner.ConversationId);
            await lease.ReleaseAsync().ConfigureAwait(false);
        }
    }
    private async Task DisposeSupervisedRunnersAsync()
    {
        ScheduledRunnerLease[] leases;
        lock (_gate) { leases = _supervisedRunners.Values.ToArray(); _supervisedRunners.Clear(); }
        foreach (var lease in leases) await lease.ReleaseAsync().ConfigureAwait(false);
    }
}
