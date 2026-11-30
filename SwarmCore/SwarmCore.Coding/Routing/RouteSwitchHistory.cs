using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Native;

namespace SwarmCore.Coding.Routing;

/// <summary>Qualifies a manual switch across attempts using receipts appended by this run.</summary>
internal sealed class RouteSwitchHistory
{
    private readonly List<(string Id, string Tool, string Result)> _completed = [];
    private readonly HashSet<string> _open = new(StringComparer.Ordinal);
    private bool _hazard;
    private int _startCount;
    private string? _startDigest;

    public async Task CaptureAsync(IAgentSessionStore? store, string conversationId, CancellationToken ct)
    {
        if (store is null) return;
        var history = await store.LoadAsync(conversationId, ct).ConfigureAwait(false);
        _startCount = history.Count;
        _startDigest = WorkingContextCodec.Digest(history);
    }

    public void Observe(TurnEvent evt)
    {
        if (evt is ToolCallStarted started) _open.Add(started.ToolCallId);
        if (evt is not ToolCallCompleted done) return;
        _open.Remove(done.ToolCallId);
        if (done.IsError || done.PermissionDeniedByUser) _hazard = true;
        else if (done.WasDispatched) _completed.Add((done.ToolCallId, done.ToolName, done.Result));
    }

    public async Task<bool> ConfirmAsync(IAgentSessionStore? store, string conversationId, int? nativeCharacterLimit, CancellationToken ct)
    {
        if (_hazard || _open.Count > 0) return false;
        if (_completed.Count == 0) return true;
        if (store is null || _startDigest is null) return false;
        var history = await store.LoadAsync(conversationId, ct).ConfigureAwait(false);
        if (history.Count < _startCount || WorkingContextCodec.Digest(history.Take(_startCount).ToArray()) != _startDigest) return false;
        HashSet<int>? visible = null;
        if (nativeCharacterLimit is { } limit)
        {
            visible = [];
            NativeLaneSupport.BuildHandoffEvidence(history, limit, visible);
        }
        var calls = new Dictionary<string, (string Name, int Index)>(StringComparer.Ordinal);
        var remaining = _completed.GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());
        for (var i = _startCount; i < history.Count; i++)
        {
            foreach (var part in history[i].Parts)
            {
                if (part is ToolUsePart call && !calls.TryAdd(call.Id, (call.Name, i))) return false;
                if (part is not ToolResultPart result || !calls.Remove(result.ToolUseId, out var invocation) || result.IsError) continue;
                if (visible is not null && (!visible.Contains(i) || !visible.Contains(invocation.Index))) continue;
                var key = (result.ToolUseId, invocation.Name, result.Content);
                if (remaining.TryGetValue(key, out var count))
                {
                    if (count == 1) remaining.Remove(key);
                    else remaining[key] = count - 1;
                }
            }
        }
        return remaining.Count == 0;
    }
}
