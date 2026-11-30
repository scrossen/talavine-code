using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Goals;

/// <summary>Read-only dependency monitor. This never executes the goal or calls a model.</summary>
public sealed class GoalEmailCoordinator(FileCodingGoalStore goals,
    Func<string, JsonObject, CancellationToken, Task<string>> readMailbox,
    Func<ContinualObjectiveSnapshot, CancellationToken, Task<bool>>? dispatch = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
    private readonly SemaphoreSlim _cycle = new(1, 1);

    public static JsonObject Input(ExternalMessageWaitCriteria criteria, string? profile = null) => new()
    {
        ["accountId"] = criteria.AccountId.ToString(), ["sender"] = criteria.Sender,
        ["sinceUtc"] = criteria.SinceUtc.ToString("O"), ["deadlineUtc"] = criteria.DeadlineUtc.ToString("O"),
        ["subjectContains"] = criteria.SubjectContains, ["threadKey"] = criteria.ThreadKey,
        ["waitSeconds"] = 0, ["expectedProfileIdentity"] = profile,
    };

    // The app-control bridge wraps a serialized tool value; direct MCP returns the value itself.
    public static JsonObject Decode(string raw)
    {
        JsonNode? value = JsonNode.Parse(raw);
        for (var layer = 0; layer < 5; layer++)
        {
            if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text)) { value = JsonNode.Parse(text); continue; }
            if (value is JsonObject wrapper && wrapper.ContainsKey("result"))
            {
                if (wrapper["isError"]?.GetValue<bool>() == true) throw new InvalidOperationException("Mailbox read was refused.");
                value = wrapper["result"]; continue;
            }
            break;
        }
        return value as JsonObject ?? throw new InvalidDataException("The mailbox returned no structured result.");
    }

    /// <summary>Revalidate one existing saved dependency; this read creates no watch, send or new task authority.</summary>
    public static async Task<bool> AdmitExistingScopeAsync(CodingGoalEmailWait wait,
        Func<string, JsonObject, CancellationToken, Task<string>> readMailbox, CancellationToken ct)
    {
        try
        {
            var result = Decode(await readMailbox(wait.App, Input(wait.Criteria, wait.ProfileIdentity), ct).ConfigureAwait(false));
            var observed = result["criteria"]?.Deserialize<ExternalMessageWaitCriteria>(Json);
            return result["profileIdentity"]?.GetValue<string>() == wait.ProfileIdentity && observed == wait.Criteria
                && result["status"]?.GetValue<string>() is "waiting" or "matched" or "expired" or "incomplete";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    public async Task PollAsync(CancellationToken ct = default)
    {
        if (!await _cycle.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var inventory = await goals.WithGoalsAsync(rows => Task.FromResult(rows.ToArray()), ct).ConfigureAwait(false);
            foreach (var goal in inventory)
            {
                await goals.DisarmForeignEmailWaitsAsync(goal.Id, ct).ConfigureAwait(false);
                if (ContinualObjectiveStateMachine.IsTerminal(goal.Status) || goal.Status == ContinualObjectiveStatus.Paused
                    || goal.Mission is not null || goal.PausedByParentId is not null) continue;
                foreach (var wait in CodingGoalPayload.Read(goal).EmailWaits.Where(w => w.State == "Armed" && w.OwnerProfileIdentity == goals.EmailOwnerProfileIdentity
                    && w.Intent == CodingGoalEmailWait.IntentFor(goal)))
                {
                    try
                    {
                        var response = Decode(await readMailbox(wait.App, Input(wait.Criteria, wait.ProfileIdentity), ct).ConfigureAwait(false));
                        if (response["profileIdentity"]?.GetValue<string>() != wait.ProfileIdentity) continue;
                        var status = response["status"]?.GetValue<string>();
                        if (status == "matched")
                        {
                            var evidence = response["messages"]?.Deserialize<ExternalMessageEvidence[]>(Json) ?? [];
                            await goals.ObserveEmailAsync(goal.Id, wait, "Matched", evidence, ct).ConfigureAwait(false);
                        }
                        else if (status == "expired" && response["complete"]?.GetValue<bool>() == true)
                            await goals.ObserveEmailAsync(goal.Id, wait, "Expired", [], ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception) { /* Offline, incomplete, profile-changed and permission errors retain the original dependency. */ }
                }
                await goals.RecoverEmailWaitAsync(goal.Id, ct).ConfigureAwait(false);
                var current = await goals.GetAsync(goal.Id, ct).ConfigureAwait(false);
                if (current is not null && CanDispatch(current, goals.EmailOwnerProfileIdentity) && dispatch is not null) await dispatch(current, ct).ConfigureAwait(false);
            }
        }
        finally { _cycle.Release(); }
    }

    public static bool CanDispatch(ContinualObjectiveSnapshot goal, string? ownerProfileIdentity = null) => ownerProfileIdentity is not null && goal.Status == ContinualObjectiveStatus.RetryScheduled
        && goal.LeaseToken is null && goal.PausedByParentId is null && goal.ExternalDependency is null && goal.TargetClarification is null
        && goal.ConstraintConflict is null && goal.IntegrationConflict is null && CodingGoalPayload.Read(goal).EmailWakePending
        && CodingGoalPayload.Read(goal).EmailWaits.Any(w => w.OwnerProfileIdentity == ownerProfileIdentity && (w.State is "Matched" or "Expired") && w.Intent == CodingGoalEmailWait.IntentFor(goal));

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await PollAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception) { /* Store contention/startup must not abandon durable waits. */ }
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }
}
