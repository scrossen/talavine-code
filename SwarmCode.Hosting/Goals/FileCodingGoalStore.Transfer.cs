using System.Text.Json;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Goals;

public sealed partial class FileCodingGoalStore
{
    public Task<CodingGoalTransferSnapshot> CreateTransferSnapshotAsync(Guid id, long expectedVersion,
        string transferId, string destinationProfile, CancellationToken ct = default)
        => Access((document, _) =>
        {
            CodingGoalTransferPolicy.ValidateId(transferId);
            var row = document.Rows.SingleOrDefault(row => row.Id == id)
                ?? throw new InvalidOperationException("The source goal no longer exists.");
            if (row.Version != expectedVersion || document.DeletedConversations.Contains(row.ConversationId))
                throw new InvalidOperationException("The source goal changed or was removed before transfer.");
            if (UnavailableBodies.Any(key => key.StartsWith(id.ToString("N") + "/", StringComparison.Ordinal)))
                throw new InvalidOperationException("A retained receipt body is unavailable. Restore it before transferring execution.");
            if (CodingGoalPayload.Read(row).EmailWaits.Any(wait => !wait.Acknowledged && wait.State == "Armed"
                && wait.OwnerProfileIdentity is not null && wait.OwnerProfileIdentity != EmailOwnerProfileIdentity))
                throw new InvalidOperationException("An armed email dependency belongs to a different source host profile.");
            var snapshot = new CodingGoalTransferSnapshot(transferId, paths.RootDirectory, Path.GetFullPath(destinationProfile),
                row, CodingGoalTransferPolicy.Digest(row), _time.GetUtcNow());
            CodingGoalTransferPolicy.ValidateSnapshot(snapshot);
            return Task.FromResult(snapshot);
        }, false, ct);

    public Task<ContinualObjectiveSnapshot> StageTransferredAsync(CodingGoalTransferSnapshot snapshot,
        CodingGoalTransferAdmission admission, CancellationToken ct = default)
        => Access((document, _) =>
        {
            CodingGoalTransferPolicy.ValidateSnapshot(snapshot);
            if (CodingGoalTransferPolicy.ProfileDigest(paths.RootDirectory) != CodingGoalTransferPolicy.ProfileDigest(snapshot.DestinationProfile))
                throw new InvalidOperationException("This is not the declared destination profile.");
            if (document.DeletedConversations.Contains(snapshot.Goal.ConversationId))
                throw new InvalidOperationException("The destination conversation was deleted; transfer cannot resurrect it.");
            var existing = document.Rows.SingleOrDefault(row => row.Id == snapshot.Goal.Id);
            if (existing is not null)
            {
                var owner = CodingGoalTransferPolicy.Ownership(existing);
                if (owner?.TransferId == snapshot.TransferId && owner.SnapshotDigest == snapshot.Digest) return Task.FromResult(existing);
                throw new InvalidOperationException("The destination already has a different goal or transfer with this identity.");
            }
            if (document.Rows.Any(row => row.ConversationId == snapshot.Goal.ConversationId))
                throw new InvalidOperationException("The destination conversation already belongs to another goal.");
            var transferred = CodingGoalTransferPolicy.PrepareDestination(snapshot, EmailOwnerProfileIdentity, admission, _time.GetUtcNow());
            document.Rows.Add(transferred);
            return Task.FromResult(transferred);
        }, true, ct, replaceRows: false);

    public Task<ContinualObjectiveSnapshot> RelinquishTransferredAsync(CodingGoalTransferSnapshot snapshot,
        CancellationToken ct = default)
        => RelinquishTransferredAsync(snapshot, null, ct);

