using System.Collections.Concurrent;
using System.ComponentModel;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;

namespace SwarmCore.Agent.ToolUseEngine;

/// <summary>Model-supplied phase note and pinned facts scheduled for the next turn boundary compaction.</summary>
public sealed record ModelCompactionRequest(string PhaseSummary, IReadOnlyList<string>? KeepFacts = null);

/// <summary>
/// Thread-safe per-conversation coordinator for <see cref="WorkingContextCompactionReason.ModelRequested"/>.
/// Enforces an iteration cooldown so a model cannot spam compaction on consecutive iterations.
/// </summary>
public sealed class ModelCompactionCoordinator
{
    public const int DefaultMinIterationGap = 3;
    private const int MaxPhaseSummaryChars = 2_000;
    private const int MaxFacts = 12;
    private const int MaxFactChars = 300;

    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.Ordinal);

    private sealed class State
    {
        public readonly object Gate = new();
        public int CurrentIteration;
        public int LastCompactedIteration = int.MinValue / 2;
        public ModelCompactionRequest? Pending;
    }

    public void NotifyIteration(string? conversationId, int iteration)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return;
        var state = _states.GetOrAdd(conversationId, _ => new State());
        lock (state.Gate)
        {
            state.CurrentIteration = iteration;
        }
    }

    public (bool Scheduled, string Message) TrySchedule(
        string? conversationId,
        ModelCompactionRequest request,
        int minIterationGap = DefaultMinIterationGap)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
            return (false, "No active conversation context is available.");
        if (request is null || string.IsNullOrWhiteSpace(request.PhaseSummary))
            return (false, "phaseSummary is required.");

        var cleanSummary = SanitizeBound(request.PhaseSummary, MaxPhaseSummaryChars);
        if (string.IsNullOrWhiteSpace(cleanSummary))
            return (false, "phaseSummary is empty after sanitization.");

        var facts = new List<string>();
        if (request.KeepFacts is not null)
        {
            foreach (var raw in request.KeepFacts)
            {
                if (facts.Count >= MaxFacts) break;
                var cleanFact = SanitizeBound(raw, MaxFactChars);
                if (!string.IsNullOrWhiteSpace(cleanFact))
                    facts.Add(cleanFact);
            }
        }

        var state = _states.GetOrAdd(conversationId, _ => new State());
        lock (state.Gate)
        {
            var gap = state.CurrentIteration - state.LastCompactedIteration;
            if (gap < Math.Max(1, minIterationGap))
            {
                var remaining = Math.Max(1, minIterationGap) - gap;
                return (false, $"Context checkpoint is on cooldown; wait {remaining} more iteration(s) before requesting another checkpoint.");
            }
            if (state.Pending is not null)
                return (false, "A context checkpoint is already scheduled for the next step.");

            state.Pending = new ModelCompactionRequest(cleanSummary, facts);
            return (true, "Context checkpoint scheduled before the next model step.");
        }
    }

    public ModelCompactionRequest? TryTake(string? conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || !_states.TryGetValue(conversationId, out var state))
            return null;
        lock (state.Gate)
        {
            var pending = state.Pending;
            if (pending is null) return null;
            state.Pending = null;
            state.LastCompactedIteration = state.CurrentIteration;
            return pending;
        }
    }

    public void Clear(string? conversationId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId))
            _states.TryRemove(conversationId, out _);
    }

    private static string SanitizeBound(string? value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var scrubbed = CredentialPatterns.Scrub(value.Trim(), "[redacted]");
        return scrubbed.Length <= maxChars ? scrubbed : scrubbed[..maxChars];
    }
}

/// <summary>Read-only working-context checkpoint tool for API/local lanes.</summary>
public static class ModelCompactionTools
{
    public const string CheckpointToolId = "context.checkpoint";
    public const string OwnerAgentId = "agent.context";

    public sealed class CheckpointInput
    {
        [Description("Concise summary of the completed phase and current state (max 2000 chars).")]
        public required string PhaseSummary { get; set; }

        [Description("Up to 12 short factual items to keep pinned across compaction (each max 300 chars).")]
        public List<string>? KeepFacts { get; set; }
    }

    public sealed record CheckpointOutput(bool Scheduled, string Message);

    public static ToolDescriptor CreateCheckpointTool(ModelCompactionCoordinator coordinator, Func<string?> conversationIdAccessor)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(conversationIdAccessor);

        return ToolDescriptor.Create<CheckpointInput, CheckpointOutput>(
            CheckpointToolId,
            OwnerAgentId,
            "Compact older debugging/tool history before the next step at a clean phase boundary, while pinning essential facts. " +
            "Never overwrites user directives or durable transcript history.",
            ToolCostClass.Cheap,
            ToolSideEffect.ReadOnly,
            (input, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var (scheduled, message) = coordinator.TrySchedule(
                    conversationIdAccessor(),
                    new ModelCompactionRequest(input.PhaseSummary ?? string.Empty, input.KeepFacts));
                return Task.FromResult(new CheckpointOutput(scheduled, message));
            },
            keywords: ["compact", "checkpoint", "context", "phase", "memory", "prune"]);
    }
}
