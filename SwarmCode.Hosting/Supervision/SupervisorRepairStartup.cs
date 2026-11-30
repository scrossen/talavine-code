using System.Text.Json;
using SwarmCode.Hosting.Improvement;

namespace SwarmCode.Hosting.Supervision;

/// <summary>Release maintenance only with the existing exact current-process/artifact proof.
/// The one startup acknowledgment task is shared with the installer; completed/fallback receipts remain verifiable.</summary>
public static class SupervisorRepairStartup
{
    public static async Task<bool> VerifyAsync(SwarmCodeDataPaths paths, Task<bool> acknowledgment, CancellationToken ct = default)
    {
        if (await acknowledgment.WaitAsync(ct).ConfigureAwait(false)) return true;
        try
        {
            var path = Path.Combine(paths.SelfImprovementDirectory, SwarmCodeRebuild.StatusName);
            if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024) return false;
            var status = JsonSerializer.Deserialize<RelaunchStatus>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (status is not { AutomaticGoalRepair: true, ArtifactRoot: not null, ProfileRoot: not null, ExitedProcessId: > 0 }
                || status.ExitedProcessId == Environment.ProcessId || !Guid.TryParseExact(status.AttemptId, "N", out _)
                || !string.Equals(Path.GetFullPath(status.ProfileRoot), paths.RootDirectory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return false;
            if (status.BuildExitCode == 0 && status.ArtifactHashes is { Count: > 0 }
                && RelaunchInstalledFixVerifier.StartupProofBaseline(status, Environment.ProcessId) is { } baseline)
                return await RelaunchInstalledFixVerifier.MatchesCurrentProcessAsync(status.ArtifactRoot, status.ArtifactHashes, baseline, ct).ConfigureAwait(false);
            if (status is { BuildExitCode: not null and not 0, FinishedUtc: not null, FallbackVerifiedAtUtc: not null, PreviousArtifactHashes: { Count: > 0 } }
                && status.FinishedUtc.Value.ToUniversalTime() >= status.StartedUtc.ToUniversalTime()
                && status.FallbackVerifiedAtUtc.Value.ToUniversalTime() >= status.FinishedUtc.Value.ToUniversalTime()
                && status.FallbackVerifiedAtUtc.Value.ToUniversalTime() <= DateTime.UtcNow)
                return await new PreviousAppActivationVerifier().VerifyAsync(status, ct).ConfigureAwait(false);
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or BadImageFormatException) { return false; }
    }
}
