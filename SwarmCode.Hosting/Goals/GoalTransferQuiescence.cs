using System.Diagnostics;
using SwarmCore.Abstractions.Processes;

namespace SwarmCode.Hosting.Goals;

public sealed record GoalTransferStoppedHost(string ProfileRoot, IReadOnlyList<string> ExecutablePaths,
    IReadOnlyList<ExactProcessIdentity> StoppedInstances);
public sealed record GoalTransferQuiescenceEvidence(int SchemaVersion, DateTimeOffset CheckedAtUtc,
    GoalTransferStoppedHost Source, GoalTransferStoppedHost Destination,
    IReadOnlyList<ExactProcessIdentity> OwnedProcesses, string OwnedWorkEvidence);

/// <summary>Trusted operator proof checked against the current OS on every publication phase, never a model-supplied boolean.</summary>
public static class GoalTransferQuiescence
{
    public static bool Verify(GoalTransferQuiescenceEvidence evidence, string sourceProfile, string destinationProfile,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(evidence.Source);
        ArgumentNullException.ThrowIfNull(evidence.Destination);
        ArgumentNullException.ThrowIfNull(evidence.OwnedProcesses);
        var checkedAt = now ?? DateTimeOffset.UtcNow;
        if (evidence.SchemaVersion != 1 || evidence.CheckedAtUtc > checkedAt.AddMinutes(1)
            || evidence.CheckedAtUtc < checkedAt.AddMinutes(-30) || string.IsNullOrWhiteSpace(evidence.OwnedWorkEvidence)
            || evidence.OwnedWorkEvidence.Length > 4000 || evidence.OwnedProcesses.Count > 512)
            throw new InvalidOperationException("Current bounded host-exit and owned-work evidence is required.");
        ValidateHost(evidence.Source, sourceProfile); ValidateHost(evidence.Destination, destinationProfile);
        foreach (var identity in evidence.Source.StoppedInstances.Concat(evidence.Destination.StoppedInstances).Concat(evidence.OwnedProcesses))
        {
            if (identity.ProcessId <= 0 || identity.StartedAtUtc == default || !Path.IsPathFullyQualified(identity.ExecutablePath))
                throw new InvalidOperationException("Every stopped process needs its exact PID, start time and executable identity.");
            // An exec-in-place remains the same process. Executable mismatch alone cannot prove exit.
            using var inspection = ExactProcessIdentityInspector.InspectInstance(identity.Instance);
            if (inspection.State is not (ExactProcessInspectionState.Absent or ExactProcessInspectionState.IdentityMismatch)) return false;
        }
        // A host can restart at a new PID after the original process exited. Reject every
        // currently running instance of the selected executable, not just the old PID.
        foreach (var executable in evidence.Source.ExecutablePaths.Concat(evidence.Destination.ExecutablePaths).Distinct(StringComparer.Ordinal))
        {
            var names = new[] { Path.GetFileName(executable), Path.GetFileNameWithoutExtension(executable) }.Distinct(StringComparer.Ordinal);
            foreach (var name in names)
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (process.HasExited) continue;
                    var identity = ExactProcessIdentityInspector.Capture(process);
                    if (identity is null || PhysicalPathIdentity.Resolve(identity.ExecutablePath) == PhysicalPathIdentity.Resolve(executable)) return false;
                }
            }
        }
        return true;
    }
    private static void ValidateHost(GoalTransferStoppedHost host, string expectedProfile)
    {
        ArgumentNullException.ThrowIfNull(host.ExecutablePaths);
        ArgumentNullException.ThrowIfNull(host.StoppedInstances);
        if (PhysicalPathIdentity.Resolve(host.ProfileRoot) != PhysicalPathIdentity.Resolve(expectedProfile)
            || host.ExecutablePaths.Count is < 1 or > 16 || host.StoppedInstances.Count > 64
            || host.ExecutablePaths.Any(path => !Path.IsPathFullyQualified(path))
            || host.StoppedInstances.Any(instance => !host.ExecutablePaths.Any(path =>
                PhysicalPathIdentity.Resolve(path) == PhysicalPathIdentity.Resolve(instance.ExecutablePath))))
            throw new InvalidOperationException("Host-exit evidence must bind the selected profile and its exact executable identities.");
    }
}
