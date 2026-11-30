using System.Text.Json;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Goals;

public sealed partial class FileCodingGoalStore
{
    public string EmailOwnerProfileIdentity => GoalEmailOwnerIdentity.ForProfile(paths.RootDirectory);
    public Task<CodingGoalEmailWait> RegisterEmailWaitAsync(Guid id, string leaseToken, string key, string app,
        string profileIdentity, ExternalMessageWaitCriteria criteria, string pendingStep, bool suspend, CancellationToken ct = default)
        => Access((document, _) =>
        {
            var row = document.Rows.SingleOrDefault(r => r.Id == id);
            if (row is null || row.Status != ContinualObjectiveStatus.InProgress || row.LeaseToken != leaseToken
                || !(row.LeaseExpiresAtUtc > _time.GetUtcNow())) throw new UnauthorizedAccessException("Only this goal's current worker can register an email dependency.");
            if (string.IsNullOrWhiteSpace(key) || key.Length > 100 || string.IsNullOrWhiteSpace(app)
                || app.Length > 100 || profileIdentity.Length != 64 || profileIdentity.Any(c => !Uri.IsHexDigit(c)) || criteria.Sender?.Length > 512
                || criteria.SubjectContains?.Length > 1000 || criteria.ThreadKey?.Length > 1000 || criteria.AccountId == Guid.Empty || string.IsNullOrWhiteSpace(criteria.Sender)
                || criteria.DeadlineUtc <= criteria.SinceUtc || string.IsNullOrWhiteSpace(pendingStep) || pendingStep.Length > 1000)
                throw new ArgumentException("An idempotency key, app/profile, exact account/sender/window and short pending step are required.");
            var waits = CodingGoalPayload.Read(row).EmailWaits.ToList();
            var intent = CodingGoalEmailWait.IntentFor(row);
            var prior = waits.SingleOrDefault(w => w.Id == key);
            if (prior is not null)
            {
                if (prior.OwnerProfileIdentity != EmailOwnerProfileIdentity || prior.App != app || prior.ProfileIdentity != profileIdentity || prior.Criteria != criteria
                    || prior.PendingStep != pendingStep || prior.SuspendWhenIdle != suspend || prior.Intent != intent)
                    throw new InvalidOperationException("This wait key already belongs to different criteria or an older objective. Use a new key.");
                return Task.FromResult(prior);
            }
            // Bounded diagnostic history; never evict a live dependency or an unread notice.
            waits.RemoveAll(w => w.Acknowledged || w.Intent != intent || w.OwnerProfileIdentity != EmailOwnerProfileIdentity);
            if (waits.Count >= 32) throw new InvalidOperationException("This goal already has 32 outstanding email dependencies.");
            var saved = new CodingGoalEmailWait(key, app, profileIdentity, criteria, pendingStep, suspend, intent) { OwnerProfileIdentity = EmailOwnerProfileIdentity };
            waits.Add(saved);
            var payload = ReadPayloadObject(row);
            payload[nameof(CodingGoalPayload.EmailWaits)] = JsonSerializer.SerializeToNode(waits);
            document.Rows[document.Rows.IndexOf(row)] = row with { ExecutorPayloadJson = payload.ToJsonString(), Version = row.Version + 1 };
            return Task.FromResult(saved);
        }, true, ct, replaceRows: false);

