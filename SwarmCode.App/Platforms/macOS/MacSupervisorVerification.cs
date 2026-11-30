#if DEBUG
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Improvement;
using SwarmCode.Hosting.Supervision;

namespace SwarmCode.App.Platforms.macOS;

/// <summary>Credential-free native artifact proof; only an explicitly marked disposable profile is accepted.</summary>
internal static class MacSupervisorVerification
{
    public static async Task<int> RunAsync(string report)
    {
        var profile = Environment.GetEnvironmentVariable(SwarmCodeDataPaths.HomeEnvironmentVariable);
        if (profile is null || !Path.IsPathFullyQualified(profile) || !File.Exists(Path.Combine(profile, ".supervisor-fixture"))) return 2;
        var paths = new SwarmCodeDataPaths(profile);
        var statusPath = Path.Combine(paths.SelfImprovementDirectory, SwarmCodeRebuild.StatusName);
        if (File.Exists(statusPath)) return 2;
        using var process = Process.GetCurrentProcess();
        var start = process.StartTime.ToUniversalTime().AddSeconds(-2);
        var root = Path.Combine(SupervisorArtifact.Bundle(Environment.ProcessPath!)!, "Contents");
        var hashes = new Dictionary<string, string>();
        void Capture(DirectoryInfo directory)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
                if (entry is DirectoryInfo child) { if (child.LinkTarget is null) Capture(child); }
                else { using var input = File.OpenRead(entry.FullName); hashes[Path.GetRelativePath(root, entry.FullName).Replace('\\', '/')] = Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant(); }
        }
        Capture(new(root));
        var status = new RelaunchStatus(start, [], "fixture", 0, DateTime.UtcNow, "fixture")
        {
            AutomaticGoalRepair = true, AttemptId = Guid.NewGuid().ToString("N"), ProfileRoot = paths.RootDirectory,
            ArtifactRoot = root, ArtifactHashes = hashes, ExitedProcessId = Environment.ProcessId + 100000,
            StartedProcessId = Environment.ProcessId, StartupAcknowledgedAtUtc = DateTime.UtcNow
        };
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var results = new Dictionary<string, bool>();
        async Task<bool> Verify(RelaunchStatus receipt)
        {
            await File.WriteAllTextAsync(statusPath, JsonSerializer.Serialize(receipt, json));
            return await SupervisorRepairStartup.VerifyAsync(paths, Task.FromResult(false));
        }
        try
        {
            await File.WriteAllTextAsync(statusPath, JsonSerializer.Serialize(status with { BuildExitCode = null, FinishedUtc = null }, json));
            var acknowledgment = GoalRepairStartupAcknowledgment.TryAcknowledgeAsync(paths);
            results["native_ack_produced"] = await acknowledgment && File.Exists(Path.Combine(paths.SelfImprovementDirectory, "startup-" + status.AttemptId + ".json"));
            // The installer completes after the real host acknowledgment task has returned.
            status = status with { FinishedUtc = DateTime.UtcNow };
            results["completed_exact_artifact"] = await Verify(status);
            results["shared_ack_after_completion"] = await SupervisorRepairStartup.VerifyAsync(paths, acknowledgment);
            results["wrong_profile_rejected"] = !await Verify(status with { ProfileRoot = Path.Combine(profile, "other") });
            results["same_exited_pid_rejected"] = !await Verify(status with { ExitedProcessId = Environment.ProcessId });
            var wrong = new Dictionary<string, string>(hashes) { [hashes.Keys.First()] = new string('0', 64) };
            results["changed_artifact_rejected"] = !await Verify(status with { ArtifactHashes = wrong });
            results["verified_previous_artifact"] = await Verify(status with { BuildExitCode = 1, PreviousArtifactHashes = hashes, FallbackVerifiedAtUtc = DateTime.UtcNow });
            results["changed_previous_artifact_rejected"] = !await Verify(status with { BuildExitCode = 1, PreviousArtifactHashes = wrong, FallbackVerifiedAtUtc = DateTime.UtcNow });
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { syntheticReceipts = true, nativeLoadedArtifact = true, files = hashes.Count, results }, json));
            return results.Values.All(v => v) ? 0 : 1;
        }
        finally { File.Delete(statusPath); File.Delete(Path.Combine(paths.SelfImprovementDirectory, "startup-" + status.AttemptId + ".json")); }
    }
}
#endif
