using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Goals;

/// <summary>Host-owned process/profile identity, not a flag writable by a model or a turn.</summary>
public sealed class CodingGoalHostLifetime(SwarmCodeDataPaths paths) : ICodingGoalHostLifetime
{
    private CodingGoalHostExit? _stopping;
    private Func<bool>? _ownsProfile;
    public CodingGoalHostExit? Stopping => Volatile.Read(ref _stopping);
    public bool OwnsProfile => Stopping is null && Volatile.Read(ref _ownsProfile)?.Invoke() == true;
    public void BindProfileOwnership(Func<bool> ownsProfile) => Interlocked.CompareExchange(ref _ownsProfile, ownsProfile, null);

    public void BeginShutdown()
    {
        var process = ExactProcessIdentityInspector.CaptureCurrent();
        if (process is null) return; // Ordinary cancellation remains a user pause if OS identity is unavailable.
        Interlocked.CompareExchange(ref _stopping, new(Guid.NewGuid().ToString("N"),
            CodingGoalTransferPolicy.ProfileDigest(paths.RootDirectory), process, DateTimeOffset.UtcNow), null);
    }
}
