using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Outcomes;

namespace SwarmCode.Hosting.Outcomes;

/// <summary>
/// Outer-loop <see cref="ITraceOutcomeProposalModel"/> backed by <see cref="ILlmRouter"/>.
/// Proposes concise, durable repository-memory additions from scrubbed failure/correction outcomes.
/// </summary>
public sealed class RouterTraceOutcomeProposalModel(IServiceScopeFactory scopes) : ITraceOutcomeProposalModel
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<TraceOutcomeProposalCandidate>> ProposeRulesAsync(
        TraceOutcomeReviewPrompt prompt,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (prompt.Outcomes.Count == 0) return [];

        using var scope = scopes.CreateScope();
        var router = scope.ServiceProvider.GetRequiredService<ILlmRouter>();

        var body = new StringBuilder();
        body.AppendLine("Review these sanitized coding-agent failure and user-correction outcomes for a repository.");
        body.AppendLine("Propose up to 3 concise, actionable repository-memory rules that would prevent repeat mistakes.");
        body.AppendLine("Return ONLY a JSON array of objects with fields: relativePath (default 'MEMORY.md' or 'memory/<topic>.md'), oldText (null to append/create), newText, rationale.");
        body.AppendLine("Never include secrets, credentials, personal data, or speculative guesses. Return [] if no durable rule is justified.");
        if (!string.IsNullOrWhiteSpace(prompt.CurrentMemoryIndex))
        {
            body.AppendLine("\nCurrent MEMORY.md:\n```markdown");
            body.AppendLine(prompt.CurrentMemoryIndex);
            body.AppendLine("```");
        }
        body.AppendLine("\nRecorded outcomes:");
        foreach (var o in prompt.Outcomes)
        {
            body.AppendLine($"- [{o.Kind}] goal=\"{o.ObjectiveSummary}\" reason=\"{o.OutcomeReason}\"");
            if (o.Steps.Count > 0)
            {
                var steps = string.Join(", ", o.Steps.Select(s => s.IsError ? $"{s.ToolName}(ERR:{s.ErrorExcerpt})" : s.ToolName));
                body.AppendLine($"  steps: {steps}");
            }
        }

        var response = await router.ChatWithToolsAsync(
            FunctionTypes.CodingAssistant,
            new ChatToolUseRequest
            {
                Options = new LlmRouterOptions
                {
                    SourceType = "trace-outcome-review",
                    MaxTokens = 2048,
                    Temperature = 0.1f,
                    RequestCancellationToken = ct,
                    Interactivity = LlmInteractivity.UserWaiting,
                },
                Messages = [ChatMessage.Text(ChatRole.User, body.ToString())],
                Tools = [],
                DisableToolCalls = true,
            },
            ct).ConfigureAwait(false);

        return ParseCandidates(response.Text);
    }

    internal static IReadOnlyList<TraceOutcomeProposalCandidate> ParseCandidates(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var trimmed = raw.Trim();
        var start = trimmed.IndexOf('[');
        var end = trimmed.LastIndexOf(']');
        if (start < 0 || end <= start) return [];

        try
        {
            var slice = trimmed[start..(end + 1)];
            return JsonSerializer.Deserialize<List<TraceOutcomeProposalCandidate>>(slice, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
