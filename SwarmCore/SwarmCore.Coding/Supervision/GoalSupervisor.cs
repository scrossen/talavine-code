using SwarmCore.Coding.Goals;
using SwarmCore.Coding.SelfImprovement;

namespace SwarmCore.Coding.Supervision;

public sealed class SupervisedGoalDeferredException(string message) : InvalidOperationException(message);

/// <summary>Independent checkpoint cadence. Host adapters reuse repair and continuation contracts;
/// this coordinator never edits source, resolves receipts or creates another goal/executor.</summary>
public sealed class GoalSupervisor(ISupervisionStateStore store, ICodingGoalStore goals,
    Func<SupervisedGoal, long, CancellationToken, Task<bool>> continueGoal,
    Func<CancellationToken, Task> repairCheckpoint,
    Func<CancellationToken, Task<IReadOnlyList<SupervisedGoal>>>? observeLocalGoals = null)
{
    public async Task TickAsync(CancellationToken ct = default, bool executionEnabled = true, string? hostBlocker = null)
    {
        var initial = await store.ReadAsync(ct).ConfigureAwait(false);
        if (initial.Mode == SupervisionMode.Off || initial.Exit != SupervisorExit.Running) return;
        var admitted = executionEnabled && initial.Mode == SupervisionMode.Active && (initial.ExternalOwner is null || initial.ExternalOwnerReleased);
        if (admitted) await repairCheckpoint(ct).ConfigureAwait(false);
        var observations = new List<GoalSupervisionObservation>();
        var bindings = initial.Mode == SupervisionMode.Shadow && observeLocalGoals is not null
            ? initial.Goals.Concat(await observeLocalGoals(ct).ConfigureAwait(false)).DistinctBy(goal => goal.Id)
            : initial.Goals;
        foreach (var binding in bindings.Take(64))
        {
            var current = await goals.GetAsync(binding.Id, ct).ConfigureAwait(false);
            if (current is null)
            { observations.Add(new(binding.Id, 0, "Unavailable", "The goal was removed; no work will start.", DateTimeOffset.UtcNow)); continue; }
            if ((await goals.GetLatestForConversationAsync(CodingGoalOrchestrator.Partition, binding.ConversationId, ct).ConfigureAwait(false))?.Id != binding.Id)
            { observations.Add(new(binding.Id, current.Version, "Superseded", "A newer goal owns this conversation.", DateTimeOffset.UtcNow)); continue; }
            var allowed = SupervisionPolicy.CanContinue(binding, current, DateTimeOffset.UtcNow);
            var plan = binding.WorkIntentDigest != SupervisionPolicy.Intent(current) ? "The goal's intent changed; inspect adoption before continuing."
                : allowed ? admitted ? "Continue through the existing runner and receipt checks." : "A continuation is due; observation mode will not start it."
                : current.Status switch
                {
                    SwarmCore.Agent.Continual.ContinualObjectiveStatus.Paused => "Preserve the user's pause.",
                    SwarmCore.Agent.Continual.ContinualObjectiveStatus.Uncertain => "Saved actions need outcome verification; no replay is authorized.",
                    SwarmCore.Agent.Continual.ContinualObjectiveStatus.WaitingForInput => "Wait for the existing input dependency.",
                    SwarmCore.Agent.Continual.ContinualObjectiveStatus.InProgress => "The existing worker owns the valid lease.",
                    _ => "Keep the saved state; inspect linked progress and repairs for details."
                };
            observations.Add(new(binding.Id, current.Version, current.Status.ToString(), plan, DateTimeOffset.UtcNow));
            var control = await store.ReadAsync(ct).ConfigureAwait(false);
            if (!admitted || control.Generation != initial.Generation || control.Mode != SupervisionMode.Active
                || control.Exit != SupervisorExit.Running || control.ExternalOwner is not null && !control.ExternalOwnerReleased) continue;
            if (allowed)
            {
                bool continued;
                try { continued = await continueGoal(binding, initial.Generation, ct).ConfigureAwait(false); }
                catch (SupervisedGoalDeferredException)
                {
                    observations[^1] = new(binding.Id, current.Version, "WaitingForRunner",
                        "Waiting for the existing conversation's current work or plan review. No second runner was started.", DateTimeOffset.UtcNow);
                    continue;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { continued = false; }
                if (!continued && await goals.GetAsync(binding.Id, ct).ConfigureAwait(false) is { } latest
                    && SupervisionPolicy.CanContinue(binding, latest, DateTimeOffset.UtcNow))
                    observations[^1] = new(binding.Id, latest.Version, "ContinuationHeld",
                        "The existing runner could not continue this goal. Check its saved issue and supervision; earlier actions are kept.", DateTimeOffset.UtcNow);
            }
        }
        await store.UpdateAsync(s => s.Generation == initial.Generation ? s with { GoalObservations = observations.ToArray(),
            CheckpointAt = DateTimeOffset.UtcNow, CheckpointBlocker = hostBlocker } : null, ct).ConfigureAwait(false);
    }
}
