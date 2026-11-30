using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCode.Hosting.Goals;
using SwarmCore.Abstractions.Computer;
using SwarmCore.Agent.Continual;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Native;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Routing;
using SwarmCore.Missions;

namespace SwarmCode.Hosting.Tests;

/// <summary>
/// A goal that drove this host's own browser and desktop tools through the selected native lane ended with six
/// failed calls: a layout guard that refused a batch's second action after its first completed (the pre-dispatch
/// guard, which returns no observation), a refused desktop batch, a tab listing that could not reach Chrome, an open
/// whose browser target closed, a single click whose fresh capture failed, and an uncertain desktop batch of
/// scrolling and Escape. Each is settled from the host's own envelope during read-only reconciliation and the goal
/// continues; a committing action with an uncertain outcome still holds. The post-action guard that returns a fresh
/// observation (and an image part) is not modeled: both readers decline it and it stays held.
/// </summary>
public sealed class OwnHostComputerActionGoalRecoveryTests : TempDirTest
{
    private sealed class Runner : ICodingTurnOrchestrator
    {
        public IReadOnlyList<CodingLane> Lanes => [];
        public CodingLane ResolveLane(string? name) => new("synthetic", "Synthetic", "synthetic");
        public List<CodingTurnRequest> Requests { get; } = [];
        public async IAsyncEnumerable<TurnEvent> RunAsync(CodingTurnRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Add(request);
            await Task.Yield();
            yield return new ToolCallStarted(request.ConversationId, "fresh-read", "fs.read_file", new JsonObject())
                { SideEffect = SwarmCore.Agent.Catalog.ToolSideEffect.ReadOnly };
            yield return new ToolCallCompleted(request.ConversationId, "fresh-read", "fs.read_file", "Current state read.", false, TimeSpan.Zero)
                { SideEffect = SwarmCore.Agent.Catalog.ToolSideEffect.ReadOnly };
            yield return new TurnCompleted(request.ConversationId, "The remaining work is finished and verified.", TimeSpan.Zero);
        }
    }

    private sealed class Acceptance : IContinualObjectiveAcceptanceService
    {
        public Task<ContinualAcceptanceVerdict> EvaluateAsync(ContinualAcceptanceRequest request, CancellationToken ct = default)
            => Task.FromResult(new ContinualAcceptanceVerdict(ContinualAcceptanceOutcome.Delivered, "Synthetic requested outcome verified."));
    }

    private static string ActEnvelope(int completed, bool uncertain, string error, string mode)
        => JsonSerializer.Serialize(new ComputerActionResult(false, completed, null, error) { Mode = mode, BeforeObservationId = "o1", OutcomeUncertain = uncertain },
            ToolUseAgentEngine.CreateToolJsonOptions());