    public Task<bool> ObserveEmailAsync(Guid id, CodingGoalEmailWait baseline, string state,
        IReadOnlyList<ExternalMessageEvidence> evidence, CancellationToken ct = default)
        => Access((document, _) =>
        {
            var row = document.Rows.SingleOrDefault(r => r.Id == id);
            if (row is null || row.Status is ContinualObjectiveStatus.Paused or ContinualObjectiveStatus.Cancelled
                || ContinualObjectiveStateMachine.IsTerminal(row.Status) || row.PausedByParentId is not null
                || CodingGoalEmailWait.IntentFor(row) != baseline.Intent) return Task.FromResult(false);
            var current = CodingGoalPayload.Read(row);
            var waits = current.EmailWaits.ToList();
            var index = waits.FindIndex(w => w.Id == baseline.Id && w == baseline);
            if (baseline.OwnerProfileIdentity != EmailOwnerProfileIdentity || index < 0 || baseline.State != "Armed" || state is not ("Matched" or "Expired")) return Task.FromResult(false);
            if (state == "Expired" && _time.GetUtcNow() < baseline.Criteria.DeadlineUtc) return Task.FromResult(false);
            if (state == "Matched" && (evidence.Count == 0 || evidence.Count > 200 || evidence.Any(e => e.AccountId != baseline.Criteria.AccountId
                || !string.Equals(e.Sender, baseline.Criteria.Sender, StringComparison.OrdinalIgnoreCase)
                || e.ReceivedAtUtc < baseline.Criteria.SinceUtc || e.ReceivedAtUtc > baseline.Criteria.DeadlineUtc
                || baseline.Criteria.ThreadKey is { Length: > 0 } thread && e.ThreadKey != thread))) return Task.FromResult(false);
            waits[index] = baseline with { State = state, Messages = evidence.Select(e => e with { Subject = null }).ToArray() };
            var payload = ReadPayloadObject(row);
            payload[nameof(CodingGoalPayload.EmailWaits)] = JsonSerializer.SerializeToNode(waits);
            var schedule = (current.EmailWaitParked && row.Status == ContinualObjectiveStatus.WaitingForInput
                    || row.Status == ContinualObjectiveStatus.RetryScheduled)
                && row.LeaseToken is null && row.ExternalDependency is null && row.TargetClarification is null
                && row.ConstraintConflict is null && row.IntegrationConflict is null;
            if (schedule)
            {
                payload[nameof(CodingGoalPayload.EmailWaitParked)] = false;
                payload[nameof(CodingGoalPayload.EmailWakePending)] = true;
            }
            document.Rows[document.Rows.IndexOf(row)] = row with
            {
                ExecutorPayloadJson = payload.ToJsonString(), Version = row.Version + 1,
                Status = schedule ? ContinualObjectiveStatus.RetryScheduled : row.Status,
                NextAttemptAtUtc = schedule ? _time.GetUtcNow() : row.NextAttemptAtUtc,
                ContinuationFeedback = schedule ? CodingGoalEmailWait.Guidance : row.ContinuationFeedback,
            };
            return Task.FromResult(true);
        }, true, ct, replaceRows: false);

    public Task<bool> AcknowledgeEmailAsync(Guid id, string leaseToken, string waitId, CancellationToken ct = default)
        => ChangeEmailWaitAsync(id, leaseToken, waitId, false, ct);

    public Task<bool> CancelEmailWaitAsync(Guid id, string leaseToken, string waitId, CancellationToken ct = default)
        => ChangeEmailWaitAsync(id, leaseToken, waitId, true, ct);

    private Task<bool> ChangeEmailWaitAsync(Guid id, string leaseToken, string waitId, bool cancel, CancellationToken ct)
        => Access((document, _) =>
        {
            var row = document.Rows.SingleOrDefault(r => r.Id == id);
            if (row is null || row.Status != ContinualObjectiveStatus.InProgress || row.LeaseToken != leaseToken
                || !(row.LeaseExpiresAtUtc > _time.GetUtcNow())) return Task.FromResult(false);
            var waits = CodingGoalPayload.Read(row).EmailWaits.ToList();
            var index = waits.FindIndex(w => w.Id == waitId && (CodingGoalEmailWait.HasNotice(w) || cancel && w.State == "Armed")
                && w.OwnerProfileIdentity == EmailOwnerProfileIdentity && w.Intent == CodingGoalEmailWait.IntentFor(row));
            if (index < 0) return Task.FromResult(false);
            waits[index] = waits[index] with { Acknowledged = true, State = cancel ? "Cancelled" : waits[index].State };
            var payload = ReadPayloadObject(row);
            payload[nameof(CodingGoalPayload.EmailWaits)] = JsonSerializer.SerializeToNode(waits);
            document.Rows[document.Rows.IndexOf(row)] = row with { ExecutorPayloadJson = payload.ToJsonString(), Version = row.Version + 1 };
            return Task.FromResult(true);
        }, true, ct, replaceRows: false);

    public Task DisarmForeignEmailWaitsAsync(Guid id, CancellationToken ct = default)
        => Access((document, _) =>
        {
            var row = document.Rows.SingleOrDefault(r => r.Id == id);
            if (row is null) return Task.FromResult(false);
            var current = CodingGoalPayload.Read(row);
            if (!current.EmailWaits.Any(w => !w.Acknowledged && w.OwnerProfileIdentity != EmailOwnerProfileIdentity)) return Task.FromResult(false);
            var waits = current.EmailWaits.Select(w => w.OwnerProfileIdentity == EmailOwnerProfileIdentity ? w
                : w with { State = "ProfileChanged", Acknowledged = true }).ToArray();
            var own = waits.Any(w => w.OwnerProfileIdentity == EmailOwnerProfileIdentity && !w.Acknowledged);
            var payload = ReadPayloadObject(row);
            payload[nameof(CodingGoalPayload.EmailWaits)] = JsonSerializer.SerializeToNode(waits);
            if (!own)
            {
                payload[nameof(CodingGoalPayload.EmailWaitParked)] = false;
                payload[nameof(CodingGoalPayload.EmailWakePending)] = false;
            }
            document.Rows[document.Rows.IndexOf(row)] = row with { ExecutorPayloadJson = payload.ToJsonString(), Version = row.Version + 1,
                LastFailure = !own && current.EmailWaitParked && row.Status == ContinualObjectiveStatus.WaitingForInput
                    ? "The saved email dependency belongs to another Code profile. It was retained as history and cannot run here." : row.LastFailure };
            return Task.FromResult(true);
        }, true, ct, replaceRows: false);

