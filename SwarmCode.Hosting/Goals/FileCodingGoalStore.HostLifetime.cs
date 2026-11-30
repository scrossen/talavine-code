using System.Text.Json;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Supervision;

namespace SwarmCode.Hosting.Goals;

public sealed partial class FileCodingGoalStore
{
    private const int MaximumHostSuspensionPayloadCharacters = 1_048_576;
    public Task<IReadOnlyList<ContinualObjectiveSnapshot>> ListHostSuspensionsAsync(CancellationToken ct = default)
        => Access<IReadOnlyList<ContinualObjectiveSnapshot>>((document, _) => Task.FromResult<IReadOnlyList<ContinualObjectiveSnapshot>>(
            document.Rows.Where(row => CodingGoalPayload.Read(row).HostSuspension is not null).ToArray()), false, ct);

    public Task<bool> TrySuspendForHostExitAsync(Guid id, long expectedVersion, string claimOwner,
        CodingGoalHostExit host, DateTimeOffset now, CancellationToken ct = default)
        => Mutate(id, expectedVersion, row =>
        {
            if (!ValidHost(host) || host.RequestedAtUtc > now || now - host.RequestedAtUtc > TimeSpan.FromMinutes(30)
                || row.PartitionKey != CodingGoalOrchestrator.Partition || row.ExecutorKey != CodingGoalOrchestrator.ExecutorKey
                || row.Mission is not null || row.PausedByParentId is not null
                || row.Status is not (ContinualObjectiveStatus.InProgress or ContinualObjectiveStatus.RetryScheduled or ContinualObjectiveStatus.VerificationPending)
                || row.LeaseOwner is not null && row.LeaseOwner != claimOwner
                || row.ExecutorPayloadJson?.Length > MaximumHostSuspensionPayloadCharacters
                || CodingGoalPayload.Read(row).HostSuspension is not null)
                return null;
            var payload = ReadPayloadObject(row);
            payload[nameof(CodingGoalPayload.HostSuspension)] = JsonSerializer.SerializeToNode(new CodingGoalHostSuspension(
                host, row.Version + 1, SupervisionPolicy.Intent(row), row.Status)
                { OriginalPayloadCaptured = true, OriginalExecutorPayloadJson = row.ExecutorPayloadJson });
            return row with
            {
                ExecutorPayloadJson = payload.ToJsonString(), Status = ContinualObjectiveStatus.Paused,
                NextAttemptAtUtc = null, LeaseOwner = null, LeaseToken = null, LeaseExpiresAtUtc = null,
                CurrentToolName = null, Version = row.Version + 1, UpdatedAtUtc = now,
            };
        }, ct, requireCurrentGoal: true);

    /// <summary>Trusted owning-host startup only. A changed row, user control, live former process or stale dependency stays held.</summary>
    public Task<bool> TryResumeAfterHostExitAsync(Guid id, long expectedVersion, string hostExitId,
        IReadOnlyList<CodingGoalEmailTransferScope> admittedEmailScopes, DateTimeOffset now, CancellationToken ct = default)
        => Mutate(id, expectedVersion, row =>
        {
            var payload = CodingGoalPayload.Read(row);
            var marker = payload.HostSuspension;
            if (marker is null || marker.Host.Id != hostExitId || marker.SuspendedVersion != row.Version
                || !ValidHost(marker.Host) || marker.Host.RequestedAtUtc > now
                || marker.WorkIntentDigest != SupervisionPolicy.Intent(row)
                || row.PartitionKey != CodingGoalOrchestrator.Partition || row.ExecutorKey != CodingGoalOrchestrator.ExecutorKey
                || row.Mission is not null || row.PausedByParentId is not null || row.Status != ContinualObjectiveStatus.Paused
                || row.LeaseOwner is not null || row.LeaseToken is not null || row.LeaseExpiresAtUtc is not null
                || admittedEmailScopes is null || admittedEmailScopes.Count > 32)
                return null;
            using var former = ExactProcessIdentityInspector.InspectInstance(marker.Host.Process.Instance);
            if (former.State is not (ExactProcessInspectionState.Absent or ExactProcessInspectionState.IdentityMismatch)) return null;
            var live = payload.EmailWaits.Where(wait => !wait.Acknowledged && wait.State == "Armed").ToArray();
            if (live.Length != admittedEmailScopes.Count || live.Any(wait => wait.OwnerProfileIdentity != EmailOwnerProfileIdentity
                || wait.Intent != CodingGoalEmailWait.IntentFor(row)
                || !admittedEmailScopes.Contains(new(wait.Id, wait.App, wait.ProfileIdentity, wait.Criteria.AccountId, wait.Intent))))
                return null;
            if (CodingGoalTransferPolicy.Ownership(row) is { } transfer
                && (transfer.State != "Active" || transfer.DestinationProfileDigest != CodingGoalTransferPolicy.ProfileDigest(paths.RootDirectory)))
                return null;
            var node = ReadPayloadObject(row);
            node.Remove(nameof(CodingGoalPayload.HostSuspension));
            string? restoredPayload = node.ToJsonString();
            if (marker.OriginalPayloadCaptured)
            {
                if (marker.OriginalExecutorPayloadJson?.Length > MaximumHostSuspensionPayloadCharacters) return null;
                // Capture is not an unchecked replacement snapshot: every current field, including
                // operational/email/unknown fields, must still equal the capture aside from this marker.
                var original = marker.OriginalExecutorPayloadJson is null ? null
                    : System.Text.Json.Nodes.JsonNode.Parse(marker.OriginalExecutorPayloadJson) as System.Text.Json.Nodes.JsonObject;
                if (original is null) return null;
                if (original[nameof(CodingGoalPayload.HostSuspension)] is not null) return null;
                original.Remove(nameof(CodingGoalPayload.HostSuspension));
                if (!System.Text.Json.Nodes.JsonNode.DeepEquals(original, node)) return null;
                restoredPayload = marker.OriginalExecutorPayloadJson;
            }
            return row with
            {
                ExecutorPayloadJson = restoredPayload,
                Status = marker.PreviousStatus == ContinualObjectiveStatus.VerificationPending
                    ? ContinualObjectiveStatus.VerificationPending : ContinualObjectiveStatus.RetryScheduled,
                NextAttemptAtUtc = now, Version = row.Version + 1, UpdatedAtUtc = now,
            };
        }, ct, requireCurrentGoal: true);

    private bool ValidHost(CodingGoalHostExit host)
        => Guid.TryParseExact(host.Id, "N", out _)
            && host.ProfileIdentity == CodingGoalTransferPolicy.ProfileDigest(paths.RootDirectory)
            && host.Process.ProcessId > 0 && host.Process.StartedAtUtc != default
            && Path.IsPathFullyQualified(host.Process.ExecutablePath);
}
