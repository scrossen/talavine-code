using System.Text.RegularExpressions;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCore.Coding.Observability;

public sealed record WebsiteOutcome(string Id, string Site, string? Url, string Title, string State, string? Summary,
    DateTimeOffset AtUtc, string? Contribution, string? ReportId, string? Evidence);
public sealed record WebsiteGroup(string Site, IReadOnlyList<WebsiteOutcome> Outcomes);
public sealed record WebsiteActivity(string Key, string Site, string Url, string Kind, int Attempt, DateTimeOffset AtUtc);
public sealed record GoalProgressData(Guid GoalId, string ConversationId, string Objective, string Status, int Attempt,
    IReadOnlyList<WebsiteGroup> Sites, int ResultsTotal, int ResultOffset, int ResultsLoaded, bool MoreResults,
    IReadOnlyList<WebsiteActivity> Activity, int ActivityTotal, int ActivityOffset, int ActivityLoaded, bool MoreActivity,
    IReadOnlyList<GoalReport> Reports, IReadOnlyList<RepairProgressView> Repairs, string? LastFailure)
{
    public string? StartingModel { get; init; }
    public string? AttentionSummary { get; init; }
    public IReadOnlyList<Agents.AgentModelRoute> ModelRoutes { get; init; } = [];
}
public interface ICodingGoalProgressReader
{
    Task<GoalProgressData?> ReadAsync(Guid goalId, int resultOffset = 0, int activityOffset = 0, CancellationToken ct = default);
}

public static partial class GoalProgressView
{
    // LastFailure is historical diagnostic data, not proof the current goal needs a person.
    public static string? Attention(ContinualObjectiveStatus status) => status switch
    {
        ContinualObjectiveStatus.WaitingForInput => "The agent needs your answer. Open work to read its question and reply.",
        ContinualObjectiveStatus.Uncertain => "An earlier step needs checking. Open work and choose Resume so the agent can check the saved result.",
        ContinualObjectiveStatus.AttentionRequired or ContinualObjectiveStatus.Failed or ContinualObjectiveStatus.DeliveryBlocked
            => "Work needs help continuing. Open work to see the latest issue and the next step.",
        _ => null
    };

    /// <summary>Remove credentials, query and fragment from both target and label; local/service addresses are not public outcomes.</summary>
    public static string? SafeUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.IsLoopback || !string.IsNullOrEmpty(uri.UserInfo) || !uri.Host.Contains('.')
            || System.Net.IPAddress.TryParse(uri.Host, out _) || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) return null;
        return uri.GetLeftPart(UriPartial.Path);
    }
    public static string Text(string? text, int maximum = 1000)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var bounded = text.Length > 16000 ? text[..16000] : text;
        var clean = Url().Replace(bounded, m => {
            var url = m.Value.TrimEnd('.', ',', ')', ']');
            return (SafeUrl(url) ?? "[private link]") + m.Value[url.Length..];
        });
        return clean.Length <= maximum ? clean : clean[..maximum] + "…";
    }
    public static IReadOnlyList<WebsiteGroup> Group(Guid goalId, IEnumerable<GoalResult> results, IEnumerable<GoalReport> reports)
    {
        var ownReports = reports.Where(r => r.GoalId == goalId).OrderByDescending(r => r.RecordedUtc).ToArray();
        return results.Where(r => r.GoalId == goalId).Select(r =>
        {
            var url = SafeUrl(r.Url);
            var report = ownReports.FirstOrDefault(p => p.ResultIds.Contains(r.Id, StringComparer.Ordinal)
                || r.ExternalId is { Length: > 0 } id && p.ResultIds.Contains(id, StringComparer.Ordinal));
            return new WebsiteOutcome(r.Id, url is null ? "Other recorded work" : new Uri(url).IdnHost, url,
                Text(r.Title, 200), r.State.ToString(), Text(r.Summary), r.OccurredAtUtc,
                report is null ? null : Text(report.Achieved ?? report.Headline, 1800), report?.Id, Text(r.Evidence, 500));
        }).GroupBy(r => r.Site, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key)
            .Select(g => new WebsiteGroup(g.Key, g.OrderByDescending(r => r.AtUtc).ToArray())).ToArray();
    }
    public static IReadOnlyList<WebsiteActivity> Describe(IEnumerable<CodingGoalLedgerEntry> entries)
        => entries.SelectMany(e => e.Links.Select(link => SafeUrl(link.Url)).Where(url => url is not null).Distinct(StringComparer.Ordinal)
            .Select(url => new WebsiteActivity(e.Key + "/" + url, new Uri(url!).IdnHost, url!, e.Kind.ToString(), e.Attempt, e.AtUtc))).ToArray();
    [GeneratedRegex("https?://[^\\s<>\\\"']+", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 100)]
    private static partial Regex Url();
}
