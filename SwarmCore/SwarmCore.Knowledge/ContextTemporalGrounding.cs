using System.Globalization;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Context;

namespace SwarmCore.Knowledge;

/// <summary>
/// Resolves relative dates ("last week", "next 7 days", "today", etc.) against a caller-supplied
/// evaluation clock so every host (Talavine Desktop, CRM, Talavine Code) shares identical temporal
/// grounding and window semantics.
/// </summary>
public static class ContextTemporalGrounding
{
    private static readonly Regex RelativeDatePattern = new(
        @"\b(last week|this week|next week|yesterday|today|tomorrow|last month|this month|next month)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex UpcomingDaysPattern = new(
        @"\b(?:next|coming)\s+(?<count>\d{1,2}|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen)\s+days?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static TemporalGroundingInfo Build(DateTimeOffset? now = null)
    {
        var localNow = now ?? DateTimeOffset.Now;
        var today = DateOnly.FromDateTime(localNow.DateTime);
        var currentWeekStart = today.AddDays(-DaysSinceMonday(today.DayOfWeek));
        var lastWeekStart = currentWeekStart.AddDays(-7);
        var lastWeekEnd = currentWeekStart.AddDays(-1);
        var currentMonthStart = new DateOnly(today.Year, today.Month, 1);
        var previousMonthStart = currentMonthStart.AddMonths(-1);
        var previousMonthEnd = currentMonthStart.AddDays(-1);
        var timeZone = TimeZoneInfo.Local;
        var timeZoneDisplay = string.IsNullOrWhiteSpace(timeZone.Id)
            ? timeZone.DisplayName
            : $"{timeZone.Id} ({timeZone.DisplayName})";

        return new TemporalGroundingInfo(
            localNow,
            today,
            lastWeekStart,
            lastWeekEnd,
            previousMonthStart,
            previousMonthEnd,
            timeZoneDisplay);
    }

    public static string BuildPromptBlock(DateTimeOffset? now = null)
        => BuildPromptBlock(query: null, now);

    public static string BuildPromptBlock(string? query, DateTimeOffset? now = null)
    {
        var info = Build(now);
        var window = TryResolveRequestWindow(query, info);
        var relativeRule = window is null
            ? "Relative-date rule: resolve relative dates from the current local date before answering."
            : $"Relative-date rule: \"{window.Phrase}\" means {window.IsoRange} ({window.DisplayRange}).";
        var nearbyRule = window?.IsStrict == true
            ? "Time-window rule: only use evidence dated within this exact window. Do not substitute older or undated evidence as an upcoming item."
            : window?.ShouldSearchNearbyPreviousMonth == true
            ? $"Nearby-date fallback: when the exact requested window has no source-backed match, also consider the previous month ({info.PreviousMonthIsoRange}, {info.PreviousMonthDisplayRange}) as a likely correction window before asking the user."
            : "Nearby-date fallback: do not change the requested window unless the exact window has no source-backed match and there is a single clearly stronger nearby candidate.";

        return $"""
            <temporal-context>
            Current local date: {info.Today:yyyy-MM-dd}
            Current local time: {info.Now:yyyy-MM-dd HH:mm:ss zzz}
            Time zone: {info.TimeZoneDisplay}
            {relativeRule}
            {nearbyRule}
            If the user asks about a relative date, resolve it to exact dates before answering. If no source-backed records exist in that exact window, say that directly, then answer with the single strongest source-backed nearby or likely intended item when the evidence supports it. Do not stop to ask whether to itemize a likely intended item unless there are multiple comparable candidates or the evidence is too thin.
            </temporal-context>
            """;
    }

    public static string AppendRelativeDateHints(string query, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(query) || !HasRelativeDate(query))
        {
            return query;
        }

        var info = Build(now);
        var window = TryResolveRequestWindow(query, info);
        if (window is null)
        {
            return query.Trim() + Environment.NewLine + Environment.NewLine + $"""
                Temporal resolution hint:
                - Current local date is {info.Today:yyyy-MM-dd}.
                - Resolve the relative date in the user request into exact dates before answering.
                - For profile-search evidence, first determine whether source-backed records exist in that exact range.
                - If none exist, preserve the fact that no exact-window records were found before using any nearby candidate.
                """;
        }

        var fallbackLines = window.IsStrict
            ? """
                - Treat the requested window as a hard filter for upcoming results.
                - Do not present an older or undated message as upcoming merely because its wording describes a future action.
                - If no source-backed records fall in the window, say that directly.
                """
            : window.ShouldSearchNearbyPreviousMonth
            ? $"""
                - If the exact week has no match, also consider the previous month, {info.PreviousMonthIsoRange} ({info.PreviousMonthDisplayRange}), as a likely correction window.
                - If none exist, also return enough evidence to answer with the nearest source-backed likely intended candidate, and preserve the fact that it is outside the requested range.
                """
            : """
                - Keep the requested window as the primary filter. Do not substitute a different window unless there is no exact-window match and only one clearly stronger nearby candidate.
                - If no exact-window records exist, preserve that fact in the answer.
                """;

        return query.Trim() + Environment.NewLine + Environment.NewLine + $"""
            Temporal resolution hint:
            - Current local date is {info.Today:yyyy-MM-dd}.
            - Interpret "{window.Phrase}" as {window.IsoRange} ({window.DisplayRange}).
            {fallbackLines}
            - For profile-search evidence, first determine whether travel/receipt records exist in that exact range.
            """;
    }

