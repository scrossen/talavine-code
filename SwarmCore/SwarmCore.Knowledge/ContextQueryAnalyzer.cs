using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Context;

namespace SwarmCore.Knowledge;

/// <summary>
/// Shared, source-neutral query analysis and anchor/term extraction for the SwarmCore
/// context engine. Supports pluggable host term suppression (for example, suppressing a
/// profile owner's own name) without hardcoding any customer or user data.
/// </summary>
public static class ContextQueryAnalyzer
{
    public const string AnyTermQueryMarker = "\u0001any:";

    private static readonly char[] AnyTermTrimChars = ['\'', '-'];

    private static readonly Regex SyntheticHintTailPattern = new(
        @"(?:\r?\n)+\s*Temporal resolution hint:[\s\S]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex QuotedPhrasePattern = new(
        "[\"\u201C](?<phrase>(?:\\\\.|[^\"\u201C\u201D]){2,200})[\"\u201D]",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex SubstantiveFileOrHandlePattern = new(
        @"@|\.[A-Za-z0-9]{2,5}\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> GenericOrganizationSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "corp", "corporation", "inc", "incorporated", "llc", "llp", "ltd", "limited", "co",
        "company", "group", "services", "service", "solutions", "systems", "project", "projects",
        "team", "department", "dept", "office", "associates", "partners", "holdings", "enterprises"
    };

    private static readonly HashSet<string> GroundingStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "after", "again", "also", "and", "any", "are", "because", "been", "before", "being",
        "can", "check", "could", "did", "does", "doing", "done", "find", "for", "from", "get", "give",
        "had", "has", "have", "help", "her", "him", "how", "include", "including", "into", "itemize",
        "itemized", "last", "latest", "like", "list", "make", "maybe", "month", "need", "new", "not",
        "now", "off", "old", "one", "our", "out", "over", "please", "pull", "put", "see", "she", "show",
        "some", "tell", "that", "the", "their", "them", "then", "there", "these", "they", "this",
        "those", "through", "today", "together", "tomorrow", "too", "try", "use", "using", "want",
        "was", "week", "were", "what", "when", "where", "which", "who", "why", "with", "year",
        "yesterday", "you", "your"
    };

    private static readonly Regex GroundingWordRegex = new(
        @"\b[a-z0-9][a-z0-9.'-]{2,}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex IsoDatePattern = new(
        @"^(?:19|20)\d{2}-(?:0[1-9]|1[0-2])(?:-(?:0[1-9]|[12]\d|3[01]))?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex CodeLikeTermPattern = new(
        @"\b[A-Za-z][A-Za-z0-9]*-\d{2,}(?:-[A-Za-z0-9]+)*\b|\b\d{2,6}(?:-[A-Za-z0-9]{2,})+\b|\b[A-Z]{2,}\d{2,}[A-Z0-9]*\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex QuotedReplyHeaderPattern = new(
        @"\bOn\s[^\r\n]{1,200}?\bwrote:|-{2,}\s*(?:Original|Forwarded)\s+Message\s*-{2,}|\bFrom:\s[^\r\n]{1,200}?\b(?:Sent|Date):\s",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex MonthWordPattern = new(
        @"\b(jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, Regex> WholeTermPatterns =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AnchoredQuestionFillerWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "after", "again", "before", "being", "between", "could", "every", "happening", "having",
        "please", "should", "since", "still", "their", "there", "these", "thing", "things", "those",
        "today", "tomorrow", "under", "until", "where", "which", "while", "would", "yesterday"
    };

    private static readonly HashSet<string> LeadingQuestionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "What", "Whats", "What's", "Where", "When", "Which", "Who", "Whom", "Whose", "Why", "How",
        "Did", "Does", "Do", "Has", "Have", "Had", "Is", "Are", "Was", "Were", "Can", "Could",
        "Should", "Would", "Will", "Please", "Build", "Compare", "Summarize", "Summarise", "Find",
        "Show", "Tell", "Give", "List", "Explain", "Describe", "Draft", "Write", "Check", "Pull",
        "Itemize", "Untangle", "Prepare", "Review", "Get", "Look", "Remind", "Help", "The", "This",
        "That", "These", "Those", "There", "Here", "Any", "Some", "All", "Every", "Also", "And", "But",
        "Include", "Exclude", "Ignore", "Skip", "Focus", "Note", "Return", "Keep", "Use", "Cover",
        "Highlight", "Format", "Verify", "Make", "Cite", "Only", "Just", "Avoid", "Break", "Send",
        "Update", "Confirm", "Provide", "State", "Add", "Remove", "Prefer", "Prioritize", "Separate",
        "Distinguish", "Flag", "Call", "Point", "Still", "Never", "Always", "Then", "Next", "First",
        "Second", "Finally", "However", "Instead", "Answer", "Reply", "Respond", "Need", "Want"
    };

