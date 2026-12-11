using SwarmCore.Abstractions.Crm;

namespace SwarmCore.Diagnostics.Support;

public enum ImprovementOriginAction { Wait, RequestRetry, VerifyPassed, VerifyFailed }

/// <summary>Deterministic replay after updates. Host acceptance, never model self-assessment, closes a report.</summary>
public static class ImprovementOriginPolicy
{
    /// <summary>The scheduler must not outrun the origin's durable acceptance boundary after an update.</summary>
    public static bool CanResumeOriginalTask(ImprovementTicket ticket, string installedVersion,
        DateTimeOffset? retryRequestedAt, string? observedRelease)
        => retryRequestedAt is not null && observedRelease == ticket.ReleasedVersion
            && ContainsInstalledRepair(ticket, installedVersion);

    private static bool ContainsInstalledRepair(ImprovementTicket ticket, string installedVersion)
        => ticket.Stage == ImprovementStage.Released
            && ticket.ReleasedPlatforms?.Contains(ticket.Report.Platform, StringComparer.Ordinal) == true
            && Version.TryParse(ticket.ReleasedVersion, out var target)
            && Version.TryParse(installedVersion, out var installed) && installed >= target;

    public static ImprovementOriginAction Decide(ImprovementTicket ticket, string installedVersion,
        int attempt, int reportedAttempt, DateTimeOffset updatedAt, DateTimeOffset? retryRequestedAt,
        bool completed, bool retryable, bool definitivelyFailed)
    {
        if (!ContainsInstalledRepair(ticket, installedVersion)) return ImprovementOriginAction.Wait;
        if (retryRequestedAt is null) return retryable ? ImprovementOriginAction.RequestRetry : ImprovementOriginAction.Wait;
        // Scheduling is idempotent and lease-owned. Recover a crash after persisting the boundary
        // but before the scheduler accepted the request, without changing that proof boundary.
        if (attempt <= reportedAttempt && retryable) return ImprovementOriginAction.RequestRetry;
        if (attempt <= reportedAttempt || updatedAt < retryRequestedAt) return ImprovementOriginAction.Wait;
        return completed ? ImprovementOriginAction.VerifyPassed
            : definitivelyFailed ? ImprovementOriginAction.VerifyFailed : ImprovementOriginAction.Wait;
    }
}
