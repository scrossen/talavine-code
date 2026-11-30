using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Abstractions.Computer;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Continual;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Native;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Tests;

/// <summary>
/// A goal that drives this host's own computer-use and browser tools parks in Uncertain whenever one of
/// those calls fails: the bridge marks the surface's failure envelope or exception text as an error, the
/// tools never claim <c>LocalProcessCompleted</c>, and nothing settled them. The host inspector settles exactly
/// the shapes the host's own surfaces produce and declines everything else.
/// </summary>
public sealed class OwnHostComputerActionInspectorTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 1, 12, 0, TimeSpan.Zero);
    private const string Server = "swarmcode";

    // Action shapes as a model writes them (camelCase; the bridge deserializes call arguments case-insensitively).
    internal static JsonObject Click(double x = 120, double y = 80) => new() { ["type"] = "click", ["x"] = x, ["y"] = y };
    internal static JsonObject DoubleClick() => new() { ["type"] = "double_click", ["x"] = 120, ["y"] = 80 };
    internal static JsonObject TypeText(string text = "hello there") => new() { ["type"] = "type", ["text"] = text };
    internal static JsonObject Scroll() => new() { ["type"] = "scroll", ["x"] = 400, ["y"] = 300, ["scrollY"] = 600 };
    internal static JsonObject Move() => new() { ["type"] = "move", ["x"] = 10, ["y"] = 10 };
    internal static JsonObject Wait() => new() { ["type"] = "wait", ["waitMilliseconds"] = 250 };
    internal static JsonObject Screenshot() => new() { ["type"] = "screenshot" };
    internal static JsonObject Drag() => new() { ["type"] = "drag", ["path"] = new JsonArray(new JsonObject { ["x"] = 1, ["y"] = 1 }, new JsonObject { ["x"] = 5, ["y"] = 5 }) };
    internal static JsonObject Keys(params string[] keys) => new() { ["type"] = "keypress", ["keys"] = new JsonArray(keys.Select(k => (JsonNode?)k).ToArray()) };

    /// <summary>The <see cref="ComputerActionBatch"/> arguments of an act call, as the bridge receives them.</summary>
    internal static string Batch(params JsonObject[] actions) => new JsonObject
    {
        ["sessionId"] = "s1", ["surfaceId"] = "w1", ["observationId"] = "o1",
        ["actions"] = new JsonArray(actions.Select(a => (JsonNode?)a.DeepClone()).ToArray()),
    }.ToJsonString();

    /// <summary>The codex relay's call shape for one of this host's bridged tools.</summary>
    internal static string RelayInput(string toolId, string argumentsJson, string server = Server)
        => new JsonObject { ["server"] = server, ["tool"] = HostToolBridgeCatalog.McpName(toolId), ["arguments"] = JsonNode.Parse(argumentsJson) }.ToJsonString();

    /// <summary>The surface's failure envelope exactly as the bridge serializes the tool's own result object.</summary>
    internal static string ActEnvelope(int completed, bool uncertain, string error = "layout-changed-reobserve", string mode = "browser", string? before = "o1",
        ComputerActionProgress? partial = null)
        => JsonSerializer.Serialize(new ComputerActionResult(false, completed, null, error) { Mode = mode, BeforeObservationId = before, OutcomeUncertain = uncertain, PartialAction = partial },
            ToolUseAgentEngine.CreateToolJsonOptions());

    internal static string Relayed(string text, JsonNode? isError = null) => OwnHostProcessCompletionInspectorTests.Relayed(text, isError);

    internal static ContinualToolReceipt Receipt(string toolName, string? inputJson, string result, ContinualSideEffectClass effect,
        bool isError = true, ContinualToolReceiptState state = ContinualToolReceiptState.Completed, bool wasDispatched = true)
        => new(Guid.NewGuid(), 54, 9001, "call-" + Guid.NewGuid().ToString("N"), toolName, state, effect, inputJson, result, isError,
            Now.AddSeconds(-1), state == ContinualToolReceiptState.Completed ? Now : null) { WasDispatched = wasDispatched };

    /// <summary>A call relayed by the selected native lane: the live shape that parked goals.</summary>
    internal static ContinualToolReceipt Relay(string toolId, ContinualSideEffectClass effect, string argumentsJson, string text,
        bool isError = true, string server = Server)
        => Receipt(CodexNativeLaneRunner.McpToolName, RelayInput(toolId, argumentsJson, server), Relayed(text), effect, isError);

    private static CodingGoalOutcomeInspection? Inspect(ContinualToolReceipt receipt, ICapabilityCatalog? catalog = null)
        => new OwnHostComputerActionInspector(catalog).Inspect(receipt);

    [Theory]
    [InlineData("computer.windows", ContinualSideEffectClass.ReadOnly, "{}", "InvalidOperationException: Computer access is disabled in Settings.")]
    [InlineData("computer.observe", ContinualSideEffectClass.WritesLocal, """{"windowId":"w1"}""", "ComputerOperationException: Window changed during capture; observe again.")]
    [InlineData("browser.tabs", ContinualSideEffectClass.WritesLocal, "{}", "IOException: Could not connect to your Chrome. Keep Chrome open, enable remote debugging at http://127.0.0.1:9222.")]
    [InlineData("browser.observe", ContinualSideEffectClass.ReadOnly, """{"tabId":"t1"}""", "TargetClosedException: Target page, context or browser has been closed")]
    public void Rule1_failed_observation_and_listing_tools_are_known_no_effect(string toolId, ContinualSideEffectClass effect, string arguments, string text)
    {
        var receipt = Relay(toolId, effect, arguments, text);
        // Only the local-write surfaces ever hold a goal; a read-only failure is settled the same way if it is ever asked.
        Assert.Equal(effect != ContinualSideEffectClass.ReadOnly, MissionTransitions.NeedsInspection(receipt));
        var outcome = Inspect(receipt);
        Assert.NotNull(outcome);
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownNoEffect, outcome.Outcome);
        Assert.Contains(toolId, outcome.Evidence);
        Assert.Contains("sends no input", outcome.Evidence);
        Assert.Contains("SHA-256", outcome.Evidence);
        // Host facts only: the exception text, the tab id and the window id never appear.
        Assert.DoesNotContain("Chrome", outcome.Evidence);
        Assert.DoesNotContain("w1", outcome.Evidence);
        Assert.DoesNotContain("t1", outcome.Evidence);
    }

    [Theory]
    [InlineData("mcp__swarmcode__browser_tabs", "browser.tabs")]
    [InlineData("browser.tabs", "browser.tabs")]
    [InlineData("mcp__swarmcode__computer_observe", "computer.observe")]
    [InlineData("computer.observe", "computer.observe")]
    public void Claude_bridge_and_in_process_transports_store_the_bare_failure_text(string toolName, string toolId)
    {
        var receipt = Receipt(toolName, """{"windowId":"w1"}""", "IOException: Could not connect to your Chrome.", ContinualSideEffectClass.WritesLocal);
        var outcome = Inspect(receipt);
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownNoEffect, outcome?.Outcome);
        Assert.Contains(toolId, outcome!.Evidence);
        // Rule 1 reads no text, so the same failure recorded under a foreign bridge or without an input is still never settled.
        Assert.Null(Inspect(Receipt("mcp__other__" + HostToolBridgeCatalog.McpName(toolId), "{\"windowId\":\"w1\"}", "IOException: x", ContinualSideEffectClass.WritesLocal)));
        Assert.Null(Inspect(Receipt(toolName, null, "IOException: x", ContinualSideEffectClass.WritesLocal)));
        // The relay never accepts a bare act envelope as its own projection.
        Assert.Null(Inspect(Receipt(CodexNativeLaneRunner.McpToolName, RelayInput("browser.act", Batch(Click())), ActEnvelope(1, false), ContinualSideEffectClass.ExternalSend)));
    }

    [Theory]
    [InlineData("computer.act", ContinualSideEffectClass.Exec, "desktop", "window-focus-or-bounds-changed; observe again")]
    [InlineData("browser.act", ContinualSideEffectClass.ExternalSend, "browser", "Unknown browser session; observe an existing tab first.")]
    [InlineData("browser.act", ContinualSideEffectClass.ExternalSend, "browser", "browser-action-timeout")]
    public void Rule2_zero_completed_actions_without_an_in_flight_action_is_known_no_effect(string toolId, ContinualSideEffectClass effect, string mode, string error)
    {
        // Committing actions in the batch change nothing: the host never dispatched the first one.
        var receipt = Relay(toolId, effect, Batch(Click(), TypeText()), ActEnvelope(0, false, error, mode));
        Assert.True(MissionTransitions.NeedsInspection(receipt));
        var outcome = Inspect(receipt);
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownNoEffect, outcome?.Outcome);
        Assert.Contains($"mode {mode}", outcome!.Evidence);
        Assert.Contains("completed actions 0 of 2", outcome.Evidence);
        Assert.Contains("outcome uncertain: false", outcome.Evidence);
        Assert.Contains("before dispatching any action's input", outcome.Evidence);
        Assert.DoesNotContain(error, outcome.Evidence);
        Assert.DoesNotContain("hello there", outcome.Evidence);
    }

    [Fact]
    public void Rule2_needs_no_recorded_batch_to_settle_a_refusal_before_input()
    {
        var outcome = Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, """{"sessionId":"s1"}""", ActEnvelope(0, false, "stale-or-missing-observation")));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownNoEffect, outcome?.Outcome);
        Assert.Contains("completed actions 0 of an unrecorded number of", outcome!.Evidence);
    }

    [Fact]
    public void Rule2_and_3_the_Mac_sessions_truthful_refusal_and_between_action_envelopes_settle()
    {
        // The live parked shape: a single click the Mac driver refused before posting any event. MacComputerSession reports
        // that with OutcomeUncertain false because the driver's ComputerInputRefusedException clears the in-flight flag.
        const string refusal = "Another window covers the input location; observe again.";
        var truthful = Relay("computer.act", ContinualSideEffectClass.Exec, Batch(Click()), ActEnvelope(0, false, refusal, "desktop", before: "obs-1"));
        Assert.True(MissionTransitions.NeedsInspection(truthful));
        var outcome = Inspect(truthful);
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownNoEffect, outcome?.Outcome);
        Assert.Contains("mode desktop", outcome!.Evidence);
        Assert.Contains("completed actions 0 of 1", outcome.Evidence);
        Assert.DoesNotContain(refusal, outcome.Evidence);
        Assert.DoesNotContain("obs-1", outcome.Evidence);
        // The same envelope as the session wrote it before the fix (flag set for every input action, never cleared) stays
        // held: a click may be in flight and rule 4 settles only non-committing batches (see CommittingBatches).
        Assert.Null(Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, Batch(Click()), ActEnvelope(0, true, refusal, "desktop", before: "obs-1"))));
        // A Mac guard that fails between actions reports the completed input with the flag clear, so rule 3 settles it.
        var between = Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, Batch(TypeText(), TypeText()),
            ActEnvelope(1, false, "window-focus-or-bounds-changed; observe again", "desktop")));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, between?.Outcome);
        Assert.Contains("completed actions 1 of 2", between!.Evidence);
        Assert.Contains("(type)", between.Evidence);
        Assert.DoesNotContain("hello there", between.Evidence);
    }

    [Fact]
    public void Rule2a_the_Mac_sessions_exact_partial_progress_is_a_known_outcome()
    {
        // The live parked shape: a 121-character type interrupted by the driver's per-rune guard after 57 characters. The driver
        // throws ComputerInputInterruptedException with its exact accounting; the session stores it as PartialAction with the
        // uncertainty flag clear, so the goal no longer needs a human to say what was typed.
        const string guard = "Window focus or bounds changed; observe again.";
        var typed = new string('x', 121);
        var receipt = Relay("computer.act", ContinualSideEffectClass.Exec, Batch(TypeText(typed)),
            ActEnvelope(0, false, guard, "desktop", before: "obs-1", partial: new("type", 57, 121, "characters")));
        Assert.True(MissionTransitions.NeedsInspection(receipt));
        var outcome = Inspect(receipt);
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, outcome?.Outcome);
        Assert.Contains("mode desktop", outcome!.Evidence);
        Assert.Contains("completed actions 0 of 1", outcome.Evidence);
        Assert.Contains("outcome uncertain: false", outcome.Evidence);
        Assert.Contains("No earlier action in the batch had run", outcome.Evidence);
        Assert.Contains("(type, index 0 in the recorded batch)", outcome.Evidence);
        Assert.Contains("exactly 57 of 121 characters", outcome.Evidence);
        // The exact bound: the snapshot precedes the releases the driver's finally blocks post for input still held.
        Assert.Contains("no post was in flight; afterwards the host only released the mouse button or keys that input still held "
            + "(a drag's button at the last point it reached, a keypress's pressed keys in reverse order) and posted nothing else", outcome.Evidence);
        Assert.Contains("beyond those inputs and releases", outcome.Evidence);
        Assert.DoesNotContain("nothing further was posted", outcome.Evidence);
        Assert.Contains("the remaining 0 action(s) were never dispatched", outcome.Evidence);
        Assert.Contains("SHA-256", outcome.Evidence);
        // Host facts only: no typed text, no guard message, no observation id, and never a no-effect claim.
        Assert.DoesNotContain(typed, outcome.Evidence);
        Assert.DoesNotContain(guard, outcome.Evidence);
        Assert.DoesNotContain("obs-1", outcome.Evidence);
        Assert.DoesNotContain("no effect", outcome.Evidence, StringComparison.OrdinalIgnoreCase);

        // After a completed action: the type ran, the click's pointer move was posted, and the hit guard before its press failed.
        var later = Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, Batch(TypeText(), Click(), Keys("RETURN")),
            ActEnvelope(1, false, "Another window covers the input location; observe again.", "desktop", partial: new("click", 1, 3, "events"))));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, later?.Outcome);
        Assert.Contains("completed actions 1 of 3", later!.Evidence);
        Assert.Contains("The host awaited each completed action (type)", later.Evidence);
        Assert.Contains("(click, index 1 in the recorded batch)", later.Evidence);
        Assert.Contains("exactly 1 of 3 events", later.Evidence);
        Assert.Contains("the remaining 1 action(s) were never dispatched", later.Evidence);
        Assert.DoesNotContain("hello there", later.Evidence);
        // The same shapes through the Claude bridge and in-process transports.
        foreach (var toolName in new[] { "mcp__swarmcode__computer_act", "computer.act" })
        {
            var direct = Inspect(Receipt(toolName, Batch(Keys("CMD", "A"), TypeText()),
                ActEnvelope(1, false, guard, "desktop", partial: new("type", 4, 11, "characters")), ContinualSideEffectClass.Exec));
            Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, direct?.Outcome);
            Assert.Contains("exactly 4 of 11 characters", direct!.Evidence);
        }
    }

    public static TheoryData<string, JsonObject, ComputerActionProgress> PartialActionsMatchingTheDriversAccounting => new()
    {
        // The totals and units MacInputProgress.Begin announces for each input-sending action type (see MacInputProgressTests).
        { "type-runes", TypeText("a😀b"), new("type", 1, 3, "characters") },
        { "keypress", Keys("CMD", "A"), new("keypress", 1, 2, "keys") },
        { "click", Click(), new("click", 1, 3, "events") },
        { "double-click", DoubleClick(), new("double_click", 3, 5, "events") },
        { "drag-three-points", new JsonObject { ["type"] = "drag", ["path"] = new JsonArray(new JsonObject { ["x"] = 0, ["y"] = 0 }, new JsonObject { ["x"] = 5, ["y"] = 5 }, new JsonObject { ["x"] = 9, ["y"] = 9 }) }, new("drag", 3, 5, "events") },
        { "scroll", Scroll(), new("scroll", 1, 2, "events") },
        { "move", Move(), new("move", 0, 1, "events") },
    };

    [Theory]
    [MemberData(nameof(PartialActionsMatchingTheDriversAccounting))]
    public void Rule2a_accepts_exactly_the_totals_and_units_the_Mac_driver_announces(string scenario, JsonObject action, ComputerActionProgress partial)
    {
        Assert.NotNull(scenario);
        var outcome = Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, Batch(Wait(), action), ActEnvelope(1, false, "x", "desktop", partial: partial)));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, outcome?.Outcome);
        Assert.Contains($"exactly {partial.Posted} of {partial.Total} {partial.Unit}", outcome!.Evidence);
        Assert.Contains($"({partial.Type}, index 1 in the recorded batch)", outcome.Evidence);
    }

    [Fact]
    public void Rule2a_applies_only_to_computer_act_in_desktop_mode()
    {
        // Only the Mac desktop session asserts exact partial progress; the browser surface and Windows never set PartialAction.
        var partial = new ComputerActionProgress("type", 4, 11, "characters");
        Assert.Null(Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(TypeText()), ActEnvelope(0, false, "x", "browser", partial: partial))));
        Assert.Null(Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(TypeText()), ActEnvelope(0, false, "x", "desktop", partial: partial))));
        Assert.Null(Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, Batch(TypeText()), ActEnvelope(0, false, "x", "browser", partial: partial))));
        Assert.Null(Inspect(Receipt("mcp__swarmcode__browser_act", Batch(TypeText()), ActEnvelope(0, false, "x", "browser", partial: partial), ContinualSideEffectClass.ExternalSend)));
        Assert.Null(Inspect(Receipt("browser.act", Batch(TypeText()), ActEnvelope(0, false, "x", "desktop", partial: partial), ContinualSideEffectClass.ExternalSend)));
        // The same envelope without PartialAction still settles for the browser under rule 2.
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownNoEffect,
            Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(TypeText()), ActEnvelope(0, false, "x", "browser")))?.Outcome);
    }

    public static TheoryData<string, string, string> PartialActionsDeclined => new()
    {
        // The action at index CompletedActions must exist in a readable batch and have the asserted type.
        { "type-mismatch", Batch(Click()), ActEnvelope(0, false, "x", "desktop", partial: new("type", 57, 121, "characters")) },
        { "index-past-batch", Batch(Click()), ActEnvelope(1, false, "x", "desktop", partial: new("click", 1, 3, "events")) },
        { "completed-exceeds-batch", Batch(Click()), ActEnvelope(2, false, "x", "desktop", partial: new("click", 1, 3, "events")) },
        { "no-batch", """{"sessionId":"s1"}""", ActEnvelope(0, false, "x", "desktop", partial: new("type", 57, 121, "characters")) },
        { "empty-batch", Batch(), ActEnvelope(0, false, "x", "desktop", partial: new("type", 57, 121, "characters")) },
        { "unknown-type-at-index", Batch(new JsonObject { ["type"] = "bogus" }), ActEnvelope(0, false, "x", "desktop", partial: new("bogus", 1, 3, "events")) },
        { "unreadable-completed-action", Batch(new JsonObject { ["type"] = "bogus" }, TypeText()), ActEnvelope(1, false, "x", "desktop", partial: new("type", 2, 11, "characters")) },
        { "ambiguous-batch", Batch(new JsonObject { ["type"] = "type", ["Type"] = "click", ["text"] = "hello" }), ActEnvelope(0, false, "x", "desktop", partial: new("type", 2, 5, "characters")) },
        // The unit must be the type's and the total the recorded action's size, as the driver's accounting announces them.
        { "unit-mismatch-type", Batch(TypeText()), ActEnvelope(0, false, "x", "desktop", partial: new("type", 4, 11, "events")) },
        { "unit-mismatch-keypress", Batch(Keys("CMD", "A")), ActEnvelope(0, false, "x", "desktop", partial: new("keypress", 1, 2, "characters")) },
        { "unit-mismatch-click", Batch(Click()), ActEnvelope(0, false, "x", "desktop", partial: new("click", 1, 3, "keys")) },
        { "unit-empty", Batch(Click()), ActEnvelope(0, false, "x", "desktop", partial: new("click", 1, 3, "")) },
        { "total-mismatch-type", Batch(TypeText()), ActEnvelope(0, false, "x", "desktop", partial: new("type", 4, 12, "characters")) },
        { "total-mismatch-type-utf16", Batch(TypeText("a😀b")), ActEnvelope(0, false, "x", "desktop", partial: new("type", 1, 4, "characters")) },
        { "total-mismatch-keypress", Batch(Keys("CMD", "A")), ActEnvelope(0, false, "x", "desktop", partial: new("keypress", 1, 3, "keys")) },
        { "total-mismatch-click", Batch(Click()), ActEnvelope(0, false, "x", "desktop", partial: new("click", 1, 4, "events")) },
        { "total-mismatch-double-click", Batch(DoubleClick()), ActEnvelope(0, false, "x", "desktop", partial: new("double_click", 1, 4, "events")) },
        { "total-mismatch-drag", Batch(Drag()), ActEnvelope(0, false, "x", "desktop", partial: new("drag", 3, 5, "events")) },
        { "total-mismatch-scroll", Batch(Scroll()), ActEnvelope(0, false, "x", "desktop", partial: new("scroll", 1, 3, "events")) },
        { "total-mismatch-move", Batch(Move()), ActEnvelope(0, false, "x", "desktop", partial: new("move", 1, 2, "events")) },
        { "type-without-text", Batch(new JsonObject { ["type"] = "type" }), ActEnvelope(0, false, "x", "desktop", partial: new("type", 0, 0, "characters")) },
        { "type-non-string-text", Batch(new JsonObject { ["type"] = "type", ["text"] = 5 }), ActEnvelope(0, false, "x", "desktop", partial: new("type", 1, 1, "characters")) },
        { "keypress-without-keys", Batch(new JsonObject { ["type"] = "keypress" }), ActEnvelope(0, false, "x", "desktop", partial: new("keypress", 0, 0, "keys")) },
        { "drag-without-path", Batch(new JsonObject { ["type"] = "drag" }), ActEnvelope(0, false, "x", "desktop", partial: new("drag", 1, 2, "events")) },
        { "drag-non-array-path", Batch(new JsonObject { ["type"] = "drag", ["path"] = "0,0 5,5" }), ActEnvelope(0, false, "x", "desktop", partial: new("drag", 1, 4, "events")) },
        // wait and screenshot post nothing; the driver never reports partial progress for them.
        { "wait-partial", Batch(Wait()), ActEnvelope(0, false, "x", "desktop", partial: new("wait", 0, 0, "events")) },
        { "screenshot-partial", Batch(Screenshot()), ActEnvelope(0, false, "x", "desktop", partial: new("screenshot", 0, 0, "events")) },
        // Exact progress with the uncertainty flag set is not a shape the host produces, even for a non-committing batch.
        { "uncertain-with-partial", Batch(TypeText()), ActEnvelope(0, true, "x", "desktop", partial: new("type", 57, 121, "characters")) },
        { "uncertain-non-committing-with-partial", Batch(Scroll()), ActEnvelope(0, true, "x", "desktop", partial: new("scroll", 1, 2, "events")) },
        // Malformed PartialAction shapes are not the host's envelope at all.
        { "negative-posted", Batch(TypeText()), """{"Succeeded":false,"CompletedActions":0,"Error":"x","Mode":"desktop","OutcomeUncertain":false,"PartialAction":{"Type":"type","Posted":-1,"Total":11,"Unit":"characters"}}""" },
        { "negative-total", Batch(TypeText()), """{"Succeeded":false,"CompletedActions":0,"Error":"x","Mode":"desktop","OutcomeUncertain":false,"PartialAction":{"Type":"type","Posted":0,"Total":-1,"Unit":"characters"}}""" },
        { "posted-exceeds-total", Batch(TypeText()), """{"Succeeded":false,"CompletedActions":0,"Error":"x","Mode":"desktop","OutcomeUncertain":false,"PartialAction":{"Type":"type","Posted":12,"Total":11,"Unit":"characters"}}""" },
        { "extra-progress-member", Batch(TypeText()), """{"Succeeded":false,"CompletedActions":0,"Error":"x","Mode":"desktop","OutcomeUncertain":false,"PartialAction":{"Type":"type","Posted":5,"Total":11,"Unit":"characters","Replayed":false}}""" },
        { "missing-unit", Batch(TypeText()), """{"Succeeded":false,"CompletedActions":0,"Error":"x","Mode":"desktop","OutcomeUncertain":false,"PartialAction":{"Type":"type","Posted":5,"Total":11}}""" },
        { "string-posted", Batch(TypeText()), """{"Succeeded":false,"CompletedActions":0,"Error":"x","Mode":"desktop","OutcomeUncertain":false,"PartialAction":{"Type":"type","Posted":"5","Total":11,"Unit":"characters"}}""" },
        { "fractional-posted", Batch(TypeText()), """{"Succeeded":false,"CompletedActions":0,"Error":"x","Mode":"desktop","OutcomeUncertain":false,"PartialAction":{"Type":"type","Posted":5.5,"Total":11,"Unit":"characters"}}""" },
        { "null-partial", Batch(TypeText()), """{"Succeeded":false,"CompletedActions":0,"Error":"x","Mode":"desktop","OutcomeUncertain":false,"PartialAction":null}""" },
        { "string-partial", Batch(TypeText()), """{"Succeeded":false,"CompletedActions":0,"Error":"x","Mode":"desktop","OutcomeUncertain":false,"PartialAction":"5 of 11"}""" },
        { "camel-case-partial", Batch(TypeText()), """{"Succeeded":false,"CompletedActions":0,"Error":"x","Mode":"desktop","OutcomeUncertain":false,"PartialAction":{"type":"type","posted":5,"total":11,"unit":"characters"}}""" },
        { "partial-plus-unknown-member", Batch(TypeText()), """{"Succeeded":false,"CompletedActions":0,"Error":"x","Mode":"desktop","OutcomeUncertain":false,"PartialAction":{"Type":"type","Posted":5,"Total":11,"Unit":"characters"},"NoPhysicalAction":false}""" },
    };

    [Theory]
    [MemberData(nameof(PartialActionsDeclined))]
    public void Rule2a_declines_a_partial_action_it_cannot_bind_to_the_recorded_batch_or_that_is_malformed(string scenario, string arguments, string envelope)
    {
        Assert.NotNull(scenario);
        Assert.Null(Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, arguments, envelope)));
    }

    [Fact]
    public void Rule2a_never_applies_without_a_partial_action_so_rules_2_and_3_keep_their_envelopes()
    {
        // The same envelopes minus PartialAction settle exactly as before: zero completed is no effect, one completed is the outcome.
        var zero = Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, Batch(TypeText()), ActEnvelope(0, false, "x", "desktop")));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownNoEffect, zero?.Outcome);
        Assert.DoesNotContain("posted nothing else", zero!.Evidence);
        var one = Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, Batch(TypeText(), Click()), ActEnvelope(1, false, "x", "desktop")));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, one?.Outcome);
        Assert.Contains("the remaining 1 were never dispatched", one!.Evidence);
        Assert.DoesNotContain("posted nothing else", one.Evidence);
        Assert.DoesNotContain("in the recorded batch)", one.Evidence);
    }

    [Fact]
    public void Rule3_awaited_completed_actions_before_a_guard_or_capture_failure_are_a_known_outcome()
    {
        var guard = Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click(), TypeText()), ActEnvelope(1, false, "layout-changed-reobserve"));
        Assert.True(MissionTransitions.NeedsInspection(guard));
        var outcome = Inspect(guard);
        Assert.NotNull(outcome);
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, outcome.Outcome);
        Assert.Equal(OwnHostComputerActionInspector.InspectorIdentity, new OwnHostComputerActionInspector().Identity);
        Assert.Contains("completed actions 1 of 2", outcome.Evidence);
        Assert.Contains("outcome uncertain: false", outcome.Evidence);
        Assert.Contains("(click)", outcome.Evidence);
        Assert.Contains("the remaining 1 were never dispatched", outcome.Evidence);
        Assert.Contains("beyond their completion", outcome.Evidence);
        // The action that never ran is not named as having run; typed text never appears; no "no effect" claim is made.
        Assert.DoesNotContain("click, type", outcome.Evidence);
        Assert.DoesNotContain("hello there", outcome.Evidence);
        Assert.DoesNotContain("no effect", outcome.Evidence, StringComparison.OrdinalIgnoreCase);

        var capture = Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click(), TypeText()), ActEnvelope(2, false, "surface-closed")));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, capture?.Outcome);
        Assert.Contains("completed actions 2 of 2", capture!.Evidence);
        Assert.Contains("(click, type)", capture.Evidence);
        Assert.Contains("the remaining 0 were never dispatched", capture.Evidence);

        // A Mac desktop batch of only wait/screenshot never sets the in-flight flag, so its capture failure is settled the same way.
        var desktop = Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, Batch(Wait(), Screenshot()),
            ActEnvelope(2, false, "Window changed during capture; observe again.", "desktop")));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, desktop?.Outcome);
        Assert.Contains("mode desktop", desktop!.Evidence);
        Assert.Contains("(wait, screenshot)", desktop.Evidence);
    }

    public static TheoryData<string, JsonObject[]> NonCommittingBatches => new()
    {
        { "scroll", [Scroll()] },
        { "move-wait-screenshot", [Move(), Wait(), Screenshot()] },
        { "escape", [Keys("ESCAPE")] },
        { "esc-alias", [Keys("esc")] },
        { "shift-tab", [Keys("SHIFT", "TAB")] },
        { "modifier-alone", [Keys("CMD")] },
        { "arrows-and-paging", [Keys("ArrowDown"), Keys("UP"), Keys("PageDown"), Keys("PAGE_UP"), Keys("HOME"), Keys("END")] },
        { "ctrl-option-meta", [Keys("CONTROL", "ALT"), Keys("CTRL"), Keys("OPTION"), Keys("META"), Keys("COMMAND")] },
        { "shift-arrow-selection", [Keys("SHIFT", "ARROWDOWN"), Keys("shift", "End")] },
        { "modifiers-only-chord", [Keys("CTRL", "SHIFT"), Keys("CMD", "ALT")] },
        { "mixed-non-committing", [Scroll(), Keys("ESCAPE"), Wait(), Move(), Screenshot(), Keys("SHIFT", "TAB")] },
    };

    [Theory]
    [MemberData(nameof(NonCommittingBatches))]
    public void Rule4_an_uncertain_batch_of_only_non_committing_actions_is_a_known_outcome(string scenario, JsonObject[] actions)
    {
        Assert.NotNull(scenario);
        foreach (var (toolId, effect, mode) in new[] { ("computer.act", ContinualSideEffectClass.Exec, "desktop"), ("browser.act", ContinualSideEffectClass.ExternalSend, "browser") })
        {
            var receipt = Relay(toolId, effect, Batch(actions), ActEnvelope(Math.Min(1, actions.Length), true, "Mac app control failed; observe the window before retrying.", mode));
            Assert.True(MissionTransitions.NeedsInspection(receipt));
            var outcome = Inspect(receipt);
            Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, outcome?.Outcome);
            Assert.Contains("outcome uncertain: true", outcome!.Evidence);
            Assert.Contains("non-committing", outcome.Evidence);
            Assert.Contains("may have been in flight", outcome.Evidence);
            Assert.DoesNotContain("Mac app control failed", outcome.Evidence);
        }
    }

    public static TheoryData<string, JsonObject[]> CommittingBatches => new()
    {
        { "click", [Click()] },
        { "double-click", [DoubleClick()] },
        { "type", [TypeText()] },
        { "drag", [Drag()] },
        { "enter", [Keys("ENTER")] },
        { "return", [Keys("RETURN")] },
        { "space", [Keys("SPACE")] },
        { "backspace", [Keys("BACKSPACE")] },
        { "delete", [Keys("DELETE")] },
        { "cmd-a-chord", [Keys("CMD", "A")] },
        { "ctrl-s-chord", [Keys("CTRL", "S")] },
        { "cmd-left-is-back", [Keys("CMD", "LEFT")] },
        { "alt-left-is-back", [Keys("ALT", "ARROWLEFT")] },
        { "alt-home-is-home-page", [Keys("ALT", "HOME")] },
        { "meta-up", [Keys("META", "UP")] },
        { "ctrl-escape", [Keys("CTRL", "ESCAPE")] },
        { "ctrl-tab-switches-tabs", [Keys("CONTROL", "TAB")] },
        { "option-page-down", [Keys("OPTION", "PAGEDOWN")] },
        { "two-navigation-keys", [Keys("TAB", "TAB")] },
        { "shift-plus-command-modifier", [Keys("SHIFT", "CMD", "LEFT")] },
        { "win-key", [Keys("WIN")] },
        { "function-key", [Keys("F5")] },
        { "letter", [Keys("x")] },
        { "empty-keys", [Keys()] },
        { "mixed-with-click", [Scroll(), Click()] },
        { "mixed-with-type", [Keys("ESCAPE"), TypeText()] },
        { "unknown-type", [Scroll(), new JsonObject { ["type"] = "bogus" }] },
        { "missing-type", [Scroll(), new JsonObject { ["x"] = 1 }] },
        { "non-string-key", [new JsonObject { ["type"] = "keypress", ["keys"] = new JsonArray(27) }] },
        { "non-object-action", [Scroll(), null!] },
    };

    [Theory]
    [MemberData(nameof(CommittingBatches))]
    public void Rule4_an_uncertain_batch_with_any_committing_or_unreadable_action_stays_held(string scenario, JsonObject[] actions)
    {
        Assert.NotNull(scenario);
        var batch = new JsonObject
        {
            ["sessionId"] = "s1", ["surfaceId"] = "w1", ["observationId"] = "o1",
            ["actions"] = new JsonArray(actions.Select(a => (JsonNode?)a?.DeepClone()).ToArray()),
        }.ToJsonString();
        Assert.Null(Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, batch, ActEnvelope(0, true, "Mac app control failed", "desktop"))));
        Assert.Null(Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, batch, ActEnvelope(0, true, "browser-action-failed"))));
    }

    public static TheoryData<string, string> AmbiguousBatches => new()
    {
        { "actions-spelled-twice", new JsonObject { ["sessionId"] = "s1", ["surfaceId"] = "w1", ["observationId"] = "o1",
            ["actions"] = new JsonArray(Scroll()), ["Actions"] = new JsonArray(Click()) }.ToJsonString() },
        { "type-spelled-twice", Batch(new JsonObject { ["type"] = "scroll", ["Type"] = "click", ["x"] = 1, ["y"] = 1 }) },
        { "keys-spelled-twice", Batch(new JsonObject { ["type"] = "keypress", ["keys"] = new JsonArray("ESCAPE"), ["Keys"] = new JsonArray("ENTER") }) },
    };

    [Theory]
    [MemberData(nameof(AmbiguousBatches))]
    public void A_member_spelled_twice_in_different_cases_cannot_be_read_as_the_surface_read_it(string scenario, string arguments)
    {
        // The bridge deserializes case-insensitively with the last duplicate winning; the surface may have clicked where a
        // first-match reader sees a scroll. Every rule that reads the batch declines; the refusal-before-input rule needs no batch.
        Assert.NotNull(scenario);
        Assert.Null(Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, arguments, ActEnvelope(0, true, "x", "desktop"))));
        Assert.Null(Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, arguments, ActEnvelope(1, false))));
        Assert.Null(Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, arguments, OwnHostComputerActionInspector.LayoutChangedDuringCapture)));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownNoEffect,
            Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, arguments, ActEnvelope(0, false, "stale-or-missing-observation")))?.Outcome);
    }

    [Fact]
    public void Rule4_an_uncertain_batch_without_a_recorded_action_list_stays_held()
    {
        Assert.Null(Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, """{"sessionId":"s1"}""", ActEnvelope(0, true, "x", "desktop"))));
        Assert.Null(Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, Batch(), ActEnvelope(0, true, "x", "desktop"))));
        // An envelope that claims more completions than the batch holds is not the host's envelope for this call.
        Assert.Null(Inspect(Relay("computer.act", ContinualSideEffectClass.Exec, Batch(Scroll()), ActEnvelope(2, true, "x", "desktop"))));
    }

    [Fact]
    public void Rule5_the_surfaces_capture_exception_after_a_single_action_is_a_known_outcome()
    {
        var text = OwnHostComputerActionInspector.LayoutChangedDuringCapture;
        var single = Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), text);
        Assert.True(MissionTransitions.NeedsInspection(single));
        var outcome = Inspect(single);
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, outcome?.Outcome);
        Assert.Contains("single action (click)", outcome!.Evidence);
        Assert.Contains("only the capture after it failed", outcome.Evidence);
        Assert.Contains("SHA-256", outcome.Evidence);

        // Several committing actions: the number completed is unknown, so the hold stays.
        Assert.Null(Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click(), Click()), text)));
        Assert.Null(Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Scroll(), TypeText()), text)));
        // Several non-committing actions: whichever ran changed only the view.
        var scrolled = Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Scroll(), Keys("ARROWDOWN")), text));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, scrolled?.Outcome);
        Assert.Contains("holds 2 actions", scrolled!.Evidence);
        Assert.Contains("non-committing", scrolled.Evidence);
    }

    [Theory]
    [InlineData("computer.act", "InvalidOperationException: layout-changed-during-capture")]
    [InlineData("browser.act", "InvalidOperationException: surface-closed")]
    [InlineData("browser.act", "InvalidOperationException: layout-changed-during-capture ")]
    [InlineData("browser.act", "The surface said: InvalidOperationException: layout-changed-during-capture")]
    [InlineData("browser.act", "layout-changed-during-capture")]
    [InlineData("browser.act", "PlaywrightException: Target page, context or browser has been closed")]
    [InlineData("browser.act", "TargetClosedException: Browser has been closed")]
    [InlineData("browser.act", "TimeoutException: Timeout 15000ms exceeded.")]
    [InlineData("browser.act", "IOException: Could not connect to your Chrome.")]
    public void Rule5_any_other_exception_text_or_a_non_browser_tool_stays_held(string toolId, string text)
    {
        var effect = toolId == "browser.act" ? ContinualSideEffectClass.ExternalSend : ContinualSideEffectClass.Exec;
        Assert.Null(Inspect(Relay(toolId, effect, Batch(Click()), text)));
        Assert.Null(Inspect(Relay(toolId, effect, Batch(Scroll()), text)));
    }

    [Fact]
    public void Rule5_needs_the_recorded_batch()
    {
        var text = OwnHostComputerActionInspector.LayoutChangedDuringCapture;
        Assert.Null(Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, """{"sessionId":"s1"}""", text)));
        Assert.Null(Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(), text)));
        Assert.Null(Inspect(Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(new JsonObject { ["type"] = "bogus" }), text)));
    }

    [Theory]
    [InlineData("TargetClosedException: Target page, context or browser has been closed")]
    [InlineData("TargetClosedException: Browser has been closed")]
    [InlineData("TargetClosedException: Target crashed")]
    [InlineData("PlaywrightException: Process exited")]
    [InlineData("IOException: Browser has been closed")]
    [InlineData("PlaywrightException: Protocol error (Target.attachToTarget): Target page, context or browser has been closed")]
    [InlineData("PlaywrightException: Page.GotoAsync: Target page, context or browser has been closed\nCall log:\n  - navigating to \"https://example.invalid/private/path?token=abc\", waiting until \"domcontentloaded\"")]
    public void Rule6_a_closed_browser_target_during_open_is_a_known_outcome(string text)
    {
        var receipt = Relay("browser.open", ContinualSideEffectClass.ExternalSend, """{"url":"https://example.invalid/private/path?token=abc"}""", text);
        Assert.True(MissionTransitions.NeedsInspection(receipt));
        var outcome = Inspect(receipt);
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, outcome?.Outcome);
        Assert.Contains("browser.open", outcome!.Evidence);
        Assert.Contains("at most one top-level navigation request left the host", outcome.Evidence);
        Assert.Contains("SHA-256", outcome.Evidence);
        Assert.DoesNotContain("example.invalid", outcome.Evidence);
        Assert.DoesNotContain("token", outcome.Evidence);
        // The provable bound only: the host does not know whether the request arrived or the page loaded.
        Assert.DoesNotContain("never completed", outcome.Evidence);
    }

    [Theory]
    [InlineData("browser.open", "ArgumentException: Use an absolute HTTP or HTTPS URL.")]
    [InlineData("browser.open", "TimeoutException: Timeout 30000ms exceeded.")]
    [InlineData("browser.open", "PlaywrightException: net::ERR_NAME_NOT_RESOLVED at https://example.invalid/")]
    [InlineData("browser.open", "IOException: Could not connect to your Chrome. Keep Chrome open.")]
    [InlineData("browser.open", "InvalidOperationException: Computer access is disabled in Settings.")]
    [InlineData("browser.open", "The process exited before the page loaded")]
    [InlineData("browser.open", "PlaywrightException: Page.GotoAsync: net::ERR_NAME_NOT_RESOLVED at https://example.invalid/Browser has been closed")]
    [InlineData("browser.open", "PlaywrightException: Page.GotoAsync: net::ERR_ABORTED at https://example.invalid/?q=Target page, context or browser has been closed")]
    [InlineData("browser.open", "PlaywrightException: Protocol error\nTarget page, context or browser has been closed")]
    [InlineData("browser.act", "TargetClosedException: Target page, context or browser has been closed")]
    [InlineData("computer.act", "TargetClosedException: Browser has been closed")]
    public void Rule6_other_open_failures_and_other_tools_stay_held(string toolId, string text)
    {
        var effect = toolId == "computer.act" ? ContinualSideEffectClass.Exec : ContinualSideEffectClass.ExternalSend;
        var arguments = toolId == "browser.open" ? """{"url":"https://example.invalid/"}""" : Batch(Click());
        Assert.Null(Inspect(Relay(toolId, effect, arguments, text)));
    }

    [Fact]
    public async Task The_inspector_never_dispatches_anything_and_honors_cancellation()
    {
        var inspector = new OwnHostComputerActionInspector();
        var receipt = Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), ActEnvelope(1, false));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspector.InspectAsync(null!, receipt, cancelled.Token));
        var outcome = await inspector.InspectAsync(null!, receipt);
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, outcome?.Outcome);
    }

    private static string ObservationEnvelope(bool succeeded) => JsonSerializer.Serialize(new ComputerActionResult(succeeded, 1,
        new ComputerObservation("s1", "w1", "o2", "https://example.invalid/", Now, 1280, 800, 2), succeeded ? null : "layout-changed-reobserve")
        { Mode = "browser", BeforeObservationId = "o1" }, ToolUseAgentEngine.CreateToolJsonOptions());

    public static TheoryData<string, ContinualToolReceipt> Unresolvable => new()
    {
        { "foreign-server", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), ActEnvelope(1, false), server: "other") },
        { "server-case", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), ActEnvelope(1, false), server: "SWARMCODE") },
        { "foreign-tool", Relay("shell.exec", ContinualSideEffectClass.Exec, Batch(Click()), ActEnvelope(1, false)) },
        { "desktop-element-tool", Relay("desktop.act", ContinualSideEffectClass.Exec, Batch(Click()), ActEnvelope(1, false, "x", "desktop")) },
        { "no-arguments", Receipt(CodexNativeLaneRunner.McpToolName, """{"server":"swarmcode","tool":"browser_act"}""", Relayed(ActEnvelope(1, false)), ContinualSideEffectClass.ExternalSend) },
        { "model-authored-lookalike", Receipt("codex.computer", Batch(Click()), Relayed(ActEnvelope(1, false)), ContinualSideEffectClass.ExternalSend) },
        { "foreign-bridge-lookalike", Receipt("mcp__other__browser_act", Batch(Click()), ActEnvelope(1, false), ContinualSideEffectClass.ExternalSend) },
        { "claude-native-lookalike", Receipt("Bash", """{"command":"open https://example.invalid"}""", "TargetClosedException: Browser has been closed", ContinualSideEffectClass.ExternalSend) },
        { "observation-present-failure", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click(), Click()), ObservationEnvelope(false)) },
        { "success-envelope", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), ObservationEnvelope(true)) },
        { "succeeded-true-without-observation", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), """{"Succeeded":true,"CompletedActions":1,"Error":"x","Mode":"browser","OutcomeUncertain":false}""") },
        { "missing-outcome-uncertain", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), """{"Succeeded":false,"CompletedActions":1,"Error":"x","Mode":"browser","BeforeObservationId":"o1"}""") },
        { "missing-error", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), """{"Succeeded":false,"CompletedActions":1,"Mode":"browser","BeforeObservationId":"o1","OutcomeUncertain":false}""") },
        { "missing-mode", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), """{"Succeeded":false,"CompletedActions":1,"Error":"x","BeforeObservationId":"o1","OutcomeUncertain":false}""") },
        { "unknown-mode", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), ActEnvelope(1, false, "x", "remote")) },
        { "extra-member", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), """{"Succeeded":false,"CompletedActions":1,"Error":"x","Mode":"browser","BeforeObservationId":"o1","OutcomeUncertain":false,"NoPhysicalAction":false}""") },
        { "camel-case-envelope", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), """{"succeeded":false,"completedActions":1,"error":"x","mode":"browser","outcomeUncertain":false}""") },
        { "string-completed-actions", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), """{"Succeeded":false,"CompletedActions":"1","Error":"x","Mode":"browser","OutcomeUncertain":false}""") },
        { "negative-completed-actions", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), """{"Succeeded":false,"CompletedActions":-1,"Error":"x","Mode":"browser","OutcomeUncertain":false}""") },
        { "string-outcome-uncertain", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), """{"Succeeded":false,"CompletedActions":1,"Error":"x","Mode":"browser","OutcomeUncertain":"false"}""") },
        { "null-before-observation", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), """{"Succeeded":false,"CompletedActions":1,"Error":"x","Mode":"browser","BeforeObservationId":null,"OutcomeUncertain":false}""") },
        { "completed-exceeds-batch", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), ActEnvelope(2, false)) },
        { "completed-action-unknown-type", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(new JsonObject { ["type"] = "bogus" }, Click()), ActEnvelope(1, false)) },
        { "completed-without-batch", Relay("browser.act", ContinualSideEffectClass.ExternalSend, """{"sessionId":"s1"}""", ActEnvelope(1, false)) },
        { "prose-around-envelope", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), "The action failed: " + ActEnvelope(1, false)) },
        { "effect-reclassified-exec", Relay("browser.act", ContinualSideEffectClass.Exec, Batch(Click()), ActEnvelope(1, false)) },
        { "effect-reclassified-send", Relay("computer.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), ActEnvelope(1, false, "x", "desktop")) },
        { "effect-unknown", Relay("computer.act", ContinualSideEffectClass.Unknown, Batch(Click()), ActEnvelope(1, false, "x", "desktop")) },
        { "effect-destructive", Relay("browser.open", ContinualSideEffectClass.Destructive, """{"url":"https://example.invalid/"}""", "TargetClosedException: Browser has been closed") },
        { "observation-reclassified", Relay("browser.tabs", ContinualSideEffectClass.ReadOnly, "{}", "IOException: Could not connect to your Chrome.") },
        { "not-error", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), ActEnvelope(1, false), isError: false) },
        { "started-without-result", Receipt(CodexNativeLaneRunner.McpToolName, RelayInput("browser.act", Batch(Click())), "", ContinualSideEffectClass.ExternalSend, state: ContinualToolReceiptState.Started) },
        { "not-dispatched", Receipt(CodexNativeLaneRunner.McpToolName, RelayInput("browser.act", Batch(Click())), Relayed(ActEnvelope(0, false)), ContinualSideEffectClass.ExternalSend, wasDispatched: false) },
        { "two-content-parts", Receipt(CodexNativeLaneRunner.McpToolName, RelayInput("browser.act", Batch(Click())), """{"content":[{"type":"text","text":"x"},{"type":"text","text":"y"}]}""", ContinualSideEffectClass.ExternalSend) },
        { "image-content", Receipt(CodexNativeLaneRunner.McpToolName, RelayInput("browser.act", Batch(Click())), """{"content":[{"type":"image","data":"AA==","mimeType":"image/png"}]}""", ContinualSideEffectClass.ExternalSend) },
        { "string-error-flag", Receipt(CodexNativeLaneRunner.McpToolName, RelayInput("browser.act", Batch(Click())), Relayed(ActEnvelope(1, false), JsonValue.Create("true")), ContinualSideEffectClass.ExternalSend) },
        { "error-object", Receipt(CodexNativeLaneRunner.McpToolName, RelayInput("browser.act", Batch(Click())), """{"error":{"code":-32000,"message":"TargetClosedException: Browser has been closed"}}""", ContinualSideEffectClass.ExternalSend) },
        { "not-json", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), "Succeeded false CompletedActions 1") },
        { "relayed-refusal-text", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), "Unknown Talavine Code tool browser_act.") },
        { "relayed-approval-refusal", Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), "This call needs the person's approval. Ask the person to run it themselves.") },
        { "empty-input", Receipt(CodexNativeLaneRunner.McpToolName, null, Relayed(ActEnvelope(1, false)), ContinualSideEffectClass.ExternalSend) },
    };

    [Theory]
    [MemberData(nameof(Unresolvable))]
    public void Missing_host_evidence_leaves_the_receipt_unresolved(string scenario, ContinualToolReceipt receipt)
    {
        Assert.NotNull(scenario);
        Assert.Null(Inspect(receipt));
    }

    public static TheoryData<string, string, ContinualReceiptResolutionOutcome, string> Legitimate => new()
    {
        { "error-flag-true", Relayed(ActEnvelope(1, false), JsonValue.Create(true)), ContinualReceiptResolutionOutcome.KnownOutcome, "completed actions 1 of 2" },
        { "error-flag-null", Relayed(ActEnvelope(1, false)).Replace("\"_meta\":null", "\"_meta\":null,\"isError\":null"), ContinualReceiptResolutionOutcome.KnownOutcome, "(click)" },
        { "no-before-observation", Relayed(ActEnvelope(1, false, before: null)), ContinualReceiptResolutionOutcome.KnownOutcome, "outcome uncertain: false" },
        { "zero-completed", Relayed(ActEnvelope(0, false, "invalid-action-batch")), ContinualReceiptResolutionOutcome.KnownNoEffect, "completed actions 0 of 2" },
        { "quotes-unicode-error", Relayed(ActEnvelope(1, false, "Fenster \"geändert\" — 日本 \\ beobachten")), ContinualReceiptResolutionOutcome.KnownOutcome, "(click)" },
    };

    [Theory]
    [MemberData(nameof(Legitimate))]
    public void Projection_variants_the_bridge_can_produce_are_still_recognized(string scenario, string result, ContinualReceiptResolutionOutcome expected, string evidence)
    {
        Assert.NotNull(scenario);
        var receipt = Receipt(CodexNativeLaneRunner.McpToolName, RelayInput("browser.act", Batch(Click(), TypeText())), result, ContinualSideEffectClass.ExternalSend);
        var outcome = Inspect(receipt);
        Assert.Equal(expected, outcome?.Outcome);
        Assert.Contains(evidence, outcome!.Evidence);
        Assert.DoesNotContain("geändert", outcome.Evidence);
    }

    [Theory]
    [InlineData("mcp__swarmcode__browser_act", "browser.act")]
    [InlineData("browser.act", "browser.act")]
    [InlineData("mcp__swarmcode__computer_act", "computer.act")]
    [InlineData("computer.act", "computer.act")]
    public void Claude_bridge_and_in_process_act_calls_record_the_arguments_as_the_input(string toolName, string toolId)
    {
        var effect = toolId == "browser.act" ? ContinualSideEffectClass.ExternalSend : ContinualSideEffectClass.Exec;
        var mode = toolId == "browser.act" ? "browser" : "desktop";
        var outcome = Inspect(Receipt(toolName, Batch(Click(), TypeText()), ActEnvelope(1, false, "x", mode), effect));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, outcome?.Outcome);
        Assert.Contains("completed actions 1 of 2", outcome!.Evidence);
        Assert.Contains("(click)", outcome.Evidence);
        // Those transports read the batch from the input itself: a relay-shaped input is not theirs.
        Assert.Null(Inspect(Receipt(toolName, RelayInput(toolId, Batch(Click(), TypeText())), ActEnvelope(1, false, "x", mode), effect)));
        var uncertain = Inspect(Receipt(toolName, Batch(Scroll(), Keys("ESCAPE")), ActEnvelope(1, true, "x", mode), effect));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, uncertain?.Outcome);
        Assert.Null(Inspect(Receipt(toolName, Batch(Scroll(), Click()), ActEnvelope(1, true, "x", mode), effect)));
    }

    [Fact]
    public void Identity_needs_the_tool_served_uniquely_by_the_current_catalog()
    {
        var relayed = Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), ActEnvelope(1, false));
        var bridged = Receipt("mcp__swarmcode__browser_act", Batch(Click()), ActEnvelope(1, false), ContinualSideEffectClass.ExternalSend);
        var inProcess = Receipt("browser.act", Batch(Click()), ActEnvelope(1, false), ContinualSideEffectClass.ExternalSend);
        static ToolDescriptor Own(string id) => ToolDescriptor.Create<ComputerActionBatch, ComputerActionResult>(id, "coding", "Own act tool",
            ToolCostClass.External, ToolSideEffect.ExternalSend, (_, _) => throw new InvalidOperationException("never invoked"));
        var collision = new InMemoryCapabilityCatalog();
        collision.Register(Own("browser.act"));
        collision.Register(ToolDescriptor.Create<ComputerActionBatch, string>("browser-act", "other", "Collides after MCP normalization",
            ToolCostClass.Cheap, ToolSideEffect.ExternalSend, (_, _) => Task.FromResult("not invoked")));
        Assert.Null(Inspect(relayed, collision));
        Assert.Null(Inspect(bridged, collision));

        var own = new InMemoryCapabilityCatalog();
        own.Register(Own("browser.act"));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, Inspect(relayed, own)?.Outcome);
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, Inspect(bridged, own)?.Outcome);

        // With no catalog the transport-reserved names stand alone; with one, a bridge name the host does not serve cannot have come
        // from this host's bridge. The in-process engine names the tool by its exact id, which needs no catalog mapping.
        var empty = new InMemoryCapabilityCatalog();
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, Inspect(relayed)?.Outcome);
        Assert.Null(Inspect(relayed, empty));
        Assert.Null(Inspect(bridged, empty));
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, Inspect(inProcess, empty)?.Outcome);
    }

    [Fact]
    public void The_shell_inspector_and_the_computer_inspector_never_settle_each_others_receipts()
    {
        var act = Relay("browser.act", ContinualSideEffectClass.ExternalSend, Batch(Click()), ActEnvelope(1, false));
        var shell = OwnHostProcessCompletionInspectorTests.Receipt();
        Assert.Null(new OwnHostProcessCompletionInspector().Inspect(act));
        Assert.Null(Inspect(shell));
        Assert.NotEqual(OwnHostProcessCompletionInspector.InspectorIdentity, OwnHostComputerActionInspector.InspectorIdentity);
    }
}