    public static string? BuildRelativeDateFallbackEvidenceQuery(string query, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(query) || !HasRelativeDate(query))
        {
            return null;
        }

        var info = Build(now);
        var window = TryResolveRequestWindow(query, info);
        if (window?.ShouldSearchNearbyPreviousMonth != true)
        {
            return null;
        }

        return $"""
            Find the source-backed likely intended item for this user request, without treating the relative date as a hard filter:
            {RemoveRelativeDateTerms(query)}

            The exact requested relative-date window was {window.IsoRange} ({window.DisplayRange}). If that window has no matching records, search nearby time as a likely correction, especially the previous month {info.PreviousMonthIsoRange} ({info.PreviousMonthDisplayRange}), and return the closest/highest-confidence related evidence outside the window.

            For trip expense requests, prioritize complete itemization evidence: receipts, expense packet, travel, flight, hotel/lodging, rideshare/taxi, parking, meals/client meal, conference/registration, business purpose, cost center, amounts, totals, dates, vendors, payment methods, and source ids.
            """;
    }

    public static TemporalRequestWindow? TryResolveRequestWindow(string? query, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(query) || !HasRelativeDate(query))
        {
            return null;
        }

        return TryResolveRequestWindow(query, Build(now));
    }

    private static string RemoveRelativeDateTerms(string query)
    {
        var cleaned = RelativeDatePattern.Replace(query, " ");
        cleaned = Regex.Replace(
            cleaned,
            @"\b(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:tember)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\.?\s+\d{1,2}(?:\s*(?:-|\u2013|\u2014|to|through)\s*(?:(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:tember)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\.?\s*)?\d{1,2})?(?:,?\s+\d{4})?\b",
            " ",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        cleaned = Regex.Replace(cleaned, @"\b\d{4}-\d{2}-\d{2}\b", " ", RegexOptions.CultureInvariant);
        cleaned = Regex.Replace(cleaned, @"\s+", " ", RegexOptions.CultureInvariant).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? query.Trim() : cleaned;
    }

    private static bool HasRelativeDate(string value) =>
        RelativeDatePattern.IsMatch(value) || UpcomingDaysPattern.IsMatch(value);

    private static TemporalRequestWindow? TryResolveRequestWindow(string? query, TemporalGroundingInfo info)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var upcomingDays = UpcomingDaysPattern.Match(query);
        if (upcomingDays.Success
            && TryParseDayCount(upcomingDays.Groups["count"].Value, out var dayCount))
        {
            var end = info.Today.AddDays(dayCount - 1);
            return CreateWindow(
                upcomingDays.Value.ToLowerInvariant(),
                info.Today,
                end,
                ShouldSearchNearbyPreviousMonth: false,
                IsStrict: true);
        }

        var currentWeekStart = info.Today.AddDays(-DaysSinceMonday(info.Today.DayOfWeek));
        var currentWeekEnd = currentWeekStart.AddDays(6);
        var currentMonthStart = new DateOnly(info.Today.Year, info.Today.Month, 1);

        if (ContainsRelativePhrase(query, "last week"))
        {
            return new TemporalRequestWindow(
                "last week",
                info.LastWeekStart,
                info.LastWeekEnd,
                info.LastWeekIsoRange,
                info.LastWeekDisplayRange,
                ShouldSearchNearbyPreviousMonth: true);
        }

        if (ContainsRelativePhrase(query, "this week"))
            return CreateWindow("this week", currentWeekStart, currentWeekEnd);

        if (ContainsRelativePhrase(query, "next week"))
            return CreateWindow("next week", currentWeekStart.AddDays(7), currentWeekEnd.AddDays(7));

        if (ContainsRelativePhrase(query, "yesterday"))
            return CreateWindow("yesterday", info.Today.AddDays(-1), info.Today.AddDays(-1));

        if (ContainsRelativePhrase(query, "today"))
            return CreateWindow("today", info.Today, info.Today);

        if (ContainsRelativePhrase(query, "tomorrow"))
            return CreateWindow("tomorrow", info.Today.AddDays(1), info.Today.AddDays(1));

        if (ContainsRelativePhrase(query, "last month"))
        {
            return new TemporalRequestWindow(
                "last month",
                info.PreviousMonthStart,
                info.PreviousMonthEnd,
                info.PreviousMonthIsoRange,
                info.PreviousMonthDisplayRange,
                ShouldSearchNearbyPreviousMonth: false);
        }

        if (ContainsRelativePhrase(query, "this month"))
            return CreateWindow("this month", currentMonthStart, currentMonthStart.AddMonths(1).AddDays(-1));

        if (ContainsRelativePhrase(query, "next month"))
        {
            var nextMonthStart = currentMonthStart.AddMonths(1);
            return CreateWindow("next month", nextMonthStart, nextMonthStart.AddMonths(1).AddDays(-1));
        }

        return null;
    }

    private static TemporalRequestWindow CreateWindow(
        string phrase,
        DateOnly start,
        DateOnly end,
        bool ShouldSearchNearbyPreviousMonth = false,
        bool IsStrict = false) =>
        new(
            phrase,
            start,
            end,
            $"{start:yyyy-MM-dd} through {end:yyyy-MM-dd}",
            start.Year == end.Year
                ? $"{start:MMM d} through {end:MMM d, yyyy}"
                : $"{start:MMM d, yyyy} through {end:MMM d, yyyy}",
            ShouldSearchNearbyPreviousMonth,
            IsStrict);

    private static bool TryParseDayCount(string value, out int dayCount)
    {
        if (int.TryParse(value, out dayCount))
        {
            return dayCount is >= 1 and <= 14;
        }

        dayCount = value.ToLowerInvariant() switch
        {
            "one" => 1,
            "two" => 2,
            "three" => 3,
            "four" => 4,
            "five" => 5,
            "six" => 6,
            "seven" => 7,
            "eight" => 8,
            "nine" => 9,
            "ten" => 10,
            "eleven" => 11,
            "twelve" => 12,
            "thirteen" => 13,
            "fourteen" => 14,
            _ => 0
        };
        return dayCount > 0;
    }

    private static bool ContainsRelativePhrase(string query, string phrase) =>
        Regex.IsMatch(query, $@"\b{Regex.Escape(phrase)}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static int DaysSinceMonday(DayOfWeek dayOfWeek) =>
        dayOfWeek == DayOfWeek.Sunday ? 6 : (int)dayOfWeek - (int)DayOfWeek.Monday;
}

