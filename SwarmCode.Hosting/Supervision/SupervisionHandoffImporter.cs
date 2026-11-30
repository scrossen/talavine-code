using System.Security.Cryptography;
using System.Text.Json;
using SwarmCode.Hosting.Goals;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.SelfImprovement;
using SwarmCore.Coding.Supervision;

namespace SwarmCode.Hosting.Supervision;

/// <summary>Local operator import of structured scope/evidence only. Never copies the monitoring chat's
/// prompts into a goal, grants tools, resumes a pause or rewrites action/recovery receipts.</summary>
public static class SupervisionHandoffImporter
{
    public static async Task ImportAsync(SwarmCodeDataPaths paths, string manifest, CancellationToken ct = default)
    {
        var info = new FileInfo(manifest);
        if (!info.Exists || info.Length > 1024 * 1024 || info.LinkTarget is not null) throw new InvalidDataException("A bounded local handoff manifest is required.");
        await using var input = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var bounded = new MemoryStream();
        var buffer = new byte[8192]; int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            if (bounded.Length + read > 1024 * 1024) throw new InvalidDataException("The handoff exceeds its bound.");
            bounded.Write(buffer, 0, read);
        }
        var bytes = bounded.ToArray();
        var handoff = JsonSerializer.Deserialize<SupervisionHandoff>(bytes, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("Invalid supervision handoff.");
        if (string.IsNullOrWhiteSpace(handoff.ExternalOwner) || handoff.ExternalOwner.Length > 100
            || handoff.EvidenceDigest is not { Length: 64 } || !handoff.EvidenceDigest.All(Uri.IsHexDigit)
            || handoff.Goals is null || handoff.Goals.Count is < 1 or > 64 || handoff.Goals.Any(g => g is null) || handoff.Goals.Select(g => g.Id).Distinct().Count() != handoff.Goals.Count)
            throw new InvalidDataException("Invalid handoff owner, evidence digest or bounded goal identities.");
        var goals = new FileCodingGoalStore(paths);
        foreach (var binding in handoff.Goals)
        {
            var goal = await goals.GetAsync(binding.Id, ct).ConfigureAwait(false);
            if (goal is null || goal.Mission is not null || goal.PartitionKey != CodingGoalOrchestrator.Partition
                || goal.ConversationId != binding.ConversationId || SupervisionPolicy.Intent(goal) != binding.WorkIntentDigest
                || (await goals.GetLatestForConversationAsync(goal.PartitionKey, binding.ConversationId, ct).ConfigureAwait(false))?.Id != goal.Id)
                throw new InvalidDataException("The handoff no longer matches the existing goal and its current intent.");
        }
        var store = new SupervisionStore(paths);
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        await store.RegistrationAsync(() => store.UpdateAsync(s => s.Generation != handoff.ExpectedGeneration
            ? throw new InvalidOperationException("A newer supervision control superseded this handoff.")
            : SupervisionPolicy.Event(s with { Generation = s.Generation + 1, Mode = SupervisionMode.Shadow,
                Goals = handoff.Goals.ToArray(), ExternalOwner = handoff.ExternalOwner, ExternalOwnerReleased = handoff.Released,
                HandoffDigest = digest, RestartToken = null, StartupToken = null, RecoveryHeld = false },
                handoff.Released ? "Controller release recorded; inspect shadow observations before takeover."
                    : "Handoff scope recorded; waiting for the external controller to release ownership.", DateTimeOffset.UtcNow), ct), ct).ConfigureAwait(false);
    }
}
