using SwarmCode.Hosting.Scheduling;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Goals;

/// <summary>Opens the saved session in its own workspace, including from Home or while another repo is selected.</summary>
public sealed class GoalEmailDispatcher(WorkspaceSessionCatalog sessions, IScheduledRunWorkspaces workspaces, string ownerProfileIdentity)
{
    public async Task<bool> DispatchAsync(ContinualObjectiveSnapshot goal, CancellationToken ct)
    {
        if (!GoalEmailCoordinator.CanDispatch(goal, ownerProfileIdentity)) return false;
        var session = await sessions.GetAsync(goal.ConversationId, ct).ConfigureAwait(false);
        if (session is null) return false;
        var expectedRoot = CodingGoalPayload.Read(goal).RepositoryRoot ?? session.WorkingRoot ?? session.RepositoryRoot;
        if (!Directory.Exists(expectedRoot) || !Same(expectedRoot, session.WorkingRoot ?? session.RepositoryRoot)) return false;
        if (workspaces is ScheduledRunWorkspaces background && background.TryGetRunner(session.Id) is { } existing)
            return existing.IsGoalRunning || await existing.TryContinueAfterEmailAsync(ct).ConfigureAwait(false);
        // Reuse the host's existing foreground/background workspace pool. No new session or goal is created.
        var lease = await workspaces.AcquireAsync(session.RepositoryRoot, session.Id, ct).ConfigureAwait(false);
        var runner = lease.Runner;
        if (runner.IsGoalRunning) { await lease.ReleaseAsync().ConfigureAwait(false); return true; }
        void OnFinished(TurnResult result)
        {
            if (runner.HasActiveOrQueuedWork) return;
            runner.TurnFinished -= OnFinished;
            // Never dispose a runner from inside its own turn callback.
            _ = Task.Run(async () => await lease.ReleaseAsync().ConfigureAwait(false));
        }
        runner.TurnFinished += OnFinished;
        try
        {
            if (await runner.TryContinueAfterEmailAsync(ct).ConfigureAwait(false)) return true;
        }
        catch
        {
            runner.TurnFinished -= OnFinished;
            await lease.ReleaseAsync().ConfigureAwait(false);
            throw;
        }
        runner.TurnFinished -= OnFinished;
        await lease.ReleaseAsync().ConfigureAwait(false);
        return false;
    }
    private static bool Same(string left, string right) => string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
        Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
