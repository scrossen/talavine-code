using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Abstractions.LlmRouting;

namespace SwarmCore.LlmRouting.Providers;

/// <summary>
/// Wire-protocol and catalog helpers for the Antigravity CLI (<c>agy</c>),
/// Google's successor to standalone <c>@google/gemini-cli</c> for personal
/// Google-account subscriptions.
/// </summary>
public static class AntigravityCliProtocol
{
    public const string CommandName = "agy";

    /// <summary>
    /// Conservative UTF-8 byte ceiling for a single user prompt sent over
    /// <c>agy --input-format stream-json</c>. Empirically <c>agy</c> silently
    /// truncates single user messages past ~191 KB (cutting off trailing tool
    /// definitions and reply instructions in multi-turn tool-use runs). Failing
    /// fast with a context-overflow error lets <c>ToolUseAgentEngine</c> compact
    /// the transcript and continue on the same lane cleanly.
    /// </summary>
    public const int MaxSinglePromptBytes = 180_000;

    /// <summary>
    /// Effective tool-use context window (in tokens) reported to <c>ToolUseAgentEngine</c>
    /// when <c>GeminiCli</c> executes via <c>agy</c>. Because <see cref="MaxSinglePromptBytes"/>
    /// is an input-only stdin wire ceiling (model output and reasoning do not consume stdin
    /// bytes), 80,000 tokens with <c>ContextWindowBudget</c>'s default reserves triggers
    /// proactive compaction around ~144 KB of raw prompt text (keeping multi-step evidence
    /// batches intact without premature compaction churn), while leaving headroom for JSON
    /// escaping below the 180 KB hard limit.
    /// </summary>
    public const int MaxSinglePromptContextWindowTokens = 80_000;

    /// <summary>
    /// Inline session-only settings passed in non-native print/tool-use mode so
    /// <c>agy</c> acts as a pure LLM completion when SwarmCore owns tool execution.
    /// </summary>
    public const string PureTextSettingsJson = """{"permissions":{"deny":["*"]}}""";

    public static bool IsAntigravityExecutable(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return false;
        var normalized = executablePath.Trim().Trim('"').Replace('\\', '/');
        var fileName = Path.GetFileNameWithoutExtension(normalized);
        return fileName.Equals(CommandName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses <c>agy models</c> tab-separated stdout (<c>&lt;slug&gt;\t&lt;Display Name&gt;</c>)
    /// into a prefixed <see cref="LlmModelCatalog"/>. Blank lines and non-model
    /// status banners are ignored.
    /// </summary>
    public static LlmModelCatalog ParseModelCatalog(string? standardOutput, string modelPrefix)
    {
        var slugs = ParseModelSlugs(standardOutput);
        var models = new List<string>(slugs.Count);
        var details = new List<LlmCatalogModel>(slugs.Count);
        foreach (var slug in slugs)
        {
            var id = $"{modelPrefix}:{slug}";
            models.Add(id);
            details.Add(new LlmCatalogModel(
                Id: id,
                ContextTokens: null,
                SupportsTools: true,
                InputPricePerMillionUsd: null,
                OutputPricePerMillionUsd: null,
                EndpointModerated: null));
        }

        return new LlmModelCatalog(models, "Installed Antigravity CLI catalog")
        {
            Details = details
        };
    }

    /// <summary>
    /// Extracts valid model slugs from <c>agy models</c> stdout.
    /// </summary>
    public static IReadOnlyList<string> ParseModelSlugs(string? standardOutput)
    {
        if (string.IsNullOrWhiteSpace(standardOutput)) return [];

        var slugs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in standardOutput.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            // `agy models` prints `<slug>\t<Display Name>` (or whitespace-separated
            // slug + display name). Reject diagnostic lines such as "Fetching available models..."
            // or "Error: ...".
            var tabIndex = line.IndexOf('\t');
            if (tabIndex <= 0) continue;

            var slug = line[..tabIndex].Trim();
            if (!IsPlausibleModelSlug(slug)) continue;
            if (seen.Add(slug)) slugs.Add(slug);
        }

        return slugs;
    }

    private static bool IsPlausibleModelSlug(string slug)
    {
        if (slug.Length < 3 || slug.Length > 128) return false;
        if (!char.IsAsciiLetter(slug[0])) return false;
        foreach (var c in slug)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_')) return false;
        }
        return true;
    }

