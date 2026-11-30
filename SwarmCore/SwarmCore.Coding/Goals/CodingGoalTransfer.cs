using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Continual;

namespace SwarmCore.Coding.Goals;

/// <summary>An exact current account/profile dependency admission by the trusted transfer host.</summary>
public sealed record CodingGoalEmailTransferScope(string WaitId, string App, string ProfileIdentity, Guid AccountId, string Intent);
public sealed record CodingGoalTransferAdmission(string QuiescenceEvidence, string DependencyEvidence,
    IReadOnlyList<CodingGoalEmailTransferScope> EmailScopes);
public sealed record CodingGoalTransferSnapshot(string TransferId, string SourceProfile, string DestinationProfile,
    ContinualObjectiveSnapshot Goal, string Digest, DateTimeOffset CapturedAtUtc);
public sealed record CodingGoalTransferOwnership(string TransferId, string SourceProfileDigest, string DestinationProfileDigest,
    string SnapshotDigest, string State);

/// <summary>Host-neutral transfer validation. This does not grant tools, resume work or prove an external action.</summary>
public static class CodingGoalTransferPolicy
{
    public const string PayloadProperty = "GoalTransferOwnership";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static void ValidateId(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("A stable transfer UUID is required.");
    }
    public static string ProfileDigest(string path) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar))));
    public static string Digest(ContinualObjectiveSnapshot goal) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(goal, Json)));
    public static CodingGoalTransferOwnership? Ownership(ContinualObjectiveSnapshot goal)
        => goal.ExecutorPayloadJson is null ? null : (JsonNode.Parse(goal.ExecutorPayloadJson) as JsonObject)?[PayloadProperty]?.Deserialize<CodingGoalTransferOwnership>(Json);
    public static string WithOwnership(string? payload, CodingGoalTransferOwnership ownership)
    {
        var node = payload is null ? new JsonObject() : JsonNode.Parse(payload)?.AsObject() ?? throw new InvalidDataException("The goal payload is invalid.");
        node[PayloadProperty] = JsonSerializer.SerializeToNode(ownership, Json);
        return node.ToJsonString();
    }
    public static void ValidateSnapshot(CodingGoalTransferSnapshot snapshot)
    {
        ValidateId(snapshot.TransferId);
        if (!Path.IsPathFullyQualified(snapshot.SourceProfile) || !Path.IsPathFullyQualified(snapshot.DestinationProfile)
            || ProfileDigest(snapshot.SourceProfile) == ProfileDigest(snapshot.DestinationProfile)
            || snapshot.Goal.Id == Guid.Empty || snapshot.Goal.PartitionKey != CodingGoalOrchestrator.Partition
            || snapshot.Goal.ExecutorKey != CodingGoalOrchestrator.ExecutorKey || snapshot.Goal.Mission is not null
            || snapshot.Goal.LeaseOwner is not null || snapshot.Goal.LeaseToken is not null || snapshot.Goal.LeaseExpiresAtUtc is not null
            || snapshot.Goal.Status != ContinualObjectiveStatus.Paused
            || Digest(snapshot.Goal) != snapshot.Digest)
            throw new InvalidOperationException("The exact paused, unleased source goal and separate profiles are required.");
    }
    public static ContinualObjectiveSnapshot PrepareDestination(CodingGoalTransferSnapshot snapshot, string destinationEmailOwner,
        CodingGoalTransferAdmission admission, DateTimeOffset now)
    {
        ValidateSnapshot(snapshot);
        if (string.IsNullOrWhiteSpace(admission.QuiescenceEvidence) || admission.QuiescenceEvidence.Length > 4000)
            throw new InvalidOperationException("Verified source-host quiescence is required.");
        var goal = snapshot.Goal;
        var payload = CodingGoalPayload.Read(goal);
        var live = payload.EmailWaits.Where(wait => !wait.Acknowledged && wait.State == "Armed").ToArray();
        if (live.Length > 0 && (string.IsNullOrWhiteSpace(admission.DependencyEvidence) || admission.DependencyEvidence.Length > 4000))
            throw new InvalidOperationException("Current account/profile evidence is required for live email dependencies.");
        if (live.Any(wait => !admission.EmailScopes.Contains(new CodingGoalEmailTransferScope(wait.Id, wait.App,
            wait.ProfileIdentity, wait.Criteria.AccountId, wait.Intent))))
            throw new InvalidOperationException("Every armed email dependency needs its exact current scope admission.");
        var ownership = new CodingGoalTransferOwnership(snapshot.TransferId, ProfileDigest(snapshot.SourceProfile),
            ProfileDigest(snapshot.DestinationProfile), snapshot.Digest, "Staged");
        var transferred = goal with
        {
            ExecutorPayloadJson = WithOwnership(goal.ExecutorPayloadJson, ownership),
            Status = ContinualObjectiveStatus.Paused, LeaseOwner = null, LeaseToken = null, LeaseExpiresAtUtc = null,
            NextAttemptAtUtc = null, CurrentToolName = null, Version = goal.Version + 1, UpdatedAtUtc = now,
            ContinuationFeedback = (goal.ContinuationFeedback is null ? "" : goal.ContinuationFeedback + "\n")
                + "Execution transfer is staged. Preserve all completed receipts and inspect uncertain actions through the ordinary recovery gate before continuing. No action is authorized merely by this transfer record.",
        };
        // Attachment paths are host-owned references. Preserve historical receipt texts verbatim;
        // rewrite only the current attachment contract to its verified copied destination.
        var node = JsonNode.Parse(transferred.ExecutorPayloadJson!)!.AsObject();
        var attachments = payload.Attachments.Select(file => file with { LocalPath = Rebase(file.LocalPath, snapshot.SourceProfile, snapshot.DestinationProfile) }).ToArray();
        node[nameof(CodingGoalPayload.Attachments)] = JsonSerializer.SerializeToNode(attachments);
        transferred = transferred with { ExecutorPayloadJson = node.ToJsonString() };
        var intent = CodingGoalEmailWait.IntentFor(transferred);
        node[nameof(CodingGoalPayload.EmailWaits)] = JsonSerializer.SerializeToNode(payload.EmailWaits.Select(wait =>
            !wait.Acknowledged && wait.State == "Armed" ? wait with { OwnerProfileIdentity = destinationEmailOwner, Intent = intent } : wait).ToArray());
        return transferred with { ExecutorPayloadJson = node.ToJsonString() };
    }
    public static string Rebase(string path, string source, string destination)
    {
        var relative = Path.GetRelativePath(source, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("A current attachment is outside its source profile; transfer cannot change its ownership.");
        return Path.Combine(destination, relative);
    }
}
