using System.ComponentModel;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;

namespace SwarmCore.Agent.ToolUseEngine;

/// <summary>
/// Read-only inspection tool for oversized tool outputs spilled out of active context.
/// Conversation scope is resolved strictly from <see cref="ICurrentTurnContextAccessor"/>.
/// </summary>
public static class ToolOutputSpillTools
{
    public const string InspectToolId = "context.inspect_output";
    public const string OwnerAgentId = "agent.context";

    public sealed class InspectInput
    {
        [Description("Inspection mode: 'slice' (read line range, default), 'search' (find matching lines), or 'list' (list spilled outputs for this conversation).")]
        public string? Mode { get; set; }

        [Description("The spilled output ID (e.g. out_abc123...), required for 'slice' and 'search'.")]
        public string? OutputId { get; set; }

        [Description("1-based starting line number for mode='slice'. Default 1.")]
        public int? StartLine { get; set; }

        [Description("Number of lines to return for mode='slice'. Default 120; range 1-500.")]
        public int? LineCount { get; set; }

        [Description("Text or regular expression to match for mode='search'.")]
        public string? Pattern { get; set; }

        [Description("Treat Pattern as a regular expression in mode='search'. Default false.")]
        public bool? Regex { get; set; }

        [Description("Number of surrounding context lines for mode='search'. Default 1; range 0-5.")]
        public int? ContextLines { get; set; }

        [Description("Maximum matches to return for mode='search'. Default 50; range 1-200.")]
        public int? MaxMatches { get; set; }

        [Description("Maximum characters returned in content. Default 10000; range 256-10000.")]
        public int? MaxChars { get; set; }
    }

    public sealed record InspectOutput(
        bool Ok,
        string Mode,
        string? Error = null,
        ToolOutputSliceResult? Slice = null,
        ToolOutputSearchResult? Search = null,
        IReadOnlyList<ToolOutputSpillRecord>? Outputs = null);

    public static ToolDescriptor CreateInspectTool(IToolOutputSpillStore store, Func<string?> conversationIdAccessor)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(conversationIdAccessor);

        return ToolDescriptor.Create<InspectInput, InspectOutput>(
            InspectToolId,
            OwnerAgentId,
            "Inspect an oversized tool output that was spilled outside the active prompt. " +
            "Use mode='slice' with outputId, startLine, and lineCount to read a line range; " +
            "mode='search' with outputId and pattern to find matching lines; or mode='list' to list spilled outputs in this conversation.",
            ToolCostClass.Cheap,
            ToolSideEffect.ReadOnly,
            (input, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                var conversationId = conversationIdAccessor();
                if (string.IsNullOrWhiteSpace(conversationId))
                    return Task.FromResult(new InspectOutput(false, input.Mode ?? "slice", "No active conversation context is available."));

                var mode = string.IsNullOrWhiteSpace(input.Mode) ? "slice" : input.Mode.Trim().ToLowerInvariant();
                switch (mode)
                {
                    case "list":
                        return Task.FromResult(new InspectOutput(true, mode, Outputs: store.List(conversationId)));

                    case "slice":
                        if (string.IsNullOrWhiteSpace(input.OutputId))
                            return Task.FromResult(new InspectOutput(false, mode, "outputId is required for mode='slice'."));
                        var slice = store.Slice(
                            conversationId,
                            input.OutputId.Trim(),
                            input.StartLine ?? 1,
                            input.LineCount ?? 120,
                            input.MaxChars ?? 10_000);
                        return Task.FromResult(slice is null
                            ? new InspectOutput(false, mode, $"Spilled output '{input.OutputId}' was not found in this conversation.")
                            : new InspectOutput(true, mode, Slice: slice));

                    case "search":
                        if (string.IsNullOrWhiteSpace(input.OutputId))
                            return Task.FromResult(new InspectOutput(false, mode, "outputId is required for mode='search'."));
                        if (string.IsNullOrWhiteSpace(input.Pattern))
                            return Task.FromResult(new InspectOutput(false, mode, "pattern is required for mode='search'."));
                        try
                        {
                            var search = store.Search(
                                conversationId,
                                input.OutputId.Trim(),
                                input.Pattern,
                                input.Regex ?? false,
                                input.MaxMatches ?? 50,
                                input.ContextLines ?? 1);
                            return Task.FromResult(search is null
                                ? new InspectOutput(false, mode, $"Spilled output '{input.OutputId}' was not found in this conversation.")
                                : new InspectOutput(true, mode, Search: search));
                        }
                        catch (ArgumentException ex)
                        {
                            return Task.FromResult(new InspectOutput(false, mode, $"Invalid search pattern: {ex.Message}"));
                        }
                        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
                        {
                            return Task.FromResult(new InspectOutput(false, mode, "Search pattern timed out; try a simpler pattern or plain substring search."));
                        }

                    default:
                        return Task.FromResult(new InspectOutput(false, mode, "Unsupported mode. Use 'slice', 'search', or 'list'."));
                }
            },
            keywords: ["spill", "output", "slice", "search", "logs", "context", "inspect"]);
    }
}