    /// <summary>
    /// Maps a normalized Gemini CLI model tag (e.g. <c>default</c>, <c>pro</c>,
    /// <c>flash</c>, or a concrete slug like <c>gemini-4-neon-high</c>) to an
    /// <c>agy --model</c> value, optionally adapting effort tier (<c>low</c>,
    /// <c>medium</c>, <c>high</c>, <c>xhigh</c>) for alias selections when
    /// matching slugs have been discovered. Never overrides an explicit concrete slug.
    /// </summary>
    public static string? ResolveModelArgument(
        string? normalizedModel,
        IReadOnlyList<string>? discoveredSlugs = null,
        string? reasoningEffort = null)
    {
        var normalizedEffort = NormalizeEffortTier(reasoningEffort);
        if (string.IsNullOrWhiteSpace(normalizedModel))
        {
            return ResolveEffortForAlias(discoveredSlugs, normalizedEffort, preferFlash: false);
        }

        var trimmed = normalizedModel.Trim();
        var colon = trimmed.IndexOf(':');
        if (colon >= 0) trimmed = trimmed[(colon + 1)..].Trim();
        if (trimmed.Length == 0
            || trimmed.Equals("default", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveEffortForAlias(discoveredSlugs, normalizedEffort, preferFlash: false);
        }

        if (trimmed.Equals("pro", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveEffortForAlias(discoveredSlugs, normalizedEffort, preferFlash: false)
                   ?? PickPreferredSlug(discoveredSlugs, preferFlash: false);
        }

        if (trimmed.Equals("flash", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveFlashForEffort(discoveredSlugs, normalizedEffort)
                   ?? PickPreferredSlug(discoveredSlugs, preferFlash: true);
        }

        return trimmed;
    }

    internal static string? NormalizeEffortTier(string? reasoningEffort)
    {
        if (string.IsNullOrWhiteSpace(reasoningEffort)) return null;
        var trimmed = reasoningEffort.Trim().ToLowerInvariant();
        return trimmed switch
        {
            "low" or "medium" or "high" or "xhigh" => trimmed,
            _ => null
        };
    }

    private static string? ResolveEffortForAlias(
        IReadOnlyList<string>? slugs,
        string? normalizedEffort,
        bool preferFlash)
    {
        if (normalizedEffort is null || slugs is null || slugs.Count == 0)
        {
            return null;
        }

        var suffix = "-" + normalizedEffort;
        if (normalizedEffort == "low")
        {
            return slugs.FirstOrDefault(s => s.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                                             && !s.Contains("orchestrator", StringComparison.OrdinalIgnoreCase)
                                             && s.Contains("flash", StringComparison.OrdinalIgnoreCase)
                                             && s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                   ?? slugs.FirstOrDefault(s => s.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                                                && !s.Contains("orchestrator", StringComparison.OrdinalIgnoreCase)
                                                && s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        }

        if (preferFlash)
        {
            return ResolveFlashForEffort(slugs, normalizedEffort);
        }

        return slugs.FirstOrDefault(s => s.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                                         && !s.Contains("flash", StringComparison.OrdinalIgnoreCase)
                                         && !s.Contains("orchestrator", StringComparison.OrdinalIgnoreCase)
                                         && s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    private static string? ResolveFlashForEffort(IReadOnlyList<string>? slugs, string? normalizedEffort)
    {
        if (normalizedEffort is null || slugs is null || slugs.Count == 0) return null;
        var suffix = "-" + normalizedEffort;
        return slugs.FirstOrDefault(s => s.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                                         && !s.Contains("orchestrator", StringComparison.OrdinalIgnoreCase)
                                         && s.Contains("flash", StringComparison.OrdinalIgnoreCase)
                                         && s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    private static string? PickPreferredSlug(IReadOnlyList<string>? slugs, bool preferFlash)
    {
        if (slugs is null || slugs.Count == 0) return null;

        if (preferFlash)
        {
            return slugs.FirstOrDefault(s => s.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                                             && s.Contains("flash", StringComparison.OrdinalIgnoreCase)
                                             && s.EndsWith("-medium", StringComparison.OrdinalIgnoreCase))
                   ?? slugs.FirstOrDefault(s => s.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                                                && s.Contains("flash", StringComparison.OrdinalIgnoreCase)
                                                && s.EndsWith("-high", StringComparison.OrdinalIgnoreCase))
                   ?? slugs.FirstOrDefault(s => s.Contains("flash", StringComparison.OrdinalIgnoreCase));
        }

        // Prefer flagship Gemini reasoning models when `gemini-cli:pro` is requested.
        return slugs.FirstOrDefault(s => s.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                                         && !s.Contains("flash", StringComparison.OrdinalIgnoreCase)
                                         && !s.Contains("orchestrator", StringComparison.OrdinalIgnoreCase)
                                         && s.EndsWith("-high", StringComparison.OrdinalIgnoreCase))
               ?? slugs.FirstOrDefault(s => s.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                                            && !s.Contains("flash", StringComparison.OrdinalIgnoreCase)
                                            && !s.Contains("orchestrator", StringComparison.OrdinalIgnoreCase)
                                            && s.EndsWith("-medium", StringComparison.OrdinalIgnoreCase))
               ?? slugs.FirstOrDefault(s => s.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                                            && !s.Contains("flash", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Builds the NDJSON line written to <c>agy --input-format stream-json</c> stdin.
    /// Sending prompts via stdin avoids the Windows 32 KB command-line length limit
    /// and eliminates argument-quoting hazards.
    /// </summary>
    public static string BuildUserInputEnvelope(string prompt)
        => JsonSerializer.Serialize(new
        {
            @event = "user",
            message = new { content = prompt }
        }) + "\n";

    public static IReadOnlyList<string> BuildPrintArguments(string? resolvedModel)
    {
        var args = new List<string>
        {
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--disable-slash-commands",
            "--settings", PureTextSettingsJson
        };
        if (!string.IsNullOrWhiteSpace(resolvedModel))
        {
            args.Add("--model");
            args.Add(resolvedModel);
        }
        return args;
    }

    public sealed record StreamJsonOutcome(
        bool IsSuccess,
        string Text,
        ChatUsage? Usage,
        string? Error);

    /// <summary>
    /// Extracts the final response text and measured token usage from
    /// <c>agy --output-format stream-json</c> stdout.
    /// </summary>
    public static StreamJsonOutcome ParseStreamJsonOutput(string? standardOutput)
    {
        if (string.IsNullOrWhiteSpace(standardOutput))
        {
            return new StreamJsonOutcome(false, string.Empty, null, null);
        }

        var streamedText = new StringBuilder();
        string? resultResponse = null;
        string? resultError = null;
        bool? resultSuccess = null;
        ChatUsage? usage = null;

        foreach (var rawLine in standardOutput.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] != '{') continue;

            JsonObject? evt;
            try { evt = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException) { continue; }
            if (evt is null) continue;

            var eventType = (string?)evt["event"];
            if (string.Equals(eventType, "step_update", StringComparison.OrdinalIgnoreCase)
                && evt["step_update"] is JsonObject step
                && string.Equals((string?)step["step_type"], "agent_response", StringComparison.OrdinalIgnoreCase))
            {
                if ((string?)step["text_delta"] is { Length: > 0 } delta)
                {
                    streamedText.Append(delta);
                }
            }
            else if (string.Equals(eventType, "result", StringComparison.OrdinalIgnoreCase)
                     && evt["result"] is JsonObject result)
            {
                var status = (string?)result["status"];
                resultSuccess = string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase);
                resultResponse = (string?)result["response"];
                resultError = (string?)result["error"];
                usage = ReadUsageObject(result["usage"] as JsonObject);
            }
        }

        var text = !string.IsNullOrWhiteSpace(resultResponse)
            ? resultResponse.Trim()
            : streamedText.ToString().Trim();
        var succeeded = resultSuccess ?? (text.Length > 0);
        return new StreamJsonOutcome(succeeded, text, usage, resultError);
    }

    public static ChatUsage? ReadUsageObject(JsonObject? usage)
    {
        if (usage is null) return null;
        var input = ReadNonNegativeInt(usage["input_tokens"]);
        var output = ReadNonNegativeInt(usage["output_tokens"]);
        var cached = ReadNonNegativeInt(usage["cache_read_tokens"]);
        if (input is null || output is null) return null;
        return new ChatUsage(input.Value, output.Value)
        {
            CachedInputTokens = cached ?? 0
        };
    }

    private static int? ReadNonNegativeInt(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var intVal) && intVal >= 0) return intVal;
        if (value.TryGetValue<long>(out var longVal) && longVal is >= 0 and <= int.MaxValue) return (int)longVal;
        return null;
    }
}
