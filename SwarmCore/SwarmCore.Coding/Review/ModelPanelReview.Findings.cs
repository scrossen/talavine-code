using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Abstractions.Budgets;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;

namespace SwarmCore.Coding.Review;

public sealed partial class ModelPanelReviewService
{
    private async Task<IReadOnlyList<CodingLane>> ReadLanesAsync(string? task, CancellationToken ct, bool passive = false)
    {
        using var scope = scopes.CreateScope();
        var source = scope.ServiceProvider.GetService<ICodingLaneSource>();
        if (source is null) return [];
        return (await (passive ? source.GetAdmissionLanesAsync(task ?? "", ct) : source.GetLanesAsync(task ?? "", ct)).ConfigureAwait(false)).Lanes;
    }

    private async Task<bool> LocalOnlyAsync(string? task, CancellationToken ct) => LocalInferenceTaskScope.Required ||
        task is not null && taskDestinations is not null && await taskDestinations.RequiresLocalInferenceAsync(task, ct).ConfigureAwait(false);

    public Task<StructuredReviewInput> PrepareChangeAsync(GitChangeReview actual, GitReviewRevision displayed, GitReviewSide side, CancellationToken ct)
        => StructuredReviewInput.CaptureAsync(actual, displayed, side, options.Value.MaxMaterialCharacters, ct);

    public async Task<StructuredReviewRun> ReviewChangeAsync(string task, StructuredReviewInput input,
        StructuredReviewPick primary, StructuredReviewPick? second, Func<CancellationToken, Task> checkOwnerAndRevision, CancellationToken ct)
    {
        StructuredReviewPick[] picks = second is null ? [primary] : [primary, second];
        if (picks.Any(p => !ValidId(p.Lane) || !ValidId(p.Provider) || !ValidId(p.Model)))
            throw new InvalidOperationException("Choose an exact provider and model for each review.");
        if (second is not null && primary.Provider.Equals(second.Provider, StringComparison.OrdinalIgnoreCase) && primary.Model == second.Model)
            throw new InvalidOperationException("Choose a different model for the second opinion.");
        var opinions = new List<StructuredReviewOpinion>();
        foreach (var pick in picks)
        {
            ct.ThrowIfCancellationRequested();
            opinions.Add(await AskAsync(pick).ConfigureAwait(false));
        }
        return new(input.Revision, input.Diff.Side, input.Diff.Hunks.Count, input.LineCount, opinions);

        async Task<StructuredReviewOpinion> AskAsync(StructuredReviewPick pick)
        {
            string? actual = null, reported = null;
            StructuredReviewOpinion Result(StructuredReviewOutcome outcome, string status) => new(pick, actual, reported, outcome, [], status);
            try
            {
                // The same check runs again at the physical invocation, after route resolution and before reservation.
                async Task<CodingLane> Admit(CancellationToken token)
                {
                    await checkOwnerAndRevision(token).ConfigureAwait(false);
                    if (!options.Value.Enabled || taskDestinations is null || taskBudgets is null)
                        throw new ReviewHold("This task has no enabled review and budget policy.");
                    if (await LocalOnlyAsync(task, token).ConfigureAwait(false))
                        throw new ReviewHold("This task requires local inference. Model review has no verified local destination.");
                    var current = await ReadLanesAsync(task, token, passive: true).ConfigureAwait(false);
                    return ResolveExact(current, pick) ?? throw new ReviewHold("The selected reviewer route is unavailable or has changed.");
                }
                using var budget = TaskModelBudgetScope.Enter(taskBudgets, task);
                var lane = await Admit(ct).ConfigureAwait(false);
                var o = options.Value;
                var answer = await DispatchAnswerAsync(lane, o, token => completion.CompleteInertAsync(lane,
                    StructuredReviewInput.Instructions, input.Material(), o.MaxAnswerTokens, Admit, token), ct).ConfigureAwait(false);
                if (ValidId(answer.Provider) && ValidId(answer.Model)) actual = $"{answer.Provider}/{answer.Model}";
                if (ValidId(answer.ModelIdentity?.Model)) reported = answer.ModelIdentity!.Model;
                if (!lane.Provider.Equals(answer.Provider, StringComparison.OrdinalIgnoreCase) || lane.Model != answer.Model)
                    return Result(StructuredReviewOutcome.Unavailable, "The response identified a different operational route.");
                if (answer.UsedNativeComputer || answer.NativeOutput is not null || answer.ToolCalls.Count != 0)
                    return Result(StructuredReviewOutcome.Malformed, "The reviewer returned an unsupported action.");
                if (answer.FailureCategory == LlmFailureCategory.ContentPolicy)
                    return Result(StructuredReviewOutcome.Refused, "The selected reviewer declined.");
                if (answer.FailureCategory == LlmFailureCategory.Timeout) return Result(StructuredReviewOutcome.Timeout, "The reviewer timed out.");
                if (answer.FailureCategory == LlmFailureCategory.MalformedReply || answer.StopReason == ChatStopReason.MaxTokens)
                    return Result(StructuredReviewOutcome.Malformed, "The reviewer returned an incomplete answer.");
                if (answer.FailureCategory is not null || answer.ErrorMessage is not null || answer.StopReason != ChatStopReason.EndTurn)
                    return Result(StructuredReviewOutcome.Unavailable, "The selected reviewer could not finish.");
                var text = answer.Text ?? "";
                if (ModelRefusalDetector.IsOpeningProseRefusal(text)) return Result(StructuredReviewOutcome.Refused, "The selected reviewer declined.");
                var findings = input.Parse(text);
                return new(pick, actual, reported, findings.Count == 0 ? StructuredReviewOutcome.Empty : StructuredReviewOutcome.Findings, findings,
                    findings.Count == 0 ? "The reviewer reported no findings." : "The reviewer reported findings.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (ReviewHold ex) { return Result(StructuredReviewOutcome.Held, ex.Message); }
            catch (MissionBudgetExceededException) { return Result(StructuredReviewOutcome.Held, "The task budget held this request."); }
            catch (TimeoutException) { return Result(StructuredReviewOutcome.Timeout, "The reviewer timed out."); }
            catch (LlmProviderHttpException ex) when (ex.Category == LlmFailureCategory.ContentPolicy)
            { return Result(StructuredReviewOutcome.Refused, "The selected provider declined."); }
            catch (Exception ex) when (ex is FormatException or JsonException)
            { return Result(StructuredReviewOutcome.Malformed, "The answer did not match the finding format or submitted lines."); }
            catch (NotSupportedException) { return Result(StructuredReviewOutcome.Held, "This route has no verified tool-free review transport."); }
            catch (Exception) { return Result(StructuredReviewOutcome.Unavailable, "The selected reviewer could not complete this review."); }
        }
    }

    private static CodingLane? ResolveExact(IReadOnlyList<CodingLane> lanes, StructuredReviewPick pick)
        => Resolve(lanes, new(pick.Lane, pick.Model), out _) is { } lane
            && lane.Provider.Equals(pick.Provider, StringComparison.OrdinalIgnoreCase) && lane.Model == pick.Model ? lane : null;

    private static bool ValidId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 256 && id == id.Trim() && !id.Any(char.IsControl);
    private sealed class ReviewHold(string message) : InvalidOperationException(message);
}
