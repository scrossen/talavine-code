namespace SwarmCore.Agent.Communication;

/// <summary>Save these original criteria in the goal checkpoint; retries do not advance SinceUtc.</summary>
public sealed record ExternalMessageWaitCriteria(Guid AccountId, string Sender, DateTimeOffset SinceUtc,
    DateTimeOffset DeadlineUtc, string? SubjectContains = null, string? ThreadKey = null);

/// <summary>Source references only. A match is not authentication proof or permission to act.</summary>
public sealed record ExternalMessageEvidence(Guid AccountId, Guid MessageId, string Sender,
    DateTimeOffset ReceivedAtUtc, string? Subject, string? ThreadKey);

public sealed record ExternalMessageProbe(IReadOnlyList<ExternalMessageEvidence> Messages, bool Complete = true);
public sealed record ExternalMessageWaitResult(string Status, ExternalMessageWaitCriteria Criteria,
    IReadOnlyList<ExternalMessageEvidence> Messages, bool Complete);

/// <summary>Host-neutral bounded waiting. The host owns mailbox access, sync and checkpoint persistence.</summary>
public static class ExternalMessageWait
{
    public static async Task<ExternalMessageWaitResult> RunAsync(ExternalMessageWaitCriteria criteria,
        Func<CancellationToken, Task<ExternalMessageProbe>> probe, TimeSpan wait,
        CancellationToken ct = default, TimeProvider? timeProvider = null)
    {
        if (criteria.AccountId == Guid.Empty || string.IsNullOrWhiteSpace(criteria.Sender)
            || criteria.DeadlineUtc <= criteria.SinceUtc)
            throw new ArgumentException("An account, exact sender and increasing UTC time window are required.");
        if (wait < TimeSpan.Zero || wait > TimeSpan.FromSeconds(25))
            throw new ArgumentOutOfRangeException(nameof(wait));
        var time = timeProvider ?? TimeProvider.System;
        var started = time.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // Probe before testing the deadline: an on-time reply may already have arrived before restart.
            var result = await probe(ct).ConfigureAwait(false);
            var matches = result.Messages.Where(message => message.AccountId == criteria.AccountId
                && string.Equals(message.Sender, criteria.Sender, StringComparison.OrdinalIgnoreCase)
                && message.ReceivedAtUtc >= criteria.SinceUtc && message.ReceivedAtUtc <= criteria.DeadlineUtc
                && (string.IsNullOrEmpty(criteria.SubjectContains)
                    || message.Subject?.Contains(criteria.SubjectContains, StringComparison.OrdinalIgnoreCase) == true)
                && (string.IsNullOrEmpty(criteria.ThreadKey) || message.ThreadKey == criteria.ThreadKey))
                .DistinctBy(message => message.MessageId).ToArray();
            if (matches.Length > 0) return new("matched", criteria, matches, result.Complete);
            if (!result.Complete) return new("incomplete", criteria, [], false);
            var remaining = criteria.DeadlineUtc - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero) return new("expired", criteria, [], true);
            var budget = wait - time.GetElapsedTime(started);
            if (budget <= TimeSpan.Zero) return new("waiting", criteria, [], true);
            await Task.Delay(new[] { remaining, budget, TimeSpan.FromSeconds(2) }.Min(), time, ct).ConfigureAwait(false);
        }
    }
}
