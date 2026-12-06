using System.Text.RegularExpressions;
using SwarmCore.Knowledge;

namespace SwarmCore.Coding.Context;

/// <summary>Result of automatic per-turn retrieval admission in <see cref="CodingContextEngineInjector"/>.</summary>
public sealed record CodingContextRetrievalDecision(bool ShouldRetrieve, string ReasonCode);

/// <summary>
/// Layer 1 intent and admission gate for automatic per-turn coding context injection.
/// Skips trivial conversational acknowledgements and positive-only encyclopedic general-knowledge
/// questions (zero disk scans, zero prompt tokens) while keeping every repository, code-identifier,
/// file-path, quoted-phrase, and first-person workflow question eligible.
/// Explicit <c>context.search</c> tool calls bypass this gate.
/// </summary>
public static class CodingContextRetrievalPolicy
{
    private static readonly Regex BacktickCodeSpanPattern = new(
        @"`[^`\r\n]{2,120}`",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex FilePathOrExtensionPattern = new(
        @"(?:^|[\s(\[""'])(?:[A-Za-z0-9_.-]+/[A-Za-z0-9_./-]+|[A-Za-z0-9_-]+\.(?:cs|csproj|sln|slnx|md|json|razor|xaml|ts|tsx|js|jsx|mjs|cjs|py|ps1|psm1|sh|yml|yaml|xml|sql|css|html|toml|props|targets|txt|go|rs|java|kt|swift|cpp|c|h|hpp))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex WordPattern = new(
        @"[A-Za-z0-9']+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex EncyclopedicGeneralKnowledgePattern = new(
        @"^(?:what\s+is\s+the\s+(?:boiling|freezing|melting)\s+point\s+of\b|" +
        @"what\s+is\s+the\s+(?:capital|population|currency|official\s+language|area|gdp)\s+of\b|" +
        @"what\s+is\s+the\s+(?:speed\s+of\s+light|value\s+of\s+pi|square\s+root\s+of|formula\s+for|chemical\s+(?:formula|symbol)\s+(?:of|for)|atomic\s+(?:number|weight|mass)\s+of|largest\s+(?:country|ocean|planet|continent|river|mountain|desert|city)|tallest\s+(?:mountain|building)|longest\s+river)\b|" +
        @"how\s+many\s+(?:ounces|grams|pounds|kilograms|inches|feet|yards|miles|meters|kilometers|centimeters|millimeters|liters|gallons|cups|tablespoons|teaspoons|seconds|minutes|hours|days|weeks|months|bytes|kilobytes|megabytes|gigabytes)\s+(?:are\s+)?in\s+(?:a|an|one)\b|" +
        @"why\s+(?:is|are)\s+the\s+(?:sky|ocean|sea|sun|moon|earth|grass)\b|" +
        @"how\s+do\s+you\s+(?:spell|pronounce|convert|define)\b|" +
        @"what\s+language\s+is\s+spoken\s+in\b|" +
        @"what\s+currency\s+(?:is\s+used|does\s+[\p{L}\s]+use)\s+in\b|" +
        @"what\s+is\s+the\s+difference\s+between\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> FirstPersonPronouns = new(StringComparer.OrdinalIgnoreCase)
    {
        "i", "me", "my", "mine", "myself", "we", "us", "our", "ours", "ourselves"
    };

    private static readonly HashSet<string> RepositoryScopeTerms = new(StringComparer.OrdinalIgnoreCase)
    {
        "repo", "repository", "codebase", "project", "workspace", "solution", "branch", "commit",
        "commits", "git", "history",
        "skill", "skills", "memory", "doc", "docs", "test", "tests", "build", "release", "installer",
        "pipeline", "config", "configuration", "settings", "endpoint", "migration", "schema",
        "table", "database", "lane", "lanes", "pack", "tool", "tools", "harness", "injector",
        "auditor", "trimmer", "engine", "host", "package", "deploy", "signing", "talavine", "swarmcore",
        "swarmcode"
    };

    private static readonly HashSet<string> ConversationalAckWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ok", "okay", "k", "yes", "yeah", "yep", "yup", "sure", "no", "nope", "nah",
        "thanks", "thank", "ty", "thx", "cheers", "appreciated",
        "good", "great", "awesome", "perfect", "nice", "cool", "fine", "works", "worked", "lgtm",
        "sounds", "looks", "got", "it", "that", "all", "done", "ready",
        "go", "ahead", "continue", "proceed", "carry", "on", "do", "please", "pls",
        "hi", "hello", "hey", "morning", "afternoon", "evening", "you", "so", "much", "very", "well"
    };

    public static CodingContextRetrievalDecision Evaluate(string? rawQuery)
    {
        var query = ContextQueryAnalyzer.StripSyntheticAnnotations(rawQuery).Trim();
        if (query.Length < 3)
            return new CodingContextRetrievalDecision(false, "empty-or-too-short");

        var quotedPhrases = ContextQueryAnalyzer.ExtractQuotedPhrases(query);
        if (quotedPhrases.Count > 0)
            return new CodingContextRetrievalDecision(true, "quoted-phrase");

        var tokens = CodingMarkdownCache.Tokenize(query);
        if (tokens.Count == 0)
            return new CodingContextRetrievalDecision(false, "no-substantive-tokens");

        // Always admit queries naming explicit code spans, file paths/extensions, or code identifiers.
        if (BacktickCodeSpanPattern.IsMatch(query)
            || FilePathOrExtensionPattern.IsMatch(query)
            || tokens.Any(static t => CodingMarkdownCache.IsCodeLikeIdentifier(t) || ContextQueryAnalyzer.IsCodeLikeTerm(t)))
        {
            return new CodingContextRetrievalDecision(true, "code-or-file-anchor");
        }

        var words = WordPattern.Matches(query)
            .Select(static m => m.Value)
            .ToArray();

        // Skip pure conversational acknowledgements / greetings / short control confirmations.
        if (words.Length > 0 && words.Length <= 6 && words.All(ConversationalAckWords.Contains))
            return new CodingContextRetrievalDecision(false, "conversational-ack");

        // Positive-only encyclopedic general-knowledge detection: guarded against first-person
        // pronouns and repository/engineering vocabulary so real repo questions never get skipped.
        var normalized = ContextQueryAnalyzer.NormalizeWhitespace(query).ToLowerInvariant();
        if (!words.Any(FirstPersonPronouns.Contains)
            && !words.Any(RepositoryScopeTerms.Contains)
            && EncyclopedicGeneralKnowledgePattern.IsMatch(normalized))
        {
            return new CodingContextRetrievalDecision(false, "general-knowledge");
        }

        return new CodingContextRetrievalDecision(true, "eligible");
    }

    private static readonly HashSet<string> ContinuationCommandWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "continue", "proceed", "ahead", "carry"
    };

    /// <summary>
    /// True for short active continuation commands (e.g., <c>continue</c>, <c>go ahead</c>, <c>proceed</c>)
    /// as opposed to pure acknowledgements (<c>thanks</c>, <c>ok</c>, <c>lgtm</c>).
    /// </summary>
    public static bool IsContinuationCommand(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        return WordPattern.Matches(query).Any(static m => ContinuationCommandWords.Contains(m.Value));
    }
}