/// <summary>
/// Shared temporal and provenance boundary filters applied across all retrieval lanes
/// by <see cref="ContextPackEngine"/>.
/// </summary>
public static class ContextTemporalFilter
{
    private static readonly Regex IsoDateInEvidencePattern = new(
        @"\b\d{4}-\d{2}-\d{2}\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex NamedDateInEvidencePattern = new(
        @"\b(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:tember)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\.?\s+\d{1,2}(?:st|nd|rd|th)?(?:,?\s+\d{4})?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex WeekdayInEvidencePattern = new(
        @"\b(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Default item kinds representing durable profile/workspace grounding rather than dated
    /// upcoming-event claims; exempt from strict "next N days" filtering.
    /// </summary>
    public static IReadOnlySet<string> DefaultStrictWindowExemptKinds { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "user-memory",
            "significant-person",
            "contact",
            "vibe-record",
            "knowledge-graph-entity",
            "knowledge-graph-path",
            "note-evidence"
        };

    /// <summary>
    /// Enforces <see cref="ContextPolicy.AllowedSourceAccountIds"/> across all items and sources.
    /// Fail-closed: when an allowlist is present, items without sources or citing any out-of-scope
    /// source are removed.
    /// </summary>
    public static void ApplySourceAccountBoundary(
        ContextPolicy policy,
        List<ContextItem> items,
        List<ContextSource> sources)
    {
        if (policy.AllowedSourceAccountIds is null)
        {
            return;
        }

        var allowedSourceIds = sources
            .Where(source => source.AccountId is { } accountId
                && policy.AllowedSourceAccountIds.Contains(accountId))
            .Select(source => source.Id)
            .ToHashSet(StringComparer.Ordinal);

        items.RemoveAll(item => item.SourceIds.Count == 0
            || item.SourceIds.Any(sourceId => !allowedSourceIds.Contains(sourceId)));
        sources.RemoveAll(source => !allowedSourceIds.Contains(source.Id));
    }

    /// <summary>
    /// Enforces an as-of evaluation clock: sources and items observed after <paramref name="asOf"/>
    /// are excluded, and items whose cited sources were all observed after <paramref name="asOf"/>
    /// are dropped. Future <see cref="ContextItem.EffectiveAt"/> values (known upcoming deadlines)
    /// are retained.
    /// </summary>
    public static List<ContextItem> ApplyAsOfBoundary(
        DateTimeOffset asOf,
        IReadOnlyList<ContextItem> items,
        List<ContextSource> sources)
    {
        var future = sources
            .Where(source => source.ObservedAt is { } at && at > asOf)
            .Select(source => source.Id)
            .ToHashSet(StringComparer.Ordinal);
        sources.RemoveAll(source => future.Contains(source.Id));

        var kept = new List<ContextItem>(items.Count);
        foreach (var item in items)
        {
            if (item.ObservedAt is { } observed && observed > asOf) continue;
            if (item.SourceIds.Count == 0 || !item.SourceIds.Any(future.Contains))
            {
                kept.Add(item);
                continue;
            }

            var known = item.SourceIds.Where(id => !future.Contains(id)).ToArray();
            if (known.Length > 0) kept.Add(item with { SourceIds = known });
        }

        return kept;
    }

    public static bool KnownAsOf(DateTime firstSeenAt, DateTimeOffset? asOf)
        => asOf is not { } now
           || firstSeenAt == default
           || DateTime.SpecifyKind(firstSeenAt, DateTimeKind.Utc) <= now.UtcDateTime;

    public static DateTimeOffset? CapAsOf(DateTime? observedAt, DateTimeOffset? asOf)
    {
        if (observedAt is not { } at || at == default) return null;
        var value = new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc));
        return asOf is { } now && value > now ? now : value;
    }

    public static List<ContextItem> FilterItemsForStrictTemporalWindow(
        IEnumerable<ContextItem> items,
        TemporalRequestWindow window,
        IReadOnlySet<string>? exemptKinds = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(window);
        var exempt = exemptKinds ?? DefaultStrictWindowExemptKinds;

        return items
            .Where(item => exempt.Contains(item.Kind)
                           || IsInWindow(item.EffectiveAt, window)
                           || IsInWindow(item.ObservedAt, window)
                           || IsInWindow(item.ExpiresAt, window)
                           || ContainsExplicitDateInWindow(item.Text, window))
            .ToList();
    }

    private static bool IsInWindow(DateTimeOffset? timestamp, TemporalRequestWindow window)
    {
        if (timestamp is null)
        {
            return false;
        }

        var date = DateOnly.FromDateTime(timestamp.Value.LocalDateTime);
        return date >= window.Start && date <= window.End;
    }

    private static bool ContainsExplicitDateInWindow(string? text, TemporalRequestWindow window)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (Match match in IsoDateInEvidencePattern.Matches(text))
        {
            if (DateOnly.TryParseExact(match.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                && date >= window.Start
                && date <= window.End)
            {
                return true;
            }
        }

        foreach (Match match in NamedDateInEvidencePattern.Matches(text))
        {
            if (DateOnly.TryParse(match.Value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var date)
                && date >= window.Start
                && date <= window.End)
            {
                return true;
            }

            if (!Regex.IsMatch(match.Value, @"\b\d{4}\b", RegexOptions.CultureInvariant)
                && DateTime.TryParse(match.Value, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var dateWithoutYear))
            {
                foreach (var year in Enumerable.Range(window.Start.Year, window.End.Year - window.Start.Year + 1))
                {
                    if (dateWithoutYear.Day > DateTime.DaysInMonth(year, dateWithoutYear.Month))
                    {
                        continue;
                    }

                    var candidate = new DateOnly(year, dateWithoutYear.Month, dateWithoutYear.Day);
                    if (candidate >= window.Start && candidate <= window.End)
                    {
                        return true;
                    }
                }
            }
        }

        foreach (Match match in WeekdayInEvidencePattern.Matches(text))
        {
            if (Enum.TryParse<DayOfWeek>(match.Value, ignoreCase: true, out var weekday)
                && WindowContainsWeekday(window, weekday))
            {
                return true;
            }
        }

        return false;
    }

    private static bool WindowContainsWeekday(TemporalRequestWindow window, DayOfWeek weekday)
    {
        var day = window.Start;
        for (var i = 0; i < 7 && day <= window.End; i++, day = day.AddDays(1))
        {
            if (day.DayOfWeek == weekday)
            {
                return true;
            }
        }

        return false;
    }
}