    private static string Relayed(string text) => new JsonObject
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), ["structuredContent"] = null, ["_meta"] = null,
    }.ToJsonString();

    private static JsonObject Action(string type, params string[] keys)
    {
        var action = new JsonObject { ["type"] = type };
        if (type is "click" or "scroll") { action["x"] = 200; action["y"] = 150; }
        if (type == "scroll") action["scrollY"] = 400;
        if (type == "keypress") action["keys"] = new JsonArray(keys.Select(k => (JsonNode?)k).ToArray());
        if (type == "type") action["text"] = "typed text";
        return action;
    }

    private static string Input(string server, string toolId, JsonObject arguments) => new JsonObject
    {
        ["server"] = server, ["tool"] = HostToolBridgeCatalog.McpName(toolId), ["arguments"] = arguments,
    }.ToJsonString();

    private static JsonObject Batch(params JsonObject[] actions) => new()
    {
        ["sessionId"] = "s1", ["surfaceId"] = "w1", ["observationId"] = "o1", ["actions"] = new JsonArray(actions.Cast<JsonNode?>().ToArray()),
    };

    private static readonly IReadOnlyDictionary<string, ContinualReceiptResolutionOutcome> Expected = new Dictionary<string, ContinualReceiptResolutionOutcome>
    {
        ["act-guard"] = ContinualReceiptResolutionOutcome.KnownOutcome,
        ["act-refused"] = ContinualReceiptResolutionOutcome.KnownNoEffect,
        ["tabs-failed"] = ContinualReceiptResolutionOutcome.KnownNoEffect,
        ["open-closed"] = ContinualReceiptResolutionOutcome.KnownOutcome,
        ["act-capture"] = ContinualReceiptResolutionOutcome.KnownOutcome,
        ["act-uncertain-view"] = ContinualReceiptResolutionOutcome.KnownOutcome,
    };

    /// <summary>The six shapes; the sixth varies between a settled uncertain view batch and holds the host cannot vouch for.</summary>
    private static ContinualToolReceipt[] Failed(Guid goalId, DateTimeOffset now, string sixth = "known")
    {
        ContinualToolReceipt Make(int sequence, string id, string input, string result, ContinualSideEffectClass effect)
            => new(goalId, 1, sequence, id, CodexNativeLaneRunner.McpToolName, ContinualToolReceiptState.Completed, effect, input, result, true,
                now.AddSeconds(sequence - 10), now.AddSeconds(sequence - 9)) { WasDispatched = true };
        var sixthReceipt = sixth switch
        {
            "known" => Make(6, "act-uncertain-view", Input("swarmcode", "computer.act", Batch(Action("scroll"), Action("keypress", "ESCAPE"))),
                Relayed(ActEnvelope(1, true, "Mac app control failed; observe the window before retrying.", "desktop")), ContinualSideEffectClass.Exec),
            "committing-uncertain" => Make(6, "act-uncertain-click", Input("swarmcode", "computer.act", Batch(Action("click"))),
                Relayed(ActEnvelope(0, true, "Mac app control failed; observe the window before retrying.", "desktop")), ContinualSideEffectClass.Exec),
            "multi-action-capture" => Make(6, "act-capture-two", Input("swarmcode", "browser.act", Batch(Action("click"), Action("type"))),
                Relayed(OwnHostComputerActionInspector.LayoutChangedDuringCapture), ContinualSideEffectClass.ExternalSend),
            "foreign-server" => Make(6, "act-foreign", Input("other", "browser.act", Batch(Action("click"))),
                Relayed(ActEnvelope(1, false, "layout-changed-reobserve", "browser")), ContinualSideEffectClass.ExternalSend),
            _ => throw new ArgumentOutOfRangeException(nameof(sixth)),
        };
        return
        [
            Make(1, "act-guard", Input("swarmcode", "browser.act", Batch(Action("click"), Action("type"))),
                Relayed(ActEnvelope(1, false, "layout-changed-reobserve", "browser")), ContinualSideEffectClass.ExternalSend),
            Make(2, "act-refused", Input("swarmcode", "computer.act", Batch(Action("click"))),
                Relayed(ActEnvelope(0, false, "window-focus-or-bounds-changed; observe again", "desktop")), ContinualSideEffectClass.Exec),
            Make(3, "tabs-failed", Input("swarmcode", "browser.tabs", new JsonObject()),
                Relayed("IOException: Could not connect to your Chrome. Keep Chrome open, enable remote debugging at http://127.0.0.1:9222."), ContinualSideEffectClass.WritesLocal),
            Make(4, "open-closed", Input("swarmcode", "browser.open", new JsonObject { ["url"] = "https://example.invalid/report" }),
                Relayed("TargetClosedException: Target page, context or browser has been closed"), ContinualSideEffectClass.ExternalSend),
            Make(5, "act-capture", Input("swarmcode", "browser.act", Batch(Action("click"))),
                Relayed(OwnHostComputerActionInspector.LayoutChangedDuringCapture), ContinualSideEffectClass.ExternalSend),
            sixthReceipt,
        ];
    }

    private async Task<(FileCodingGoalStore Store, CodingTurnRequest Request, ContinualObjectiveSnapshot Goal, ContinualToolReceipt[] Targets)> Seed(
        bool parkedUncertain, string sixth = "known")
    {
        var store = new FileCodingGoalStore(Paths);
        var request = SwarmCodeTurnPolicy.Apply(new CodingTurnRequest
        { ConversationId = "browser-goal", UserMessage = "Keep making verified progress toward the goal." },
            CodingPermissionPolicy.AutoNoRules, "synthetic-local-user");
        var goal = await new CodingGoalOrchestrator(new Runner(), store, new Acceptance()).StartAsync(request);
        var now = DateTimeOffset.UtcNow;
        var lease = (await store.TryClaimAsync(goal.Id, goal.Version, "browser-worker", now, now.AddMinutes(1)))!;
        var targets = Failed(goal.Id, now, sixth);
        foreach (var target in targets) Assert.True(await store.UpsertReceiptAsync(goal.Id, lease.Token, target));
        foreach (var target in targets) Assert.True(MissionTransitions.NeedsInspection(target));
        if (parkedUncertain)
        {
            Assert.True(await store.ApplyTransitionAsync(goal.Id, lease.Token, new(ContinualObjectiveStatus.Uncertain,
                now, now, null, "Retained artifact", "Prior operations still have unverified outcomes.", null, null, 0)));
            goal = (await store.GetAsync(goal.Id))!;
            Assert.True(await store.ControlAsync(goal.Id, goal.Version, CodingGoalControl.Resume, DateTimeOffset.UtcNow));
        }
        else
            Assert.True(await store.ApplyTransitionAsync(goal.Id, lease.Token, new(ContinualObjectiveStatus.RetryScheduled,
                now, now, now, "Retained artifact", "Attempt ended after failed computer-use calls.", null, null, 0)));
        return (store, request, (await store.GetAsync(goal.Id))!, targets);
    }

    /// <summary>Both host inspectors, as the host registers them: the shell inspector declines every computer receipt and the chain continues.</summary>
    private static CodingGoalOrchestrator Goals(Runner runner, FileCodingGoalStore store)
        => new(runner, store, new Acceptance(), outcomeInspectors: [new OwnHostProcessCompletionInspector(), new OwnHostComputerActionInspector()]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_own_host_computer_calls_are_settled_by_the_host_and_the_goal_continues_without_a_recovery_turn(bool parkedUncertain)
    {
        var h = await Seed(parkedUncertain);
        var runner = new Runner();
        var events = new List<TurnEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var item in Goals(runner, h.Store).RunAsync(h.Request, h.Goal.Id, timeout.Token)) events.Add(item);

        var saved = (await new FileCodingGoalStore(Paths).GetAsync(h.Goal.Id))!;
        Assert.Equal(ContinualObjectiveStatus.Completed, saved.Status);
        Assert.Null(saved.LeaseToken);
        // The continuation was an ordinary attempt: no model-driven recovery turn, no native-lane refusal, no hold.
        var continuation = Assert.Single(runner.Requests);
        Assert.False(continuation.PlanMode); Assert.False(continuation.ReviewOnly); Assert.False(continuation.ReadOnlyInspection);
        Assert.DoesNotContain("requiring host inspection", continuation.UserMessage);
        Assert.Contains("Host-verified prior outcomes", continuation.UserMessage);
        Assert.Contains("never replay these operations", continuation.UserMessage);
        if (!parkedUncertain)
            Assert.DoesNotContain(events.OfType<CodingGoalChanged>(), changed => changed.Goal.Status == ContinualObjectiveStatus.Uncertain);
        Assert.Contains(events.OfType<CodingGoalRecoveryProgress>(), progress => progress.Total == 6 && progress.Resolved == 6);

        foreach (var target in h.Targets)
        {
            var original = saved.Receipts.Single(r => r.Attempt == target.Attempt && r.ToolCallId == target.ToolCallId);
            // Original facts are untouched: the proof is additive and bound to the stored bytes.
            Assert.Equal(JsonSerializer.Serialize(target), JsonSerializer.Serialize(original with { HostResolution = null }));
            Assert.True(ContinualReceiptResolutionPolicy.IsResolved(original, saved.Receipts));
            Assert.Equal(Expected[target.ToolCallId], original.HostResolution!.Outcome);
            Assert.Equal(OwnHostComputerActionInspector.InspectorIdentity, original.HostResolution.VerifierIdentity);
            Assert.Contains("SHA-256", original.HostResolution.Evidence);
            // Evidence carries host facts, never the typed text, the URL or the exception message.
            Assert.DoesNotContain("typed text", original.HostResolution.Evidence);
            Assert.DoesNotContain("example.invalid", original.HostResolution.Evidence);
            Assert.DoesNotContain("Chrome", original.HostResolution.Evidence);
        }
        Assert.Contains("(click)", saved.Receipts.Single(r => r.ToolCallId == "act-guard").HostResolution!.Evidence);
        Assert.Contains("completed actions 0 of 1", saved.Receipts.Single(r => r.ToolCallId == "act-refused").HostResolution!.Evidence);
        Assert.Contains("sends no input", saved.Receipts.Single(r => r.ToolCallId == "tabs-failed").HostResolution!.Evidence);
        Assert.Contains("at most one top-level navigation request", saved.Receipts.Single(r => r.ToolCallId == "open-closed").HostResolution!.Evidence);
        Assert.Contains("single action (click)", saved.Receipts.Single(r => r.ToolCallId == "act-capture").HostResolution!.Evidence);
        Assert.Contains("non-committing", saved.Receipts.Single(r => r.ToolCallId == "act-uncertain-view").HostResolution!.Evidence);
        Assert.Equal(6, saved.Receipts.Count(r => r.ToolName == "host.goal-outcome-inspection" && r.SideEffect == ContinualSideEffectClass.ReadOnly && !r.IsError));
        Assert.DoesNotContain(saved.Receipts, r => ContinualReceiptResolutionPolicy.NeedsInspection(r, saved.Receipts));
    }

    [Theory]
    [InlineData("committing-uncertain")]
    [InlineData("multi-action-capture")]
    [InlineData("foreign-server")]
    public async Task Outcomes_the_host_cannot_vouch_for_keep_the_hold_and_recovery_stays_off_native_lanes(string sixth)
    {
        var h = await Seed(parkedUncertain: false, sixth);
        var runner = new Runner();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var _ in Goals(runner, h.Store).RunAsync(h.Request, h.Goal.Id, timeout.Token)) { }

        var saved = (await new FileCodingGoalStore(Paths).GetAsync(h.Goal.Id))!;
        Assert.Equal(ContinualObjectiveStatus.Uncertain, saved.Status);
        Assert.Null(saved.LeaseToken);
        foreach (var target in h.Targets.Take(5))
            Assert.True(ContinualReceiptResolutionPolicy.IsResolved(saved.Receipts.Single(r => r.ToolCallId == target.ToolCallId), saved.Receipts));
        var held = saved.Receipts.Single(r => r.ToolCallId == h.Targets[5].ToolCallId);
        Assert.Null(held.HostResolution);
        Assert.True(ContinualReceiptResolutionPolicy.NeedsInspection(held, saved.Receipts));
        Assert.Equal(JsonSerializer.Serialize(h.Targets[5]), JsonSerializer.Serialize(held));
        // The model-driven read-only recovery turn keeps the selected route and never admits a native lane.
        var recovery = Assert.Single(runner.Requests);
        Assert.True(recovery.PlanMode); Assert.True(recovery.ReviewOnly);
        Assert.False(recovery.AllowNativeLanes); Assert.True(recovery.RequireSelectedRoute); Assert.False(recovery.ReadOnlyInspection);
        Assert.Contains(h.Targets[5].ToolCallId, recovery.UserMessage);
        Assert.DoesNotContain(h.Targets[0].ToolCallId + ";", recovery.UserMessage);
    }
}