    internal Task<ContinualObjectiveSnapshot> RelinquishTransferredAsync(CodingGoalTransferSnapshot snapshot,
        Func<Task>? validateDependencies, CancellationToken ct)
        => Access(async (document, _) =>
        {
            CodingGoalTransferPolicy.ValidateSnapshot(snapshot);
            if (CodingGoalTransferPolicy.ProfileDigest(paths.RootDirectory) != CodingGoalTransferPolicy.ProfileDigest(snapshot.SourceProfile))
                throw new InvalidOperationException("This is not the declared source profile.");
            var index = document.Rows.FindIndex(row => row.Id == snapshot.Goal.Id);
            if (index < 0) throw new InvalidOperationException("The source goal was removed.");
            var current = document.Rows[index];
            var prior = CodingGoalTransferPolicy.Ownership(current);
            if (prior?.TransferId == snapshot.TransferId && prior.State == "Relinquished"
                && prior.SnapshotDigest == snapshot.Digest && current.Status == ContinualObjectiveStatus.Cancelled
                && document.DeletedConversations.Contains(current.ConversationId)) return current;
            if (current.Version != snapshot.Goal.Version || CodingGoalTransferPolicy.Digest(current) != snapshot.Digest)
                throw new InvalidOperationException("A newer source control or writer superseded this transfer.");
            // Ledger writers use this same OS inventory lease. Validate their checked read
            // baseline and relinquish the source in one critical section.
            if (validateDependencies is not null) await validateDependencies().ConfigureAwait(false);
            var owner = new CodingGoalTransferOwnership(snapshot.TransferId, CodingGoalTransferPolicy.ProfileDigest(snapshot.SourceProfile),
                CodingGoalTransferPolicy.ProfileDigest(snapshot.DestinationProfile), snapshot.Digest, "Relinquished");
            var relinquished = current with
            {
                ExecutorPayloadJson = CodingGoalTransferPolicy.WithOwnership(current.ExecutorPayloadJson, owner),
                Status = ContinualObjectiveStatus.Cancelled, NextAttemptAtUtc = null, LeaseOwner = null, LeaseToken = null,
                LeaseExpiresAtUtc = null, CurrentToolName = null, Version = current.Version + 1, UpdatedAtUtc = _time.GetUtcNow(),
                ContinuationFeedback = "Execution ownership was transferred to another profile. This source conversation is retired and must not resume or replay work.",
            };
            document.Rows[index] = relinquished;
            if (!document.DeletedConversations.Contains(current.ConversationId)) document.DeletedConversations.Add(current.ConversationId);
            return relinquished;
        }, true, ct, replaceRows: false);

    public async Task<ContinualObjectiveSnapshot> CommitTransferredAsync(CodingGoalTransferSnapshot snapshot,
        FileCodingGoalStore source, CancellationToken ct = default)
    {
        var relinquished = await source.GetAsync(snapshot.Goal.Id, ct).ConfigureAwait(false);
        var proof = relinquished is null ? null : CodingGoalTransferPolicy.Ownership(relinquished);
        if (relinquished?.Status != ContinualObjectiveStatus.Cancelled || proof?.State != "Relinquished"
            || proof.TransferId != snapshot.TransferId || proof.SnapshotDigest != snapshot.Digest
            || proof.DestinationProfileDigest != CodingGoalTransferPolicy.ProfileDigest(paths.RootDirectory))
            throw new InvalidOperationException("Verified source relinquishment is required before destination ownership.");
        return await Access((document, _) =>
        {
            var index = document.Rows.FindIndex(row => row.Id == snapshot.Goal.Id);
            if (index < 0) throw new InvalidOperationException("The staged destination was removed.");
            var current = document.Rows[index];
            var owner = CodingGoalTransferPolicy.Ownership(current);
            if (owner?.TransferId != snapshot.TransferId || owner.SnapshotDigest != snapshot.Digest)
                throw new InvalidOperationException("A different destination transfer superseded this operation.");
            if (owner.State is "Owned" or "Active") return Task.FromResult(current);
            if (owner.State != "Staged" || current.Status != ContinualObjectiveStatus.Paused || current.LeaseToken is not null)
                throw new InvalidOperationException("The staged destination changed before ownership commit.");
            // Ownership metadata affects the exact email intent. Rebind only the already admitted
            // destination-owned dependencies, preserving account/profile/window and original receipts.
            var payload = CodingGoalTransferPolicy.WithOwnership(current.ExecutorPayloadJson, owner with { State = "Owned" });
            var owned = current with { ExecutorPayloadJson = payload, Version = current.Version + 1, UpdatedAtUtc = _time.GetUtcNow() };
            var typed = CodingGoalPayload.Read(owned);
            var node = System.Text.Json.Nodes.JsonNode.Parse(payload)!.AsObject();
            var intent = CodingGoalEmailWait.IntentFor(owned);
            node[nameof(CodingGoalPayload.EmailWaits)] = JsonSerializer.SerializeToNode(typed.EmailWaits.Select(wait =>
                wait.OwnerProfileIdentity == EmailOwnerProfileIdentity && !wait.Acknowledged && wait.State == "Armed"
                    ? wait with { Intent = intent } : wait).ToArray());
            owned = owned with { ExecutorPayloadJson = node.ToJsonString() };
            document.Rows[index] = owned;
            return Task.FromResult(owned);
        }, true, ct, replaceRows: false).ConfigureAwait(false);
    }

