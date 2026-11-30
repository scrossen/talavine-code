using SwarmCore.Agent.Continual;
using SwarmCore.Agent.Runtime;

namespace SwarmCore.Coding.Goals;

/// <summary>Opt-in current host business proof; registered with the owning outcome inspectors.
/// This is not a model verdict, remote read-only hint, or a direct terminal-state writer.</summary>
public interface ICodingGoalHostCompletionContract
{
    string TriggerToolId { get; }
    Task<bool> AppliesAsync(ContinualObjectiveSnapshot goal, CancellationToken ct);
    Task<CodingGoalHostCompletionEvidence?> VerifyCompletionAsync(ContinualObjectiveSnapshot goal,
        ContinualToolReceipt trigger, CancellationToken ct);
}

public sealed record CodingGoalHostCompletionEvidence(string ContractId, string EvidenceHash, string Summary);

internal sealed class CodingGoalHostCompletionBarrier(IEnumerable<string> tools) : IHostToolCompletionBarrier, IDisposable
{
    private readonly HashSet<string> _tools = tools.ToHashSet(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<HostToolCompletionDecision>> _calls = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private bool _closed;
    private TaskCompletionSource<HostToolCompletionDecision> Call(string id)
    {
        if (!_calls.TryGetValue(id, out var call)) _calls[id] = call = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return call;
    }
    public bool IsBarrier(string toolId) => _tools.Contains(toolId);
    public Task<HostToolCompletionDecision> WaitAsync(string toolCallId, CancellationToken ct)
    {
        lock (_gate)
        {
            var call = Call(toolCallId);
            if (_closed) call.TrySetResult(Stopped());
            return call.Task.WaitAsync(ct);
        }
    }
    public void Acknowledge(string toolCallId, HostToolCompletionDecision result)
    { lock (_gate) Call(toolCallId).TrySetResult(_closed ? Stopped() : result); }
    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            foreach (var call in _calls.Values) call.TrySetResult(Stopped());
        }
    }
    private static HostToolCompletionDecision Stopped() => new(false, "The host completion check stopped. Inspect the saved result before continuing.");
}
