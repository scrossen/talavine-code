using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using SwarmCode.Hosting;
using SwarmCore.Chat.Components;
using SwarmCore.Coding.Review;
using SwarmCore.Coding.Routing;

namespace SwarmCode.App.Components.Chat;

public partial class LocalChangeReview
{
    [Parameter] public WorkspaceHost? ReviewerWorkspace { get; set; }
    [Parameter] public CodingRouteStatusSnapshot? WorkingRoutes { get; set; }
    [Parameter] public ReviewReviewerChoices ReviewerChoices { get; set; } = new();
    [Parameter] public EventCallback<ReviewReviewerChoices> ReviewerChoicesChanged { get; set; }
    [Parameter] public EventCallback OnReviewCompleted { get; set; }
    [Parameter] public string? ReviewStartBlockedReason { get; set; }

    private CancellationTokenSource _sourceLifetime = new();
    private static readonly GitReviewSide[] ReviewSides = [GitReviewSide.Staged, GitReviewSide.Unstaged];
    private readonly Dictionary<GitReviewSide, StructuredReviewView> _findings = [];
    private readonly Dictionary<GitReviewSide, ReviewFindingsRunView?> _findingProjections = [];
    private readonly Dictionary<GitReviewSide, string> _findingsNotices = [];
    private readonly HashSet<GitReviewSide> _failedFindingsReads = [];
    private readonly HashSet<GitReviewSide> _viewedWrites = [];
    private GitReviewSide? _runningReview;
    private ReviewReviewerCatalog? _primaryCatalog, _secondCatalog;

    private void ResetReviewSource()
    {
        _sourceLifetime.Cancel();
        _sourceLifetime.Dispose();
        _sourceLifetime = new();
        _review = null;
        _message = null;
        _applying = false;
        _runningReview = null;
        _findings.Clear();
        _findingProjections.Clear();
        _findingsNotices.Clear();
        _failedFindingsReads.Clear();
        _viewedWrites.Clear();
        _primaryCatalog = _secondCatalog = null;
    }