    private static readonly HashSet<string> MessageDateGoverningWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "in", "during", "since", "from", "throughout", "within",
        "last", "this", "past",
        "my", "our", "your"
    };

    /// <summary>
    /// Removes host-appended prompt hints (such as <c>Temporal resolution hint:</c>
    /// blocks) so synthetic instruction boilerplate and its quoted examples never act
    /// as lexical search terms or strict query anchors.
    /// </summary>
    public static string StripSyntheticAnnotations(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return string.Empty;
        }

        return SyntheticHintTailPattern.Replace(query, string.Empty).Trim();
    }

    /// <summary>
    /// Extracts substantive quoted phrases (multi-word titles/phrases, code-like
    /// identifiers, or email/file literals). Single ordinary quoted words such as
    /// <c>"urgent"</c> or <c>"yes"</c> are NOT treated as mandatory quoted-title anchors.
    /// </summary>
    public static IReadOnlyList<string> ExtractQuotedPhrases(string? query)
    {
        query = StripSyntheticAnnotations(query);
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        return QuotedPhrasePattern.Matches(query)
            .Select(static match => NormalizeWhitespace(UnescapeQuotedPhrase(match.Groups["phrase"].Value)))
            .Where(static phrase => IsSubstantiveQuotedAnchor(phrase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToArray();
    }

    public static bool IsSubstantiveQuotedAnchor(string? phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase)) return false;
        var cleaned = NormalizeWhitespace(phrase);
        if (cleaned.Length < 3 || !cleaned.Any(char.IsLetterOrDigit)) return false;
        var wordCount = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (wordCount >= 2) return true;
        return IsCodeLikeTerm(cleaned) || SubstantiveFileOrHandlePattern.IsMatch(cleaned);
    }

    public static string StripQuotedPhrases(string? query)
    {
        query = StripSyntheticAnnotations(query);
        if (string.IsNullOrWhiteSpace(query))
        {
            return string.Empty;
        }

        return QuotedPhrasePattern.Replace(query, static match =>
        {
            var phrase = NormalizeWhitespace(UnescapeQuotedPhrase(match.Groups["phrase"].Value));
            return IsSubstantiveQuotedAnchor(phrase) ? " " : $" {phrase} ";
        });
    }

    private static string UnescapeQuotedPhrase(string raw)
        => raw.Replace("\\\"", "\"", StringComparison.Ordinal)
              .Replace("\\\\", "\\", StringComparison.Ordinal);

    /// <summary>
    /// Normalizes curly apostrophes/quotes, dashes, diacritics, and whitespace so
    /// quoted phrase matching aligns with SQLite FTS5's <c>unicode61 remove_diacritics 2</c>.
    /// </summary>
    public static string NormalizeQuotedText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var buffer = new char[decomposed.Length];
        var length = 0;
        var previousSpace = true;

        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            var mapped = ch switch
            {
                '\u2018' or '\u2019' or '\u02BC' or '`' => '\'',
                '\u201C' or '\u201D' => '"',
                '\u2013' or '\u2014' or '\u2212' => '-',
                '\u00A0' => ' ',
                _ => ch
            };

            if (char.IsWhiteSpace(mapped))
            {
                if (!previousSpace)
                {
                    buffer[length++] = ' ';
                    previousSpace = true;
                }
            }
            else
            {
                buffer[length++] = mapped;
                previousSpace = false;
            }
        }

        if (length > 0 && buffer[length - 1] == ' ')
        {
            length--;
        }

        return new string(buffer, 0, length);
    }

    public static ContextQueryAnchors ExtractStrictAnchors(
        string? query,
        Func<string, bool>? isSuppressedTerm = null)
    {
        query = StripSyntheticAnnotations(query);
        if (string.IsNullOrWhiteSpace(query))
        {
            return ContextQueryAnchors.Empty;
        }

        var quotedPhrases = ExtractQuotedPhrases(query);
        var unquoted = quotedPhrases.Count > 0 ? StripQuotedPhrases(query) : query;
        var codeIdentifiers = ExtractCodeIdentifiers(unquoted);
        var codeSet = codeIdentifiers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var properNouns = ExtractProperNounPhrases(unquoted, isSuppressedTerm)
            .Where(phrase => !codeSet.Contains(phrase))
            .ToArray();
        var strictProperNouns = ExtractStrictProperNounAnchors(unquoted, isSuppressedTerm)
            .Where(phrase => !codeSet.Contains(phrase))
            .ToArray();
        var distinctivePhrases = BuildDistinctiveSearchPhrases(unquoted, isSuppressedTerm)
            .Where(IsSubstantivePhrase)
            .ToArray();

        return new ContextQueryAnchors(
            quotedPhrases,
            codeIdentifiers,
            properNouns,
            distinctivePhrases,
            strictProperNouns);
    }

    public static bool MatchesQuotedPhrase(string? text, string phrase)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(phrase))
        {
            return false;
        }

        var normalizedText = NormalizeQuotedText(text);
        var normalizedPhrase = NormalizeQuotedText(phrase);
        if (normalizedPhrase.Length == 0)
        {
            return false;
        }

        var startIndex = 0;
        var startsWithWord = char.IsLetterOrDigit(normalizedPhrase[0]);
        var endsWithWord = char.IsLetterOrDigit(normalizedPhrase[^1]);
        while (startIndex <= normalizedText.Length - normalizedPhrase.Length)
        {
            var found = normalizedText.IndexOf(normalizedPhrase, startIndex, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return false;
            }

            var leftOk = !startsWithWord
                         || found == 0
                         || !char.IsLetterOrDigit(normalizedText[found - 1]);
            var afterIndex = found + normalizedPhrase.Length;
            var rightOk = !endsWithWord
                          || afterIndex >= normalizedText.Length
                          || !char.IsLetterOrDigit(normalizedText[afterIndex]);
            if (leftOk && rightOk)
            {
                return true;
            }

            startIndex = found + 1;
        }

        return false;
    }

    public static bool MatchesAnyQuotedPhrase(string? text, IReadOnlyList<string> quotedPhrases)
        => quotedPhrases.Count > 0 && quotedPhrases.Any(phrase => MatchesQuotedPhrase(text, phrase));

    public static bool MatchesAnyQuotedPhraseInSubject(string? itemText, IReadOnlyList<string> quotedPhrases)
    {
        if (quotedPhrases.Count == 0 || string.IsNullOrWhiteSpace(itemText))
        {
            return false;
        }

        var subject = ExtractSubjectFromItemText(itemText);
        return !string.IsNullOrWhiteSpace(subject)
               && quotedPhrases.Any(phrase => MatchesQuotedPhrase(subject, phrase));
    }

    public static bool MatchesStrictAnchor(
        string? text,
        ContextQueryAnchors anchors,
        Func<string, bool>? isSuppressedTerm = null)
    {
        if (string.IsNullOrWhiteSpace(text) || !anchors.HasStrictNamedAnchors)
        {
            return false;
        }

        if (MatchesAnyQuotedPhrase(text, anchors.QuotedPhrases))
        {
            return true;
        }

        foreach (var code in anchors.CodeIdentifiers)
        {
            if (SpecificTermMatches(text, code))
            {
                return true;
            }

            var prefix = CodePrefix(code);
            if (!string.IsNullOrWhiteSpace(prefix)
                && prefix.Length >= 4
                && prefix.Any(char.IsLetter)
                && !IsCommonQueryTopicTerm(prefix)
                && !IsCommonSpecificTerm(prefix, isSuppressedTerm)
                && SpecificTermMatches(text, prefix))
            {
                return true;
            }
        }

        foreach (var phrase in anchors.EffectiveStrictProperNouns)
        {
            if (SpecificTermMatches(text, phrase))
            {
                return true;
            }

            // Multi-word proper names ("Sarah Miller", "Helios Solar Corp"): match when
            // any distinctive non-suffix component token appears, so an email saying
            // "Sarah" or "Helios Solar" still satisfies the anchor.
            var tokens = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length >= 2)
            {
                var distinctiveTokens = tokens
                    .Select(static t => t.Trim('\'', '.', ','))
                    .Select(static t => t.EndsWith("'s", StringComparison.OrdinalIgnoreCase) ? t[..^2] : t)
                    .Where(token => token.Length >= 4
                                    && !GenericOrganizationSuffixes.Contains(token)
                                    && !IsCommonQueryTopicTerm(token)
                                    && !IsCommonSpecificTerm(token, isSuppressedTerm))
                    .ToArray();
                if (distinctiveTokens.Length > 0
                    && distinctiveTokens.Any(token => SpecificTermMatches(text, token)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Normalized query grounding terms used consistently by both corpus-IDF
    /// pre-fetching (<see cref="BuildCorpusFrequencyLookupTerms"/>) and
    /// <see cref="ContextPackAuditor"/> (retains domain nouns such as <c>expense</c>
    /// and <c>payment</c> while filtering stop/framing/relative-time words).
    /// </summary>
    public static IReadOnlySet<string> BuildQueryGroundingTerms(string? query)
    {
        query = StripSyntheticAnnotations(query);
        if (string.IsNullOrWhiteSpace(query))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return GroundingWordRegex.Matches(query)
            .Select(static m => NormalizeGroundingTerm(m.Value))
            .Where(static term => term.Length >= 3 && !GroundingStopWords.Contains(term))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static string NormalizeGroundingTerm(string term)
    {
        var normalized = term.Trim('\'', '.', '-', '_').ToLowerInvariant();
        return normalized.Length > 4 && normalized.EndsWith('s')
            ? normalized[..^1]
            : normalized;
    }

    /// <summary>
    /// Shared corpus-frequency lookup vocabulary: unions topic terms, raw + normalized
    /// grounding terms, code identifiers, and anchor tokens so every downstream consumer
    /// (trimmer, fusion, auditor) sees exact corpus frequencies for every term it scores.
    /// </summary>
    public static IReadOnlyList<string> BuildCorpusFrequencyLookupTerms(
        string? query,
        Func<string, bool>? isSuppressedTerm = null)
    {
        query = StripSyntheticAnnotations(query);
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var topicTerms = BuildQueryTopicTerms(query, isSuppressedTerm);
        var groundingTerms = BuildQueryGroundingTerms(query);
        var rawGroundingWords = GroundingWordRegex.Matches(query)
            .Select(static m => m.Value.Trim('\'', '.', '-', '_'))
            .Where(static term => term.Length >= 3 && !GroundingStopWords.Contains(term));
        var anchors = ExtractStrictAnchors(query, isSuppressedTerm);

        return topicTerms
            .Concat(groundingTerms)
            .Concat(rawGroundingWords)
            .Concat(anchors.CodeIdentifiers)
            .Concat(anchors.ProperNounPhrases.SelectMany(static p => p.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .Concat(anchors.QuotedPhrases.SelectMany(static p => p.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .Select(static t => t.Trim('\'', '.', ',', '"', '\u201C', '\u201D'))
            .Where(static t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToArray();
    }

    public static bool MatchesAnyDistinctivePhrase(string? text, IReadOnlyList<string> phrases)
    {
        if (string.IsNullOrWhiteSpace(text) || phrases.Count == 0)
        {
            return false;
        }

        var normalizedText = NormalizeWhitespace(text);
        return phrases.Any(phrase =>
            !string.IsNullOrWhiteSpace(phrase)
            && normalizedText.Contains(phrase, StringComparison.OrdinalIgnoreCase));
    }

    public static ContextIdfCoverage ComputeIdfCoverage(
        string? text,
        IReadOnlySet<string> queryTerms,
        ContextTermFrequencies? termFrequencies)
    {
        if (queryTerms.Count == 0)
        {
            return new ContextIdfCoverage(1.0, 0.0, 0.0, 0, 0);
        }

        var hasCorpus = termFrequencies?.HasCorpus == true;
        var totalWeight = 0.0;
        var matchedWeight = 0.0;
        var matchedCount = 0;

        foreach (var term in queryTerms)
        {
            var weight = hasCorpus ? termFrequencies!.InverseDocumentFrequency(term) : 1.0;
            totalWeight += weight;
            if (!string.IsNullOrWhiteSpace(text) && SpecificTermMatches(text, term))
            {
                matchedWeight += weight;
                matchedCount++;
            }
        }

        var ratio = totalWeight > 0 ? Math.Clamp(matchedWeight / totalWeight, 0.0, 1.0) : 0.0;
        return new ContextIdfCoverage(ratio, matchedWeight, totalWeight, matchedCount, queryTerms.Count);
    }

    public static bool IsAnchoredQuestion(string? query, Func<string, bool>? isSuppressedTerm = null)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        var anchors = ExtractStrictAnchors(query, isSuppressedTerm);
        if (anchors.HasStrictNamedAnchors || IsExactTopicLookup(query))
        {
            return true;
        }

        return anchors.DistinctivePhrases.Count > 0;
    }

    public static bool IsSubstantiveToken(string token)
        => token.Length >= 4
           && !AnchoredQuestionFillerWords.Contains(token)
           && !LeadingQuestionWords.Contains(token)
           && !IsCommonQueryTopicTerm(token);

    public static bool IsExactTopicLookup(string query)
        => Regex.IsMatch(query.Trim(), @"^[A-Za-z][A-Za-z0-9'-]{3,127}$", RegexOptions.CultureInvariant)
           && IsSubstantiveToken(query.Trim());

    public static bool IsSubstantivePhrase(string phrase)
    {
        var tokens = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length > 0
               && tokens.All(static token => token.Length >= 3
                   && !AnchoredQuestionFillerWords.Contains(token)
                   && !LeadingQuestionWords.Contains(token))
               && tokens.Any(static token => token.Length >= 5);
    }

    public static IReadOnlyList<string> BuildAnchoredQuestionQueries(
        string query,
        IReadOnlySet<string> specificTerms,
        Func<string, bool>? isSuppressedTerm = null)
    {
        var queries = new List<string>();
        var anchors = ExtractStrictAnchors(query, isSuppressedTerm);

        // Exact quoted phrases (for example, a quoted email subject or document title)
        // must execute as literal FTS5 phrase queries ahead of everything else. When the
        // query has no other named anchors outside the quotes, do NOT shred the quoted
        // phrase into isolated common words that drown out the exact match.
        foreach (var quoted in anchors.QuotedPhrases)
        {
            queries.Add($"\"{quoted}\"");
        }

        if (anchors.HasQuotedOnlyAnchors)
        {
            return queries
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        var unquoted = anchors.QuotedPhrases.Count > 0 ? StripQuotedPhrases(query) : StripSyntheticAnnotations(query);
        if (IsExactTopicLookup(unquoted)) queries.Add(unquoted.Trim());
        queries.AddRange(anchors.ProperNounPhrases.Take(6));
        queries.AddRange(anchors.CodeIdentifiers.Concat(specificTerms.Where(IsCodeLikeTerm))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4));
        queries.AddRange(anchors.DistinctivePhrases);

        var eventMonths = EventMonthContentTerms(unquoted).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var anyTerms = BuildQueryTopicTerms(unquoted, isSuppressedTerm)
            .Concat(specificTerms.Where(term => !anchors.QuotedPhrases.Any(q => q.Contains(term, StringComparison.OrdinalIgnoreCase))))
            .Concat(Regex.Matches(unquoted, @"\b[A-Za-z][A-Za-z0-9'-]{3,}\b", RegexOptions.CultureInvariant)
                .Select(static match => match.Value.Trim(AnyTermTrimChars)))
            .Where(token => eventMonths.Contains(token)
                || (token.Length >= 4
                    && !AnchoredQuestionFillerWords.Contains(token)
                    && !LeadingQuestionWords.Contains(token)
                    && !IsCommonSpecificTerm(token, isSuppressedTerm)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(static term => term.Length)
            .ThenBy(static term => term, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToArray();
        if (anyTerms.Length >= 2)
        {
            queries.Add(AnyTermQueryMarker + string.Join(' ', anyTerms));
        }

        return queries
            .Where(static q => !string.IsNullOrWhiteSpace(q))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<string> BuildEvidenceSupplementQueries(
        string query,
        IReadOnlySet<string> specificTerms,
        Func<string, bool>? isSuppressedTerm = null)
    {
        var queries = new List<string>();
        var anchors = ExtractStrictAnchors(query, isSuppressedTerm);
        foreach (var quoted in anchors.QuotedPhrases)
        {
            queries.Add($"\"{quoted}\"");
        }

        if (anchors.HasQuotedOnlyAnchors)
        {
            return queries
                .Select(static q => q.Trim())
                .Where(static q => q.Length >= 3)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        var unquoted = anchors.QuotedPhrases.Count > 0 ? StripQuotedPhrases(query) : StripSyntheticAnnotations(query);
        queries.AddRange(BuildDistinctiveSearchPhrases(unquoted, isSuppressedTerm));

        foreach (var term in anchors.ProperNounPhrases.Take(6))
        {
            queries.Add(term);
        }

        foreach (var term in BuildQueryTopicTerms(unquoted, isSuppressedTerm)
                     .OrderByDescending(static term => term.Length)
                     .ThenBy(static term => term, StringComparer.OrdinalIgnoreCase)
                     .Take(8))
        {
            queries.Add(term);
        }

        foreach (var term in anchors.CodeIdentifiers
                     .Concat(specificTerms.Where(static t => IsCodeLikeTerm(t) || LooksLikeAddressTerm(t)))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .Take(8))
        {
            queries.Add(term);
            var prefix = CodePrefix(term);
            if (!string.IsNullOrWhiteSpace(prefix))
            {
                queries.Add(prefix);
            }
        }

        foreach (var term in specificTerms
                     .Where(t => !IsCodeLikeTerm(t) && !LooksLikeAddressTerm(t) && LooksLikeScopedLookupTerm(t, isSuppressedTerm))
                     .Take(16))
        {
            queries.Add(term);
        }

        if (ContainsAny(unquoted, "receipt", "receipts", "expense", "expenses", "itemize", "itemized"))
            queries.AddRange(["receipt", "paid invoice"]);

        if (ContainsAny(unquoted, "invoice", "invoices", "billing", "charge", "charges", "refund", "payment", "card"))
            queries.AddRange(["invoice", "charge", "refund", "payment"]);

        if (ContainsAny(unquoted, "offer", "offers", "deal", "deals", "quote", "quotes", "compare", "comparison", "option", "options", "backup", "leverage"))
            queries.AddRange(["offer", "quote", "backup", "deposit"]);

        if (ContainsAny(unquoted, "account", "case", "claim", "warranty", "legal", "dispute", "evidence", "brief", "packet", "deadline", "missing"))
            queries.AddRange(["account", "case", "claim", "warranty", "deadline", "missing", "authorization"]);

        return queries
            .Select(static q => q.Trim())
            .Where(static q => q.Length >= 3)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(40)
            .ToArray();
    }

    public static IReadOnlyList<string> BuildDistinctiveSearchPhrases(
        string query,
        Func<string, bool>? isSuppressedTerm = null)
    {
        query = StripSyntheticAnnotations(query);
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var tokens = Regex.Matches(
                query,
                @"\b[A-Za-z][A-Za-z0-9'-]{2,}\b",
                RegexOptions.CultureInvariant)
            .Select(static match => match.Value.Trim('\'', '-'))
            .Select(static token => token.EndsWith("'s", StringComparison.OrdinalIgnoreCase)
                ? token[..^2]
                : token)
            .ToArray();
        var phrases = new List<string>();
        for (var size = 3; size >= 2; size--)
        {
            for (var index = 0; index <= tokens.Length - size; index++)
            {
                var window = tokens.Skip(index).Take(size).ToArray();
                if (window.Any(token => IsCommonQueryTopicTerm(token)
                                        || IsCommonSpecificTerm(token, isSuppressedTerm)))
                {
                    continue;
                }

                phrases.Add(string.Join(' ', window));
            }
        }

        return phrases
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(static phrase => phrase.Split(' ').Length)
            .ThenByDescending(static phrase => phrase.Length)
            .Take(4)
            .ToArray();
    }

    public static bool ShouldExpandThreadEvidence(string query)
        => ContainsAny(
            query,
            "all",
            "every",
            "itemize",
            "compare",
            "compile",
            "evidence",
            "source",
            "sources",
            "source-cited",
            "citation",
            "citations",
            "cite",
            "cited",
            "timeline",
            "history",
            "saga",
            "packet",
            "brief",
            "report",
            "options",
            "offers",
            "receipts",
            "invoices",
            "dispute",
            "case",
            "deadline",
            "deadlines",
            "access",
            "schedule",
            "commitment",
            "commitments",
            "relationship",
            "relationships",
            "who sent",
            "sender",
            "backup",
            "leverage",
            "open loops",
            "what changed");

    public static IReadOnlySet<string> BuildEvidenceTermSet(string query)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddIfQueryContains(terms, query, ["receipt", "receipts", "expense", "expenses", "itemize"], ["receipt", "receipts", "paid", "total"]);
        AddIfQueryContains(terms, query, ["invoice", "invoices", "billing", "charge", "charges", "refund", "payment", "card"], ["invoice", "charge", "charged", "refund", "payment", "paid", "card"]);
        AddIfQueryContains(terms, query, ["offer", "offers", "deal", "deals", "quote", "quotes", "compare", "comparison", "option", "options"], ["offer", "quote", "deposit", "apr", "rate", "promo", "expires", "ends", "through", "available", "price", "total", "otd", "trade", "payoff", "order"]);
        AddIfQueryContains(terms, query, ["account", "case", "claim", "warranty", "legal", "dispute", "evidence", "brief", "packet"], ["account", "case", "claim", "warranty", "authorized", "authorization", "administrator", "missing", "deadline"]);
        AddIfQueryContains(terms, query, ["deadline", "missing", "open loop", "open loops", "commitment", "commitments"], ["deadline", "missing", "provide", "upload", "send", "confirm"]);
        AddIfQueryContains(terms, query, ["renewal", "packet"], ["renewal", "packet", "deadline", "due", "invoice"]);
        AddIfQueryContains(terms, query, ["schedule", "estimate", "signed estimate", "relationship", "relationships"], ["schedule", "estimate", "signed", "confirm", "confirmation", "noon", "relationship"]);
        return terms;
    }

    public static IReadOnlySet<string> BuildQueryTopicTerms(
        string query,
        Func<string, bool>? isSuppressedTerm = null)
    {
        query = StripSyntheticAnnotations(query);
        if (string.IsNullOrWhiteSpace(query))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var terms = Regex.Matches(query, @"\b[A-Za-z][A-Za-z0-9'-]{2,}\b", RegexOptions.CultureInvariant)
            .Select(static match => match.Value.Trim('\'', '-'))
            .Where(term => term.Length >= 3
                           && !IsCommonQueryTopicTerm(term)
                           && !IsCommonSpecificTerm(term, isSuppressedTerm))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(32)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (ContainsAny(query, "phone-text", "phone text", "text message", "text-message", "group text", "group-text"))
        {
            terms.Add("sms");
        }

        foreach (var month in EventMonthContentTerms(query))
        {
            terms.Add(month);
        }

        return terms;
    }

    public static IReadOnlyList<string> EventMonthContentTerms(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var months = new List<string>();
        foreach (Match month in MonthWordPattern.Matches(query))
        {
            if (!LooksLikeMessageDateReference(query, month))
            {
                months.Add(month.Value);
            }
        }

        return months;
    }

    public static IReadOnlySet<string> BuildDiscriminativeQueryTerms(
        IReadOnlyList<ContextItem> items,
        IReadOnlySet<string> queryTopicTerms)
    {
        if (items.Count == 0 || queryTopicTerms.Count == 0)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return queryTopicTerms
            .Select(term => new
            {
                Term = term,
                Matches = items.Count(item => SpecificTermMatches(item.Text, term)),
            })
            .Where(static candidate => candidate.Matches > 0)
            .OrderBy(static candidate => candidate.Matches)
            .ThenByDescending(static candidate => candidate.Term.Length)
            .Take(8)
            .Select(static candidate => candidate.Term)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static IReadOnlySet<string> BuildSpecificEvidenceTerms(
        string query,
        IEnumerable<string> supportingTexts,
        Func<string, bool>? isSuppressedTerm = null)
    {
        query = StripSyntheticAnnotations(query);
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddSpecificTermsFromText(query, terms, includeProperNouns: true, isSuppressedTerm);
        foreach (var text in supportingTexts.Take(12))
        {
            AddSpecificTermsFromText(text, terms, includeProperNouns: false, isSuppressedTerm);
        }

        return terms
            .Where(static term => term.Length >= 3)
            .OrderByDescending(static term => IsCodeLikeTerm(term))
            .ThenByDescending(static term => LooksLikeAddressTerm(term))
            .ThenBy(static term => term.Length)
            .Take(80)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static IReadOnlySet<string> BuildSupportingSpecificEvidenceTerms(
        IEnumerable<string> supportingTexts,
        Func<string, bool>? isSuppressedTerm = null)
    {
        var terms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in supportingTexts.Take(8))
        {
            AddSpecificTermsFromText(text, terms, includeProperNouns: true, isSuppressedTerm);
        }

        return terms
            .Where(term => term.Length >= 3 && !IsCommonSpecificTerm(term, isSuppressedTerm))
            .OrderByDescending(static term => IsCodeLikeTerm(term))
            .ThenByDescending(static term => LooksLikeAddressTerm(term))
            .ThenBy(static term => term.Length)
            .Take(80)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<string> ExtractProperNounPhrases(
        string text,
        Func<string, bool>? isSuppressedTerm = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var results = new List<string>();
        foreach (Match match in Regex.Matches(
                     text,
                     @"\b(?:[A-Z][A-Za-z0-9&'.-]{2,})(?:\s+[A-Z][A-Za-z0-9&'.-]{2,}){0,3}\b",
                     RegexOptions.CultureInvariant))
        {
            var value = StripLeadingQuestionWords(NormalizeWhitespace(match.Value));
            if (IsSentenceStart(text, match.Index))
            {
                value = StripLeadingSentenceCommonWords(value);
            }

            if (value.Length >= 4 && !IsCommonSpecificTerm(value, isSuppressedTerm))
            {
                results.Add(value);
            }
        }

        return results
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Extracts high-specificity proper-noun anchors suitable for fail-closed gating:
    /// excludes sentence-initial single capitalized words (which are frequently ordinary
    /// English nouns such as "Shipping" or "Roofing") and short ALL-CAPS letter-only
    /// domain acronyms (such as "HVAC" or "PDF").
    /// </summary>
    public static IReadOnlyList<string> ExtractStrictProperNounAnchors(
        string text,
        Func<string, bool>? isSuppressedTerm = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var results = new List<string>();
        foreach (Match match in Regex.Matches(
                     text,
                     @"\b(?:[A-Z][A-Za-z0-9&'.-]{2,})(?:\s+[A-Z][A-Za-z0-9&'.-]{2,}){0,3}\b",
                     RegexOptions.CultureInvariant))
        {
            var atSentenceStart = IsSentenceStart(text, match.Index);
            var value = StripLeadingQuestionWords(NormalizeWhitespace(match.Value));
            if (atSentenceStart)
            {
                value = StripLeadingSentenceCommonWords(value);
            }

            if (value.Length < 4 || IsCommonSpecificTerm(value, isSuppressedTerm))
            {
                continue;
            }

            var words = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (atSentenceStart && words.Length == 1)
            {
                // Sentence-initial single capitalized words are commonly ordinary nouns
                // ("Shipping status for order", "Roofing warranty check"), not mandatory
                // named entities.
                continue;
            }

            if (words.Length == 1 && IsShortAllCapsAcronym(words[0]))
            {
                continue;
            }

            results.Add(value);
        }

        return results
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsShortAllCapsAcronym(string token)
        => token.Length is >= 2 and <= 4
           && token.All(static c => c is >= 'A' and <= 'Z');

    private static bool IsSentenceStart(string text, int index)
    {
        var cursor = index - 1;
        while (cursor >= 0 && char.IsWhiteSpace(text[cursor]))
        {
            cursor--;
        }

        return cursor < 0 || text[cursor] is '.' or '?' or '!' or ':' or ';' or '\n' or '\r';
    }

    private static string StripLeadingSentenceCommonWords(string phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase))
        {
            return string.Empty;
        }

        var words = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var skip = 0;
        while (skip < words.Length
               && (LeadingQuestionWords.Contains(words[skip])
                   || AnchoredQuestionFillerWords.Contains(words[skip])
                   || IsCommonQueryTopicTerm(words[skip])))
        {
            skip++;
        }

        return skip == 0 ? phrase : string.Join(' ', words.Skip(skip));
    }

    public static string StripLeadingQuestionWords(string phrase)
    {
        var words = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var skip = 0;
        while (skip < words.Length && LeadingQuestionWords.Contains(words[skip]))
        {
            skip++;
        }

        return skip == 0 ? phrase : string.Join(' ', words.Skip(skip));
    }

    public static int CountSpecificTermOverlap(string text, IReadOnlySet<string> specificTerms)
    {
        if (specificTerms.Count == 0 || string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var count = 0;
        foreach (var term in specificTerms)
        {
            if (SpecificTermMatches(text, term))
            {
                count++;
                if (count >= 3)
                {
                    return count;
                }
            }
        }

        return count;
    }

    public static bool SpecificTermMatches(string text, string term)
    {
        if (string.IsNullOrWhiteSpace(term))
        {
            return false;
        }

        if (term.Length <= 3 && term.All(static c => !char.IsLetter(c) || char.IsUpper(c)))
        {
            return Regex.IsMatch(text, $@"(?<![A-Za-z0-9]){Regex.Escape(term)}(?![A-Za-z0-9])", RegexOptions.CultureInvariant);
        }

        if (term.Length <= 4 && !term.Any(char.IsWhiteSpace))
        {
            return Regex.IsMatch(text, $@"(?<![A-Za-z0-9]){Regex.Escape(term)}(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return text.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    public static int CountEvidenceTermOverlap(string text, IReadOnlySet<string> evidenceTerms)
    {
        if (evidenceTerms.Count == 0 || string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var count = 0;
        foreach (var term in evidenceTerms)
        {
            if (!EvidenceTermMatches(text, term))
            {
                continue;
            }

            count++;
            if (count >= 3)
            {
                return count;
            }
        }

        return count;
    }

    public static bool EvidenceTermMatches(string text, string term)
    {
        if (term.Equals("apr", StringComparison.OrdinalIgnoreCase))
        {
            return Regex.IsMatch(text, @"(?<![A-Za-z0-9])APR(?![A-Za-z0-9])", RegexOptions.CultureInvariant)
                   || Regex.IsMatch(text, @"(?<![A-Za-z0-9])apr(?![A-Za-z0-9]).{0,32}\b(?:rate|finance|financing|promo|offer)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        var pattern = $@"(?<![A-Za-z0-9]){Regex.Escape(term)}(?![A-Za-z0-9])";
        return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static string? ExtractSubjectFromItemText(string? itemText)
    {
        if (string.IsNullOrWhiteSpace(itemText)) return null;
        var match = Regex.Match(itemText, @"Subject: (?<subject>[^\r\n]{1,200}?)\.(?:\s|$)", RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["subject"].Value : null;
    }

    public static int SubjectTermOverlap(string itemText, IReadOnlySet<string> terms)
    {
        if (terms.Count == 0 || string.IsNullOrWhiteSpace(itemText)) return 0;
        var subject = ExtractSubjectFromItemText(itemText);
        if (string.IsNullOrWhiteSpace(subject)) return 0;
        var count = 0;
        foreach (var term in terms)
        {
            if (SpecificTermMatches(subject, term))
            {
                count++;
                if (count >= 3) break;
            }
        }

        return count;
    }

    public static (DateTime Start, DateTime End)? TryInferMonthRange(string query, DateTimeOffset now)
    {
        var month = MonthWordPattern.Match(query);
        if (!month.Success || !LooksLikeMessageDateReference(query, month))
        {
            return null;
        }

        var monthNumber = MonthNumber(month.Value);
        if (monthNumber is null)
        {
            return null;
        }

        var yearMatch = Regex.Match(query, @"\b20\d{2}\b", RegexOptions.CultureInvariant);
        var year = yearMatch.Success
            ? int.Parse(yearMatch.Value, CultureInfo.InvariantCulture)
            : now.Year;
        if (query.Contains("last", StringComparison.OrdinalIgnoreCase)
            && monthNumber.Value > now.Month
            && !yearMatch.Success)
        {
            year--;
        }

        var start = new DateTime(year, monthNumber.Value, 1, 0, 0, 0, DateTimeKind.Utc);
        return (start, start.AddMonths(1));
    }

    public static bool LooksLikeMessageDateReference(string query, Match month)
    {
        var before = query[..month.Index].TrimEnd();
        var precedingWord = Regex.Match(before, @"([A-Za-z']+)\s*$", RegexOptions.CultureInvariant).Groups[1].Value;
        return MessageDateGoverningWords.Contains(precedingWord);
    }

    public static bool IsCodeLikeTerm(string term)
    {
        if (string.IsNullOrWhiteSpace(term)) return false;
        var trimmed = term.Trim();
        if (IsoDatePattern.IsMatch(trimmed)) return false;
        return CodeLikeTermPattern.IsMatch(trimmed);
    }

    private static IReadOnlyList<string> ExtractCodeIdentifiers(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return CodeLikeTermPattern.Matches(text)
            .Select(static match => match.Value.Trim())
            .Where(static value => !IsoDatePattern.IsMatch(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();
    }

    public static bool LooksLikeAddressTerm(string term)
        => Regex.IsMatch(term, @"\d{2,6}\s+|\b(?:Ave|Avenue|St|Street|Rd|Road|Dr|Drive|Ln|Lane|Way|Blvd|Boulevard|Court|Ct)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool LooksLikeScopedLookupTerm(string term, Func<string, bool>? isSuppressedTerm = null)
    {
        if (string.IsNullOrWhiteSpace(term) || term.Length > 64 || IsCommonSpecificTerm(term, isSuppressedTerm))
        {
            return false;
        }

        return term.Any(char.IsDigit)
               || term.Any(char.IsWhiteSpace)
               || term.Length >= 5;
    }

    public static string? CodePrefix(string term)
    {
        var index = term.LastIndexOf('-');
        return index > 2 ? term[..index] : null;
    }

    public static bool ContainsEvidenceDenseSignals(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return Regex.IsMatch(
            text,
            @"\$\d[\d,]*(?:\.\d{2})?|\b\d+(?:\.\d+)?%|\b(?:invoice|receipt|total|charged?|refund|deposit|quote|offer|case|claim|warranty|deadline|account|confirmation|confirmed|pending|appointment|authorization|authorized|missing|paid|payment|due|expires?|through|before|after|access|schedule|estimate|signed|relationship|headcount|attendees?|participants?)\b|\b(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\s+\d{1,2}\b|\b(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    public static bool LooksLikeQuotedThreadAggregate(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var headers = QuotedReplyHeaderPattern.Matches(text).Count;
        if (headers >= 2) return true;
        var nestedQuoteLines = 0;
        foreach (var line in text.Split('\n'))
            if (line.TrimStart().StartsWith(">>", StringComparison.Ordinal)) nestedQuoteLines++;
        return headers >= 1 && nestedQuoteLines >= 3;
    }

    public static string NormalizeThreadSubject(string? subject)
    {
        var text = (subject ?? string.Empty).Trim();
        while (true)
        {
            var stripped = Regex.Replace(text, @"^(re|fw|fwd|aw|sv)\s*:\s*", string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (stripped == text) break;
            text = stripped;
        }

        return Regex.Replace(text.ToLowerInvariant(), @"\s+", " ").Trim();
    }

    public static string NormalizeSubjectKey(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return string.Empty;
        }

        var normalized = NormalizeWhitespace(subject);
        while (normalized.StartsWith("Re:", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase))
        {
            var colonIndex = normalized.IndexOf(':');
            normalized = normalized[(colonIndex + 1)..].Trim();
        }

        return normalized;
    }

    public static bool ContainsAny(string value, params string[] terms)
        => !string.IsNullOrEmpty(value) && terms.Any(term => WholeTermPattern(term).IsMatch(value));

    public static string NormalizeWhitespace(string value)
        => Regex.Replace(value, @"\s+", " ", RegexOptions.CultureInvariant).Trim();

    public static bool IsCommonQueryTopicTerm(string term)
    {
        var normalized = term.Trim().ToLowerInvariant();
        if (normalized.Length == 0)
        {
            return true;
        }

        return normalized is
            "about" or "above" or "after" or "again" or "against" or "all" or "also" or "and" or "any" or "are" or
            "been" or "before" or "being" or "below" or "between" or "both" or "but" or "can" or "could" or
            "alias" or "aliases" or "bracket" or "brackets" or "build" or "cited" or "citation" or "citations" or
            "cite" or "compare" or "compile" or "communication" or "communications" or "confirmed" or "confirmation" or "context" or "current" or
            "decide" or "detail" or "details" or "distinguish" or "document" or "draft" or "each" or "email" or
            "emailed" or "every" or "find" or "first" or "for" or "from" or "give" or "grab" or "had" or "has" or
            "have" or "having" or "help" or "including" or "into" or "itemize" or "last" or "latest" or "make" or
            "keep" or "message" or "messages" or "more" or "moving" or "need" or "new" or "not" or "number" or "off" or "old" or "older" or "one" or "only" or
            "out" or "paid" or "please" or "possibly" or "recent" or "reply" or "report" or "request" or "respond" or "response" or "say" or "says" or "search" or "send" or "sent" or "show" or "some" or "source" or "sources" or "subject" or "that" or "the" or
            "their" or "them" or "then" or "there" or "these" or "this" or "through" or "text" or "texted" or "tell" or
            "trying" or "update" or "updates" or "use" or "used" or "want" or "was" or "were" or "what" or "when" or "which" or "with" or "without" or
            "user" or "verbatim" or "work" or "would" or "you" or "your" or
            "january" or "february" or "march" or "april" or "may" or "june" or "july" or "august" or
            "september" or "october" or "november" or "december" or
            "jan" or "feb" or "mar" or "apr" or "jun" or "jul" or "aug" or "sep" or "sept" or "oct" or "nov" or "dec" or
            "trip" or
            "offer" or "offers" or "deal" or "deals" or "quote" or "quotes" or "option" or "options" or
            "receipt" or "receipts" or "expense" or "expenses" or "invoice" or "invoices" or "billing" or
            "charge" or "charges" or "deposit" or "deposits" or "payment" or "payments" or "refund" or "refunds" or "card" or
            "account" or "actual" or "case" or "channels" or "claim" or "claims" or "conflicting" or "facts" or
            "warranty" or "deadline" or "evidence" or "saga";
    }

    public static bool IsCommonSpecificTerm(string term, Func<string, bool>? isSuppressedTerm = null)
    {
        var normalized = term.Trim().ToLowerInvariant();
        if (normalized.EndsWith("'s", StringComparison.Ordinal))
        {
            normalized = normalized[..^2];
        }

        if (normalized.Contains("message evidence", StringComparison.Ordinal)
            || normalized.Contains("pipeline", StringComparison.Ordinal)
            || normalized.StartsWith("excerpt", StringComparison.Ordinal)
            || normalized.StartsWith("subject", StringComparison.Ordinal))
        {
            return true;
        }

        if (isSuppressedTerm?.Invoke(normalized) == true)
        {
            return true;
        }

        return normalized is "talavine"
            or "use talavine"
            or "context build"
            or "context build-pack"
            or "build-pack"
            or "from"
            or "cite"
            or "please"
            or "thanks"
            or "thank"
            or "subject"
            or "email"
            or "message evidence email"
            or "tags"
            or "stream"
            or "routing"
            or "mailtype"
            or "knowledgeworthy"
            or "knowledge worthy"
            or "source"
            or "sources"
            or "important"
            or "notifications"
            or "notification"
            or "records"
            or "record"
            or "personal"
            or "work"
            or "sent"
            or "receipt"
            or "receipts"
            or "monday"
            or "tuesday"
            or "wednesday"
            or "thursday"
            or "friday"
            or "saturday"
            or "sunday"
            or "january"
            or "february"
            or "march"
            or "april"
            or "may"
            or "june"
            or "july"
            or "august"
            or "september"
            or "october"
            or "november"
            or "december"
            or "jan"
            or "feb"
            or "mar"
            or "apr"
            or "jun"
            or "jul"
            or "aug"
            or "sep"
            or "sept"
            or "oct"
            or "nov"
            or "dec"
            or "current"
            or "latest"
            or "message";
    }

    private static void AddSpecificTermsFromText(
        string text,
        HashSet<string> terms,
        bool includeProperNouns,
        Func<string, bool>? isSuppressedTerm)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        foreach (Match match in CodeLikeTermPattern.Matches(text))
        {
            var value = match.Value.Trim();
            if (IsoDatePattern.IsMatch(value)) continue;
            terms.Add(value);
            var prefix = CodePrefix(value);
            if (!string.IsNullOrWhiteSpace(prefix) && prefix.Length >= 2)
            {
                terms.Add(prefix);
            }
        }

        foreach (Match match in Regex.Matches(
                     text,
                     @"\b\d{2,6}\s+(?:[A-Z][A-Za-z0-9'.-]*\s+){0,4}(?:Ave|Avenue|St|Street|Rd|Road|Dr|Drive|Ln|Lane|Way|Blvd|Boulevard|Court|Ct)\b",
                     RegexOptions.CultureInvariant))
        {
            var address = NormalizeWhitespace(match.Value);
            terms.Add(address);
            foreach (var token in address.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                         .Where(token => token.Length >= 4 && !IsCommonSpecificTerm(token, isSuppressedTerm)))
            {
                terms.Add(token);
            }
        }

        if (!includeProperNouns)
        {
            return;
        }

        foreach (var phrase in ExtractProperNounPhrases(text, isSuppressedTerm))
        {
            terms.Add(phrase);
        }
    }

    private static void AddIfQueryContains(
        HashSet<string> terms,
        string query,
        IReadOnlyList<string> triggers,
        IReadOnlyList<string> values)
    {
        if (!triggers.Any(trigger => query.Contains(trigger, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        foreach (var value in values)
        {
            terms.Add(value);
        }
    }

    private static int? MonthNumber(string month)
    {
        var key = month[..Math.Min(month.Length, 3)].ToLowerInvariant();
        return key switch
        {
            "jan" => 1,
            "feb" => 2,
            "mar" => 3,
            "apr" => 4,
            "may" => 5,
            "jun" => 6,
            "jul" => 7,
            "aug" => 8,
            "sep" => 9,
            "oct" => 10,
            "nov" => 11,
            "dec" => 12,
            _ => null
        };
    }

    private static Regex WholeTermPattern(string term)
    {
        if (WholeTermPatterns.TryGetValue(term, out var cached)) return cached;
        var pattern = new Regex(
            $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(term.Trim())}(?:s|es)?(?![\p{{L}}\p{{N}}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (WholeTermPatterns.Count < 512) WholeTermPatterns.TryAdd(term, pattern);
        return pattern;
    }
}

public sealed record ContextQueryAnchors(
    IReadOnlyList<string> QuotedPhrases,
    IReadOnlyList<string> CodeIdentifiers,
    IReadOnlyList<string> ProperNounPhrases,
    IReadOnlyList<string> DistinctivePhrases,
    IReadOnlyList<string>? StrictProperNounAnchors = null)
{
    public static ContextQueryAnchors Empty { get; } = new([], [], [], [], []);

    public IReadOnlyList<string> EffectiveStrictProperNouns
        => StrictProperNounAnchors ?? ProperNounPhrases;

    public bool HasLiteralAnchor
        => QuotedPhrases.Count > 0 || CodeIdentifiers.Count > 0;

    public bool HasStrictNamedAnchors
        => QuotedPhrases.Count > 0 || CodeIdentifiers.Count > 0 || EffectiveStrictProperNouns.Count > 0;

    public bool HasQuotedOnlyAnchors
        => QuotedPhrases.Count > 0 && CodeIdentifiers.Count == 0 && EffectiveStrictProperNouns.Count == 0;
}

public readonly record struct ContextIdfCoverage(
    double CoverageRatio,
    double MatchedWeight,
    double TotalWeight,
    int MatchedCount,
    int TotalTerms);