    /// <summary>First trusted host activation of the committed transfer. Ordinary user controls retain their normal email invalidation rules.</summary>
    public Task<ContinualObjectiveSnapshot> ActivateTransferredAsync(Guid id, long expectedVersion, string transferId,
        DateTimeOffset now, CancellationToken ct = default)
        => Access((document, _) =>
        {
            var index = document.Rows.FindIndex(row => row.Id == id);
            if (index < 0) throw new InvalidOperationException("The transferred goal was removed.");
            var current = document.Rows[index];
            var owner = CodingGoalTransferPolicy.Ownership(current);
            if (owner?.TransferId != transferId || document.DeletedConversations.Contains(current.ConversationId))
                throw new InvalidOperationException("This goal is not owned by the declared transfer.");
            if (owner.State == "Active") return Task.FromResult(current);
            var payload = CodingGoalPayload.Read(current);
            var priorIntent = CodingGoalEmailWait.IntentFor(current);
            if (current.Version != expectedVersion || owner.State != "Owned" || current.Status != ContinualObjectiveStatus.Paused
                || current.LeaseToken is not null || current.LeaseOwner is not null || current.LeaseExpiresAtUtc is not null
                || payload.EmailWaits.Any(wait => !wait.Acknowledged && wait.State == "Armed"
                    && (wait.OwnerProfileIdentity != EmailOwnerProfileIdentity || wait.Intent != priorIntent)))
                throw new InvalidOperationException("The committed destination or its dependency intent changed before first activation.");
            var node = System.Text.Json.Nodes.JsonNode.Parse(CodingGoalTransferPolicy.WithOwnership(current.ExecutorPayloadJson,
                owner with { State = "Active" }))!.AsObject();
            node[nameof(CodingGoalPayload.LastUserControl)] = JsonSerializer.SerializeToNode(new CodingGoalUserControl(id,
                CodingGoalControl.Resume, now, current.Version + 1, current.Status, ContinualObjectiveStatus.RetryScheduled));
            var activated = current with
            {
                ExecutorPayloadJson = node.ToJsonString(), Status = ContinualObjectiveStatus.RetryScheduled,
                NextAttemptAtUtc = now, Version = current.Version + 1, UpdatedAtUtc = now,
            };
            var intent = CodingGoalEmailWait.IntentFor(activated);
            node[nameof(CodingGoalPayload.EmailWaits)] = JsonSerializer.SerializeToNode(payload.EmailWaits.Select(wait =>
                !wait.Acknowledged && wait.State == "Armed" ? wait with { Intent = intent } : wait).ToArray());
            activated = activated with { ExecutorPayloadJson = node.ToJsonString() };
            document.Rows[index] = activated;
            return Task.FromResult(activated);
        }, true, ct, replaceRows: false);

