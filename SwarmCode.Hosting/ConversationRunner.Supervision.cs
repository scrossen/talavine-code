using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Coding;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Supervision;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    public async Task<bool> TryContinueUnderSupervisionAsync(SupervisedGoal binding, long controlGeneration, CancellationToken ct = default)
    {
        if (_services.GetService<ICodingGoalStore>() is not { } store) return false;
        long stop;
        lock (_gate)
        {
            if (_disposed) return false;
            if (_running || _planMode) throw new SupervisedGoalDeferredException("The existing conversation is busy or reviewing a plan.");
            stop = _stopGeneration;
        }
        var current = await store.GetLatestForConversationAsync(CodingGoalOrchestrator.Partition, ConversationId, ct).ConfigureAwait(false);
        var admission = await new Supervision.SupervisionStore(_services.GetRequiredService<SwarmCodeDataPaths>()).ReadAsync(ct).ConfigureAwait(false);
        if (admission.Generation != controlGeneration || admission.Mode != SupervisionMode.Active || admission.Exit != SupervisorExit.Running
            || admission.ExternalOwner is not null && !admission.ExternalOwnerReleased
            || !admission.Goals.Contains(binding) || current is null || !SupervisionPolicy.CanContinue(binding, current, DateTimeOffset.UtcNow)) return false;
        lock (_gate)
        {
            if (_disposed || _stopGeneration != stop) return false;
            if (_running || _planMode) throw new SupervisedGoalDeferredException("The existing conversation became busy or is reviewing a plan.");
            _goal = current;
            return TrySendCore(current.ObjectiveText, ActiveLane, CodingPermissionMode.Auto, null, ActiveModel ?? current.Model,
                true, CodingGoalPayload.Read(current).Attachments,
                new TurnOrigin(current.Authority.AuthorityId, current.Authority.Unattended, new Dictionary<string, string>
                { ["swarmcode.supervisor-version"] = current.Version.ToString(), ["swarmcode.supervisor-generation"] = controlGeneration.ToString() }),
                new CodingContinuationContext(current.ObjectiveText, []), goalId: current.Id);
        }
    }
}
