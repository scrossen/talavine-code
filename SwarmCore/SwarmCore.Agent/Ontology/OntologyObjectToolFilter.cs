using System.Globalization;
using System.Text.Json.Nodes;
using SwarmCore.Abstractions.Ontology;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;

namespace SwarmCore.Agent.Ontology;

/// <summary>
/// Filters and ranks object-bound tools against the active object's live state
/// and deterministic rules before advertising schemas to the model, and resolves
/// target/version parameters for live pre-invocation enforcement.
/// </summary>
public sealed class OntologyObjectToolFilter(
    IObjectViewProvider? viewProvider = null,
    IObjectRuleEvaluator? ruleEvaluator = null) : IAgentTurnToolFilter
{
    public async ValueTask<IReadOnlyList<ToolDescriptor>> FilterAsync(
        AgentTurnRequest request,
        AgentProfileSnapshot profile,
        IReadOnlyList<ToolDescriptor> tools,
        CancellationToken ct = default)
    {
        var effectiveViews = request.ObjectViewProvider ?? viewProvider;
        var effectiveRules = request.ObjectRuleEvaluator ?? ruleEvaluator;
        return await FilterAndRankAsync(tools, request.ActiveObjectRef, effectiveViews, effectiveRules, ct)
            .ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<ToolDescriptor>> FilterAndRankAsync(
        IReadOnlyList<ToolDescriptor> tools,
        ObjectRef? activeObjectRef,
        IObjectViewProvider? viewProvider,
        IObjectRuleEvaluator? ruleEvaluator,
        CancellationToken ct = default)
    {
        if (tools.Count == 0 || activeObjectRef is null || viewProvider is null)
            return tools;

        var liveView = await viewProvider.GetObjectViewAsync(activeObjectRef, ct).ConfigureAwait(false);
        if (liveView is null)
            return tools;

        var boundMatching = new List<ToolDescriptor>();
        var others = new List<ToolDescriptor>();

        foreach (var tool in tools)
        {
            var binding = tool.ActionBinding;
            if (binding is null || !string.Equals(binding.TargetTypeId, liveView.Ref.TypeId, StringComparison.Ordinal))
            {
                others.Add(tool);
                continue;
            }

            if (!IsStateAllowed(binding, liveView.State))
                continue;

            if (ruleEvaluator is not null)
            {
                var decision = await ruleEvaluator.EvaluateAsync(
                    new ObjectRuleContext(liveView, tool.ToolId, binding),
                    ct).ConfigureAwait(false);
                if (decision.IsDenied)
                    continue;
            }

            boundMatching.Add(tool);
        }

        if (boundMatching.Count == 0)
            return others;

        boundMatching.AddRange(others);
        return boundMatching;
    }

    public static bool IsStateAllowed(ObjectActionBinding binding, string? liveState)
    {
        if (binding.AllowedStates is not { Count: > 0 })
            return true;
        if (string.IsNullOrWhiteSpace(liveState))
            return false;
        return binding.AllowedStates.Contains(liveState, StringComparer.OrdinalIgnoreCase);
    }

    public static ObjectRef? ResolveTargetObjectRef(
        ObjectActionBinding binding,
        JsonObject? input,
        ObjectRef? activeObjectRef)
    {
        if (!string.IsNullOrWhiteSpace(binding.TargetIdParameter)
            && TryReadScalarString(input, binding.TargetIdParameter, out var idText)
            && !string.IsNullOrWhiteSpace(idText))
        {
            var scope = activeObjectRef?.Scope ?? InferScope(binding.TargetTypeId);
            return new ObjectRef(scope, binding.TargetTypeId, idText);
        }

        if (activeObjectRef is not null
            && string.Equals(activeObjectRef.TypeId, binding.TargetTypeId, StringComparison.Ordinal))
        {
            return activeObjectRef;
        }

        return null;
    }

    public static bool TryReadScalarString(JsonObject? input, string? propertyName, out string? value)
    {
        value = null;
        if (input is null || string.IsNullOrWhiteSpace(propertyName))
            return false;

        foreach (var kv in input)
        {
            if (!string.Equals(kv.Key, propertyName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (kv.Value is null)
                return false;
            if (kv.Value is JsonValue jv)
            {
                if (jv.TryGetValue<string>(out var s))
                {
                    value = s;
                    return !string.IsNullOrWhiteSpace(value);
                }
                if (jv.TryGetValue<long>(out var l))
                {
                    value = l.ToString(CultureInfo.InvariantCulture);
                    return true;
                }
                if (jv.TryGetValue<Guid>(out var g))
                {
                    value = g.ToString("D", CultureInfo.InvariantCulture);
                    return true;
                }
                if (jv.TryGetValue<decimal>(out var d))
                {
                    value = d.ToString(CultureInfo.InvariantCulture);
                    return true;
                }
            }
            return false;
        }
        return false;
    }

    private static string InferScope(string typeId)
    {
        var dot = typeId.IndexOf('.');
        return dot > 0 ? typeId[..dot] : "default";
    }
}
