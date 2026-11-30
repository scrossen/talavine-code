using System.ComponentModel;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Runtime;

namespace SwarmCore.Agent.Catalog;

/// <summary>
/// Primitive: let the agent discover other tools by natural-language query.
/// Essential when the profile exposes a large tool catalog — the model can
/// search first and then narrow down rather than paying for a huge prompt.
/// </summary>
public class CallableToolDiscovery
{
    public const string ToolId = "catalog.search_tools";

    public sealed class Input
    {
        [Description("Natural-language description of what you want to do.")]
        public required string Query { get; set; }

        [Description("Max number of matches to return. Default 10.")]
        public int? TopK { get; set; }
    }

    public sealed class Match
    {
        public required string ToolId { get; init; }
        public required string Description { get; init; }
        public required double Relevance { get; init; }
        public required JsonObject InputSchema { get; init; }
        public string Invocation { get; init; } = "native_tool_call";
    }

    public sealed class Output
    {
        public required List<Match> Matches { get; init; }
    }

    private readonly ICapabilityCatalog _catalog;
    private readonly ICurrentTurnContextAccessor? _turns;

    public CallableToolDiscovery(ICapabilityCatalog catalog, ICurrentTurnContextAccessor? turns = null)
    { _catalog = catalog; _turns = turns; }

    public ToolDescriptor Descriptor => ToolDescriptor.Create<Input, Output>(
        toolId: ToolId,
        ownerAgentId: "primitive",
        description: "Find tools callable in this exact turn. Returns authorized tool ids, descriptions and input schemas. Call the returned tool id directly as a native tool using its inputSchema; discovery never grants extra permissions or bypasses execution guards.",
        cost: ToolCostClass.Trivial,
        sideEffect: ToolSideEffect.ReadOnly,
        keywords: ["search", "find", "tools", "capabilities", "discover"],
        invoke: async (input, ct) =>
        {
            var k = Math.Clamp(input.TopK ?? 10, 1, 50);
            var turn = _turns is null ? AsyncLocalCurrentTurnContextAccessor.Ambient : _turns.Current;
            if (turn is null || turn.ToolsWithheldByUser == true)
                return new Output { Matches = [] };
            var admitted = turn.ResolveDiscoverableToolsAsync is { } resolve
                ? await resolve(ct).ConfigureAwait(false)
                : turn.AdmittedToolIds is { } ids ? _catalog.All().Where(tool => ids.Contains(tool.ToolId)).ToArray() : [];
            // Rank the current turn's actual descriptors. A host can supply tools scoped to the
            // turn that are absent from the global registry, or revoke tools since registration.
            var results = InMemoryCapabilityCatalog.Rank(admitted, input.Query, k).ToArray();
            // The catalog returns an ordered list (best match first) without
            // explicit scores. Expose a descending rank as a proxy.
            var matches = results.Select((tool, idx) => new Match
            {
                ToolId = tool.ToolId,
                Description = tool.Description,
                Relevance = results.Length == 0 ? 0 : 1.0 - ((double)idx / results.Length),
                InputSchema = (JsonObject?)(tool.InputSchema?.DeepClone()) ?? new JsonObject { ["type"] = "object" },
            }).ToList();
            return new Output { Matches = matches };
        }) with { EngineRoles = ToolEngineRoles.ToolDiscovery | ToolEngineRoles.StrategyRecovery };
}