    private async Task ReadFindingsAsync(ConversationRunner runner, ChangedFile file, int generation, CancellationToken ct)
    {
        if (ReviewerWorkspace is null) return;
        var revision = _review?.Revision;
        foreach (var side in ReviewSides)
        {
            try
            {
                var view = await runner.ReadStructuredReviewAsync(file.Path, file.OriginalPath, side, revision, ct);
                var projection = await Task.Run(() => ProjectRun(view.LatestRun), ct);
                if (generation != _generation) return;
                _findings[side] = view;
                _findingProjections[side] = projection;
                _failedFindingsReads.Remove(side);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch
            {
                if (generation != _generation) return;
                if (_findings.TryGetValue(side, out var previous))
                    _findings[side] = previous with { Revision = null, Viewed = false, Freshness = StructuredReviewFreshness.Unknown };
                _failedFindingsReads.Add(side);
            }
        }
    }

    private IEnumerable<GitReviewSide> SavedFindingSidesWithoutDiff()
    {
        if (ReviewerWorkspace is null) yield break;
        var visible = _review is { Limitation: null } review ? VisibleDiffs(review).Select(diff => diff.Side).ToArray() : [];
        foreach (var side in ReviewSides)
        {
            if (!visible.Contains(side) && (_findings.GetValueOrDefault(side)?.LatestRun is not null || FindingsNotice(side) is not null))
                yield return side;
        }
    }

    private string? FindingsNotice(GitReviewSide side) => _failedFindingsReads.Contains(side)
        ? "Saved review status is unavailable. Refresh Changes to try again." : _findingsNotices.GetValueOrDefault(side);

    private string? ReviewHold(GitReviewSide side, StructuredReviewView? shown)
    {
        if (_loading) return "Reading the current revision…";
        if (ReviewStartBlockedReason is not null) return ReviewStartBlockedReason;
        if (_review is null || shown?.Revision is null || _review.Revision != shown.Revision)
            return "Refresh Changes to verify the file revision.";
        var diff = side == GitReviewSide.Staged ? _review.Staged : _review.Unstaged;
        if (_review.Limitation is { } limitation) return limitation;
        if (diff.Truncated) return "The diff exceeds the review size limit.";
        if (diff.Hunks.Count == 0) return diff.Limitation ?? "This revision has no supported text diff.";
        return null;
    }

    private async Task StartFindingsAsync(GitReviewSide side, StructuredReviewView? shown, int generation, ReviewReviewerChoices choices)
    {
        if (_runningReview is not null || generation != _generation || !MatchesView(side, shown)
            || ReviewHold(side, shown) is not null || shown?.Revision is not { } revision || choices != ReviewerChoices
            || choices.Primary is not { } primary) return;
        var ct = _sourceLifetime.Token;
        var runner = Runner;
        _runningReview = side;
        _findingsNotices.Remove(side);
        try
        {
            await runner.RunStructuredReviewAsync(revision, side, shown.RunVersion, ToPick(primary),
                choices.UseSecond && choices.Second is { } second ? ToPick(second) : null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (InvalidOperationException ex) { if (generation == _generation) _findingsNotices[side] = ex.Message; }
        catch { if (generation == _generation) _findingsNotices[side] = "Review unavailable. Refresh Changes and try again."; }
        finally { if (!ct.IsCancellationRequested) _runningReview = null; }
        if (ct.IsCancellationRequested) return;
        await LoadAsync();
        if (!ct.IsCancellationRequested) await OnReviewCompleted.InvokeAsync();
    }

    private async Task SaveViewedAsync(GitReviewSide side, StructuredReviewView? shown, int generation, bool viewed)
    {
        if (_loading || generation != _generation || !MatchesView(side, shown)
            || shown?.Revision is not { } revision || revision != _review?.Revision || !_viewedWrites.Add(side)) return;
        var ct = _sourceLifetime.Token;
        _findingsNotices.Remove(side);
        try { await Runner.SetReviewViewedAsync(revision, side, shown.ViewedVersion, viewed, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (InvalidOperationException ex) { if (generation == _generation) _findingsNotices[side] = ex.Message; }
        catch { if (generation == _generation) _findingsNotices[side] = "Viewed could not be saved. Refresh Changes and try again."; }
        finally { if (!ct.IsCancellationRequested) _viewedWrites.Remove(side); }
        if (!ct.IsCancellationRequested) await LoadAsync();
    }

    private bool MatchesView(GitReviewSide side, StructuredReviewView? shown) =>
        ReferenceEquals(_findings.GetValueOrDefault(side), shown);

    private Task ChangeReviewersAsync(int generation, ReviewReviewerChoices expected, ReviewReviewerChoices choices)
        => generation == _generation && expected == ReviewerChoices ? ReviewerChoicesChanged.InvokeAsync(choices) : Task.CompletedTask;

    private async Task LoadReviewerCatalogAsync(int generation, bool second, string laneName)
    {
        if (generation != _generation || ReviewerWorkspace is not { } workspace
            || workspace.Lanes.FirstOrDefault(lane => lane.Name == laneName && !lane.IsNative) is not { } lane
            || ReviewerPick(second)?.Lane != laneName) return;
        var ct = _sourceLifetime.Token;
        var pending = new ReviewReviewerCatalog(lane.Name, [], "Loading model IDs…");
        SetCatalog(second, pending);
        ReviewReviewerCatalog result;
        try
        {
            result = await Task.Run(async () =>
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                using var scope = workspace.Services.CreateScope();
                var catalog = await scope.ServiceProvider.GetRequiredService<CodingModelCatalog>().GetCatalogAsync(lane, timeout.Token);
                return new ReviewReviewerCatalog(lane.Name, catalog.Models,
                    catalog.UnavailableReason is not null ? "Model list unavailable. You can enter an exact model ID." : $"{catalog.Models.Count} model IDs available. Type to filter.");
            }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch { result = new(lane.Name, [], "Model list unavailable. You can enter an exact model ID."); }
        if (!ct.IsCancellationRequested && ReferenceEquals(workspace, ReviewerWorkspace)
            && ReviewerPick(second)?.Lane == laneName && ReferenceEquals(second ? _secondCatalog : _primaryCatalog, pending))
            SetCatalog(second, result);
    }

    private ReviewReviewerPick? ReviewerPick(bool second) => second ? ReviewerChoices.Second : ReviewerChoices.Primary;

    private void SetCatalog(bool second, ReviewReviewerCatalog catalog)
    {
        if (second) _secondCatalog = catalog;
        else _primaryCatalog = catalog;
    }

    private static StructuredReviewPick ToPick(ReviewReviewerPick pick) => new(pick.Lane, pick.Provider, pick.Model.Trim());

    private ReviewFindingsView? ProjectFindings(StructuredReviewView? shown)
    {
        if (shown is null) return null;
        var current = !_loading && shown.Revision is not null && shown.Revision == _review?.Revision;
        return new(current, shown.Viewed, current && !_viewedWrites.Contains(shown.Side), _loading ? ReviewFindingsFreshness.Unknown : shown.Freshness switch
            {
                StructuredReviewFreshness.Current => ReviewFindingsFreshness.Current,
                StructuredReviewFreshness.Stale => ReviewFindingsFreshness.Stale,
                _ => ReviewFindingsFreshness.Unknown,
            }, _findingProjections.GetValueOrDefault(shown.Side));
    }

    private static ReviewFindingsRunView? ProjectRun(StructuredReviewRun? run) =>
        run is null ? null : new(SourceDetails(run.Revision), run.HunkCount, run.LineCount,
                run.Opinions.Select(opinion => new ReviewOpinionView(new(opinion.Requested.Lane, opinion.Requested.Provider, opinion.Requested.Model),
                    opinion.OperationalRoute, opinion.ReportedModel, ProjectOutcome(opinion.Outcome),
                    opinion.Findings.Select(finding => new ReviewFindingView(finding.Severity, finding.File, LineSide(run.Side, finding.Side),
                        finding.StartLine, finding.EndLine, finding.Explanation, finding.Evidence,
                        finding.Confidence.ToString("P0", CultureInfo.CurrentCulture), finding.SuggestedTest)).ToArray(), opinion.Status)).ToArray());

    private static ReviewOpinionState ProjectOutcome(StructuredReviewOutcome outcome) => outcome switch
    {
        StructuredReviewOutcome.Findings => ReviewOpinionState.Findings,
        StructuredReviewOutcome.Empty => ReviewOpinionState.Empty,
        StructuredReviewOutcome.Refused => ReviewOpinionState.Refused,
        StructuredReviewOutcome.Malformed => ReviewOpinionState.Malformed,
        StructuredReviewOutcome.Timeout => ReviewOpinionState.Timeout,
        StructuredReviewOutcome.Held => ReviewOpinionState.Held,
        _ => ReviewOpinionState.Unavailable,
    };

    private static string LineSide(GitReviewSide diff, StructuredReviewLineSide lineSide) => (diff, lineSide) switch
    {
        (GitReviewSide.Staged, StructuredReviewLineSide.Before) => "Before (HEAD)",
        (GitReviewSide.Staged, _) => "After (index)",
        (GitReviewSide.Unstaged, StructuredReviewLineSide.Before) => "Before (index)",
        _ => "After (working file)",
    };

    private static string RouteLabel(CodingLane? lane, string? model, string fallback)
        => model is null ? fallback : lane is null ? model : $"{lane.Provider} / {model}";

    private string FallbackLabel => WorkingRoutes?.Fallback is { } fallback
        ? RouteLabel(fallback.Lane, fallback.Lane?.Model, fallback.State switch
        {
            CodingRefusalFallbackState.Off => "Off",
            CodingRefusalFallbackState.NotPreferred => "Preference off",
            CodingRefusalFallbackState.NotConfigured => "Not configured",
            CodingRefusalFallbackState.Unavailable => "Unavailable",
            _ => "Not checked",
        }) : "Not checked";
}
