namespace SwarmCore.Diagnostics.LogStorms;

public enum DiagnosticNoticeSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// A user-facing notice the host renders however it likes (notification
/// center, toast, tray). <see cref="SourceId"/> groups notices so a later
/// notice can retire the earlier one.
/// </summary>
public sealed record DiagnosticNotice(
    string Title,
    string Body,
    DiagnosticNoticeSeverity Severity,
    string SourceId);

/// <summary>
/// What the host's repair agent reported. <see cref="RemainsActive"/> means
/// the host retained the work (durable objective still running) even though
/// this call returned.
/// </summary>
public sealed record LogStormRepairResult(
    bool Success,
    string Summary,
    bool RemainsActive = false);

/// <summary>
/// Host seam for everything the storm supervisor needs from the application:
/// the kill switch, a way to run an autonomous repair goal, an optional
/// deterministic repair step, and user notices. Kept behind an interface so
/// the supervisor's decisions are app-agnostic and testable without DI.
/// </summary>
public interface ILogStormRepairRuntime
{
    Task<bool> IsRepairEnabledAsync(CancellationToken ct);

    /// <summary>
    /// Give the host first refusal before an agent is spent. Return a result
    /// to settle the cluster without an agent (for example: the storm says no
    /// LLM route exists, and the host restarted the local runtime); return
    /// null to proceed to the agent.
    /// </summary>
    Task<LogStormRepairResult?> TryDeterministicRepairAsync(
        IReadOnlyList<LogStormIncident> cluster,
        CancellationToken ct)
        => Task.FromResult<LogStormRepairResult?>(null);

    /// <summary>Run the goal to completion with an autonomous, unattended agent.</summary>
    Task<LogStormRepairResult> SolveAsync(string goal, CancellationToken ct);

    Task NotifyAsync(DiagnosticNotice notice, CancellationToken ct);

    Task DismissNoticesAsync(string sourceId, CancellationToken ct);
}