    /// <summary>Trusted restart continuation after the owning host's ordinary Pause, with fresh exact dependency admission.</summary>
    public Task<ContinualObjectiveSnapshot> ResumeTransferredAsync(Guid id, long expectedPausedVersion, string transferId,
        CodingGoalTransferAdmission admission, DateTimeOffset now, CancellationToken ct = default)
        => Access((document, _) =>
        {
            CodingGoalTransferPolicy.ValidateId(transferId);
            if (string.IsNullOrWhiteSpace(admission.QuiescenceEvidence) || admission.QuiescenceEvidence.Length > 4000
                || string.IsNullOrWhiteSpace(admission.DependencyEvidence) || admission.DependencyEvidence.Length > 4000
                || admission.EmailScopes is null || admission.EmailScopes.Count > 32)
                throw new InvalidOperationException("Fresh host and exact dependency admission are required for restart continuation.");
            var index = document.Rows.FindIndex(row => row.Id == id);
            if (index < 0) throw new InvalidOperationException("The transferred goal was removed.");
            var current = document.Rows[index];
            var owner = CodingGoalTransferPolicy.Ownership(current);
            var payload = CodingGoalPayload.Read(current);
            var control = payload.LastUserControl;
            var live = payload.EmailWaits.Where(wait => !wait.Acknowledged && wait.State == "Armed").ToArray();
            var latest = document.Rows.Where(row => row.ConversationId == current.ConversationId && row.PartitionKey == current.PartitionKey)
                .OrderByDescending(row => row.CreatedAtUtc).ThenByDescending(row => row.UpdatedAtUtc).FirstOrDefault();
            if (current.Version != expectedPausedVersion || latest?.Id != id || document.DeletedConversations.Contains(current.ConversationId)
                || owner?.TransferId != transferId || owner.State != "Active"
                || owner.DestinationProfileDigest != CodingGoalTransferPolicy.ProfileDigest(paths.RootDirectory)
                || current.Status != ContinualObjectiveStatus.Paused || current.LeaseOwner is not null
                || current.LeaseToken is not null || current.LeaseExpiresAtUtc is not null
                || control is null || control.GoalId != id || control.Control != CodingGoalControl.Pause
                || control.ResultingStatus != ContinualObjectiveStatus.Paused || control.GoalVersion != current.Version || control.AtUtc > now
                || live.Length != admission.EmailScopes.Count
                || live.Any(wait => wait.OwnerProfileIdentity != EmailOwnerProfileIdentity
                    || !admission.EmailScopes.Contains(new CodingGoalEmailTransferScope(wait.Id, wait.App, wait.ProfileIdentity,
                        wait.Criteria.AccountId, wait.Intent))))
                throw new InvalidOperationException("The exact transferred pause or its admitted dependency scope changed before restart continuation.");
            var node = ReadPayloadObject(current);
            node[nameof(CodingGoalPayload.LastUserControl)] = JsonSerializer.SerializeToNode(new CodingGoalUserControl(id,
                CodingGoalControl.Resume, now, current.Version + 1, current.Status, ContinualObjectiveStatus.RetryScheduled));
            node.Remove(nameof(CodingGoalPayload.RepairBlocker));
            node.Remove(nameof(CodingGoalPayload.RepairContinuation));
            node[nameof(CodingGoalPayload.RepairObservationAfterAttempt)] = current.AttemptCount;
            var resumed = current with
            {
                ExecutorPayloadJson = node.ToJsonString(), Status = ContinualObjectiveStatus.RetryScheduled,
                NextAttemptAtUtc = now, Version = current.Version + 1, UpdatedAtUtc = now,
                LeaseOwner = null, LeaseToken = null, LeaseExpiresAtUtc = null, CurrentToolName = null,
                ContinuationFeedback = current.ContinuationFeedback == "Paused by the user." ? null : current.ContinuationFeedback,
            };
            var intent = CodingGoalEmailWait.IntentFor(resumed);
            node[nameof(CodingGoalPayload.EmailWaits)] = JsonSerializer.SerializeToNode(payload.EmailWaits.Select(wait =>
                !wait.Acknowledged && wait.State == "Armed" ? wait with { Intent = intent } : wait).ToArray());
            resumed = resumed with { ExecutorPayloadJson = node.ToJsonString() };
            document.Rows[index] = resumed;
            return Task.FromResult(resumed);
        }, true, ct, replaceRows: false);
}