    /// <summary>Recover only this dependency's stale worker lease, retaining all effect receipts for normal inspection.</summary>
    public Task<bool> RecoverEmailWaitAsync(Guid id, CancellationToken ct = default)
        => Access((document, _) =>
        {
            var row = document.Rows.SingleOrDefault(r => r.Id == id);
            if (row is null || row.Status != ContinualObjectiveStatus.InProgress || row.LeaseExpiresAtUtc is not { } expiry || expiry > _time.GetUtcNow()
                || row.Mission is not null || row.PausedByParentId is not null || row.ExternalDependency is not null
                || row.TargetClarification is not null || row.ConstraintConflict is not null || row.IntegrationConflict is not null)
                return Task.FromResult(false);
            var current = CodingGoalPayload.Read(row);
            var waits = current.EmailWaits.Where(w => w.OwnerProfileIdentity == EmailOwnerProfileIdentity && w.Intent == CodingGoalEmailWait.IntentFor(row)).ToArray();
            var notice = waits.Any(CodingGoalEmailWait.HasNotice)
                || current.EmailWakePending && waits.Any(w => w.State is "Matched" or "Expired");
            var suspend = waits.Any(w => w.State == "Armed" && w.SuspendWhenIdle);
            if (!notice && !suspend) return Task.FromResult(false);
            var payload = ReadPayloadObject(row);
            payload[nameof(CodingGoalPayload.EmailWaitParked)] = !notice;
            payload[nameof(CodingGoalPayload.EmailWakePending)] = notice;
            document.Rows[document.Rows.IndexOf(row)] = row with
            {
                ExecutorPayloadJson = payload.ToJsonString(), Version = row.Version + 1,
                Status = notice ? ContinualObjectiveStatus.RetryScheduled : ContinualObjectiveStatus.WaitingForInput,
                NextAttemptAtUtc = notice ? _time.GetUtcNow() : null, LeaseOwner = null, LeaseToken = null, LeaseExpiresAtUtc = null,
                ContinuationFeedback = CodingGoalEmailWait.Guidance,
            };
            return Task.FromResult(true);
        }, true, ct, replaceRows: false);

    private ContinualObjectiveTransition EmailWaitTransition(ContinualObjectiveSnapshot row, ContinualObjectiveTransition transition, out string? payloadJson)
    {
        payloadJson = null;
        if (transition.Status is not (ContinualObjectiveStatus.Completed or ContinualObjectiveStatus.RetryScheduled)
            || row.Mission is not null || row.ExternalDependency is not null || row.TargetClarification is not null
            || row.ConstraintConflict is not null || row.IntegrationConflict is not null || row.PausedByParentId is not null) return transition;
        var waits = CodingGoalPayload.Read(row).EmailWaits.Where(w => w.OwnerProfileIdentity == EmailOwnerProfileIdentity && w.Intent == CodingGoalEmailWait.IntentFor(row)).ToArray();
        var notice = waits.Any(CodingGoalEmailWait.HasNotice);
        var suspend = waits.Any(w => w.State == "Armed" && w.SuspendWhenIdle);
        if (!notice && !suspend)
        {
            if (CodingGoalPayload.Read(row).EmailWakePending)
            {
                var cleared = ReadPayloadObject(row);
                cleared[nameof(CodingGoalPayload.EmailWakePending)] = false;
                cleared[nameof(CodingGoalPayload.EmailWaitParked)] = false;
                payloadJson = cleared.ToJsonString();
            }
            return transition;
        }
        // The store transition owns execution state; only these payload fields are patched here.
        var payload = ReadPayloadObject(row);
        payload[nameof(CodingGoalPayload.EmailWaitParked)] = !notice;
        payload[nameof(CodingGoalPayload.EmailWakePending)] = notice;
        payloadJson = payload.ToJsonString();
        return transition with { Status = notice ? ContinualObjectiveStatus.RetryScheduled : ContinualObjectiveStatus.WaitingForInput,
            NextAttemptAtUtc = notice ? _time.GetUtcNow() : null, ReleaseLease = true,
            ContinuationFeedback = CodingGoalEmailWait.Guidance,
            LastFailure = notice ? null : "Waiting for the registered email response; Code will continue when it arrives." };
    }
}
