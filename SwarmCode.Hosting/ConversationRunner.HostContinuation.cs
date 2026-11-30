using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Supervision;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    private const string HostContinuationMetadata = "swarmcode.host-continuation";
    private HostContinuationAdmission? _hostContinuation;
    private bool _runtimeHandoffEligible;
    private long _runtimeHandoffGeneration;
    private sealed record HostContinuationAdmission(string Token, Guid GoalId, long Version, string Intent,
        Func<CancellationToken, Task<bool>> IsStillAdmitted);

    /// <summary>Trusted host adapter only. Continue an already runnable exact goal without manufacturing user Resume authority.
    /// The host rechecks its frozen execution binding immediately before dispatch; receipts and uncertainty remain engine-owned.</summary>
    public async Task<bool> TryContinueHostOwnedGoalAsync(Guid expectedGoalId, long expectedVersion,
        Func<CancellationToken, Task<bool>> isStillAdmitted, CancellationToken ct = default,
        CodingPermissionMode permissionMode = CodingPermissionMode.Auto, bool? allowHandOff = null,
        string? laneName = null, string? modelOverride = null)
    {
        if (_services.GetService<ICodingGoalStore>() is not { } store) return false;
        long stop;
        lock (_gate) { if (_disposed || _running || _planMode) return false; stop = _stopGeneration; }
        var current = await store.GetLatestForConversationAsync(CodingGoalOrchestrator.Partition, ConversationId, ct).ConfigureAwait(false);
        if (current is null || current.Id != expectedGoalId || current.Version != expectedVersion
            || !CanContinueHostGoal(current, DateTimeOffset.UtcNow) || !await isStillAdmitted(ct).ConfigureAwait(false)) return false;
        var admission = new HostContinuationAdmission(Guid.NewGuid().ToString("N"), current.Id, current.Version,
            SupervisionPolicy.Intent(current), isStillAdmitted);
        lock (_gate)
        {
            if (_disposed || _running || _planMode || _stopGeneration != stop) return false;
            _goal = current;
            _hostContinuation = admission;
            var started = TrySendCore(current.ObjectiveText, laneName ?? ActiveLane, permissionMode, allowHandOff, modelOverride ?? current.Model ?? ActiveModel,
                true, CodingGoalPayload.Read(current).Attachments,
                new TurnOrigin(current.Authority.AuthorityId, current.Authority.Unattended,
                    new Dictionary<string, string> { [HostContinuationMetadata] = admission.Token }),
                new CodingContinuationContext(current.ObjectiveText, []), goalId: current.Id);
            if (!started && ReferenceEquals(_hostContinuation, admission)) _hostContinuation = null;
            return started;
        }
    }

    /// <summary>Freeze local controls at the handoff. Disposal during a committed reload is allowed;
    /// Stop and a new direct turn invalidate the capability. Already queued messages drain through
    /// normal admission before replacement; a changed durable goal still fails exact-version admission.</summary>
    public Func<bool>? CaptureRuntimeHandoff(Guid goalId)
    {
        lock (_gate)
        {
            if (_disposed || !_runtimeHandoffEligible || !_runningGoal || _goal?.Id != goalId) return null;
            var stop = _stopGeneration;
            var generation = _runtimeHandoffGeneration;
            return () =>
            {
                lock (_gate) return _stopGeneration == stop && _runtimeHandoffGeneration == generation;
            };
        }
    }

    /// <summary>Frozen at construction, before this runner can be published. Unlike a baseline
    /// captured when continuation is requested, this fence remembers Stop during history loading.</summary>
    public Func<bool> RuntimeHandoffBirthControlFence { get; }

    private static bool CanContinueHostGoal(ContinualObjectiveSnapshot current, DateTimeOffset now)
        => CodingGoalHostContinuationPolicy.CanContinue(current, now);

    private async Task<ContinualObjectiveSnapshot> AdmitHostContinuationAsync(string token, Guid? goalId,
        CodingGoalOrchestrator goals, CancellationToken ct)
    {
        HostContinuationAdmission? admission;
        lock (_gate)
        {
            admission = _hostContinuation?.Token == token ? _hostContinuation : null;
            if (admission is not null) _hostContinuation = null; // A capability can admit at most one runner dispatch.
        }
        var current = await goals.GetAsync(ConversationId, ct).ConfigureAwait(false);
        if (admission is null || current is null || goalId != admission.GoalId || current.Id != admission.GoalId
            || current.Version != admission.Version || SupervisionPolicy.Intent(current) != admission.Intent
            || !CanContinueHostGoal(current, DateTimeOffset.UtcNow)
            || !await admission.IsStillAdmitted(ct).ConfigureAwait(false))
            throw new InvalidOperationException("The host's saved execution scope changed before continuation. Existing work was retained.");
        return current;
    }
}
