using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Abstractions.Computer;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Native;

namespace SwarmCore.Coding.Goals;

/// <summary>
/// Settles a failed own-host computer-use or browser call from the host's own envelope, so a goal no
/// longer parks <c>Uncertain</c> on it.
/// <para>
/// The seven tools in <see cref="Computer.CodingComputerTools"/> are <c>computer.windows</c> (ReadOnly),
/// <c>computer.observe</c> (WritesLocal), <c>computer.act</c> (Exec), <c>browser.tabs</c> (WritesLocal),
/// <c>browser.open</c> (ExternalSend), <c>browser.observe</c> (ReadOnly) and <c>browser.act</c> (ExternalSend);
/// the native lanes relay them as <c>computer_act</c> and so on (<see cref="HostToolBridgeCatalog.McpName"/>).
/// A failed act call stores the surface's <see cref="ComputerActionResult"/> envelope as the bridge text
/// (<c>Succeeded</c>, <c>CompletedActions</c>, <c>Error</c>, <c>Mode</c>, <c>BeforeObservationId</c>,
/// <c>OutcomeUncertain</c>, optional <c>PartialAction</c>; <c>Observation</c> is absent on failure). <c>OutcomeUncertain</c> means an
/// input-sending action's dispatch had been entered and had not returned when the failure happened, and the
/// surface did not assert what it posted: the Mac desktop session sets <c>inFlight</c> only around the
/// driver call for an action other than <c>wait</c> or <c>screenshot</c>, clears it when that call returns,
/// clears it when the driver throws <see cref="Computer.ComputerInputRefusedException"/> from a guard that ran
/// before the action's first event was posted, and clears it when the driver throws
/// <see cref="Computer.ComputerInputInterruptedException"/> from a guard that ran after some of the action's events
/// were posted and while none was being posted, carrying the driver's exact accounting
/// (<see cref="Computer.MacInputProgress"/>: characters of a <c>type</c>, keys of a <c>keypress</c>, events of a pointer
/// action) which the session stores as <c>PartialAction</c> (<c>Type</c>, <c>Posted</c>, <c>Total</c>, <c>Unit</c>) for the
/// action at index <c>CompletedActions</c>. So a Mac refusal before input, a guard failure between actions and a guard
/// failure part-way through an action all carry <c>OutcomeUncertain = false</c> with the completed count, the last with
/// <c>PartialAction</c> (<c>MacComputerSession.ExecuteBatchAsync</c>): <c>Posted</c> is the prefix of the action's nominal
/// event sequence posted at the guard failure; no post was in flight; afterwards the host only released the mouse button or keys that input still held (a drag's button at the last point it reached, a keypress's pressed keys in reverse order) and posted nothing else. Only a failure out of an event post itself (a release in a
/// <c>finally</c> included, which replaces the guard's exception) stays uncertain. Limitation: a Mac batch cut short by the
/// session's 30-second deadline or by the caller's cancellation raises instead of returning an envelope, so progress the
/// driver had counted is lost and that receipt stays held (follow-up). Mac envelopes stored before 2026-10-25 set the flag for every input-sending action in the batch and never
/// cleared it, so an older one with the flag true may describe a refusal before input, and rule 4 keeps holding it when
/// the batch contains a committing action. The Windows session marks the flag before every action
/// (<c>WindowsComputerSession.ExecuteBatchAsync</c>, <c>Failure(error, uncertain)</c>) and never sets <c>PartialAction</c>,
/// nor does the browser surface; the browser surface clears the flag after awaiting each action, so a browser
/// failure after N completed actions carries
/// <c>OutcomeUncertain = false</c> (<c>PlaywrightComputerSurface.ExecuteBatchAsync</c>: guard failures return
/// <c>completed</c> actions already run, each action is awaited before the next, the fresh capture runs after
/// all actions). An exception the surface does not catch reaches the model as <c>Type: message</c>
/// (<see cref="HostToolBridgeBroker"/>): <c>InvalidOperationException: layout-changed-during-capture</c> is
/// thrown only by <c>PlaywrightComputerSurface.CaptureCoreAsync</c>, which for a single-action batch runs only
/// after that action completed; <c>browser.open</c> creates a blank tab and navigates it once
/// then reads the title (<c>ChromeComputerSession.OpenAsync</c>), so whatever exception it raises, at most one
/// top-level navigation to the recorded URL was issued and no tab was returned; whether the server received
/// that request or the page loaded is not a host fact.
/// </para>
/// <para>
/// Rules, in order; anything else is declined and the receipt stays held:
/// <list type="number">
/// <item>A failed observation or listing tool (<c>computer.windows</c>, <c>computer.observe</c>, <c>browser.tabs</c>,
/// <c>browser.observe</c>) is <see cref="ContinualReceiptResolutionOutcome.KnownNoEffect"/>: observation sends no input.</item>
/// <item>(2a) A <c>computer.act</c> envelope with mode <c>desktop</c>, <c>OutcomeUncertain == false</c> and a
/// <c>PartialAction</c> is <c>KnownOutcome</c>: the <c>CompletedActions</c> completed actions ran, and of the next action
/// (<c>PartialAction.Type</c>, index <c>CompletedActions</c> in the recorded batch, whose type must match) exactly
/// <c>Posted</c> of <c>Total</c> <c>Unit</c> reached the surface; no post was in flight; afterwards the host only released the mouse button or keys that input still held (a drag's button at the last point it reached, a keypress's pressed keys in reverse order) and posted nothing else. The batch must be readable with that index
/// inside it, <c>Unit</c> must be the type's (<c>characters</c> for <c>type</c>, <c>keys</c> for <c>keypress</c>,
/// <c>events</c> for <c>click</c>, <c>double_click</c>, <c>drag</c>, <c>scroll</c> and <c>move</c>) and <c>Total</c> must be
/// the recorded action's size (runes of its <c>text</c>; its <c>keys</c> count; 3; 5; path points + 2; 2; 1); otherwise the
/// receipt is declined. No action was replayed and no claim is made about effects beyond those inputs and releases. An
/// envelope that carries <c>PartialAction</c> with <c>OutcomeUncertain == true</c>, on another tool or mode, is not a shape
/// the host produces and is declined.</item>
/// <item>An act envelope with <c>OutcomeUncertain == false</c>, no <c>PartialAction</c> and <c>CompletedActions == 0</c> is
/// <c>KnownNoEffect</c>: the host refused or failed before any input.</item>
/// <item>An act envelope with <c>OutcomeUncertain == false</c>, no <c>PartialAction</c> and <c>CompletedActions &gt;= 1</c> is
/// <see cref="ContinualReceiptResolutionOutcome.KnownOutcome"/>: the host awaited each completed action and the
/// failure came after them; the evidence names the action types that ran and claims nothing beyond their completion.</item>
/// <item>An act envelope with <c>OutcomeUncertain == true</c> is <c>KnownOutcome</c> only when every action in the
/// recorded batch is non-committing (<c>wait</c>, <c>screenshot</c>, <c>move</c>, <c>scroll</c>, or a <c>keypress</c> of
/// modifier keys only or of exactly one navigation key with at most SHIFT held, so no browser chord such as
/// CMD+LEFT or ALT+HOME that navigates).</item>
/// <item>A <c>browser.act</c> exception text <c>InvalidOperationException: layout-changed-during-capture</c> with a
/// single-action batch is <c>KnownOutcome</c> (the action completed; only the capture failed); a multi-action batch
/// is settled only when every action is non-committing.</item>
/// <item>A <c>browser.open</c> exception text that starts with <c>TargetClosedException</c> or whose first line,
/// before any URL, contains <c>Process exited</c>, <c>Target page, context or browser has been closed</c> or
/// <c>Browser has been closed</c> is <c>KnownOutcome</c>: at most one top-level navigation to the recorded URL was
/// issued and no tab was returned to act on.</item>
/// </list>
/// The proof rests only on host-owned facts: the receipt names this host's bridge server and the tool's own
/// identity, its recorded effect is the tool's declared class, the stored result is the bridge text in the
/// transport's own encoding, and the batch is the receipt's own recorded input (read as the bridge read it: a member
/// spelled twice in different cases is ambiguous and the batch is declined). Model text establishes nothing,
/// evidence carries host facts and a result SHA-256 only, and the inspector never replays an action.
/// </para>
/// </summary>
public sealed class OwnHostComputerActionInspector(ICapabilityCatalog? catalog = null) : ICodingGoalOutcomeInspector
{
    public const string InspectorIdentity = "swarmcore.coding.own-host-computer-action/v1";

    /// <summary>The bridge's rendering of the surface's own capture exception (<c>Type: message</c>).</summary>
    public const string LayoutChangedDuringCapture = "InvalidOperationException: layout-changed-during-capture";

    private enum Kind { Observation, Act, Open }

    private sealed record Tool(string ToolId, ContinualSideEffectClass Effect, Kind Kind);

    /// <summary>The seven own-host surfaces with the effect class each declares in <see cref="Computer.CodingComputerTools"/>.</summary>
    private static readonly Tool[] Tools =
    [
        new("computer.windows", ContinualSideEffectClass.ReadOnly, Kind.Observation),
        new("computer.observe", ContinualSideEffectClass.WritesLocal, Kind.Observation),
        new("computer.act", ContinualSideEffectClass.Exec, Kind.Act),
        new("browser.tabs", ContinualSideEffectClass.WritesLocal, Kind.Observation),
        new("browser.open", ContinualSideEffectClass.ExternalSend, Kind.Open),
        new("browser.observe", ContinualSideEffectClass.ReadOnly, Kind.Observation),
        new("browser.act", ContinualSideEffectClass.ExternalSend, Kind.Act),
    ];

    /// <summary>The action vocabulary every surface validates before dispatch (<c>PlaywrightComputerSurface.Validate</c>, <c>WindowsComputerSession.ValidateAction</c>).</summary>
    private static readonly HashSet<string> ActionTypes = new(StringComparer.Ordinal)
    { "click", "double_click", "move", "drag", "scroll", "keypress", "type", "wait", "screenshot" };

    /// <summary>Keys that alone move focus, the caret or the view, or dismiss transient page UI; the surfaces compare key names case-insensitively.</summary>
    private static readonly HashSet<string> NavigationKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ESC", "ESCAPE", "TAB", "UP", "DOWN", "LEFT", "RIGHT", "ARROWUP", "ARROWDOWN", "ARROWLEFT", "ARROWRIGHT",
        "PAGE_UP", "PAGEUP", "PAGE_DOWN", "PAGEDOWN", "HOME", "END",
    };

    /// <summary>Modifier keys; held with a navigation key, every modifier but SHIFT can form a browser or desktop command (CMD+LEFT is Back).</summary>
    private static readonly HashSet<string> ModifierKeys = new(StringComparer.OrdinalIgnoreCase)
    { "SHIFT", "CONTROL", "CTRL", "ALT", "OPTION", "META", "CMD", "COMMAND" };

    public string Identity => InspectorIdentity;

    public Task<CodingGoalOutcomeInspection?> InspectAsync(ContinualObjectiveSnapshot goal, ContinualToolReceipt target,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Inspect(target));
    }

    /// <summary>Null means this inspector cannot establish the outcome; the receipt stays unresolved.</summary>
    public CodingGoalOutcomeInspection? Inspect(ContinualToolReceipt target)
    {
        // Only a completed, dispatched failure carries a host envelope worth reading. A success never holds a goal
        // and is never reinterpreted here.
        if (target.State != ContinualToolReceiptState.Completed || !target.WasDispatched || !target.IsError
            || string.IsNullOrEmpty(target.Result)) return null;
        Tool? tool = null;
        OwnHostToolReceipts.Transport? transport = null;
        foreach (var candidate in Tools)
        {
            if (!OwnHostToolReceipts.TryIdentify(target.ToolName, target.InputJson, candidate.ToolId, catalog, out var found)) continue;
            tool = candidate; transport = found;
            break;
        }
        // The recorded effect must be the class the tool itself declares; an unclassified or re-classified call is never settled here.
        if (tool is null || transport is null || target.SideEffect != tool.Effect) return null;
        if (!OwnHostToolReceipts.TryReadResultText(target.Result, transport, out var text)) return null;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.Result)));
        return tool.Kind switch
        {
            Kind.Observation => Observation(tool, transport, digest),
            Kind.Open => Open(tool, transport, text, digest),
            Kind.Act => Act(tool, transport, target.InputJson!, text, digest),
            _ => null,
        };
    }

    private static CodingGoalOutcomeInspection Observation(Tool tool, OwnHostToolReceipts.Transport transport, string digest)
        => new(ContinualReceiptResolutionOutcome.KnownNoEffect,
            $"Own-host observation: the host's {tool.ToolId} tool failed for this exact call through {transport.Description} "
            + $"(receipt result SHA-256 {digest}). An observation or listing tool reads a surface and sends no input to it beyond "
            + "activating the selected window or connecting to the configured browser, so this failure left no operation to repeat. "
            + "No action was replayed and no claim is made beyond the absence of input.");

    private static CodingGoalOutcomeInspection? Open(Tool tool, OwnHostToolReceipts.Transport transport, string text, string digest)
    {
        // The exception type prefix is the bridge's own; the message may embed the recorded URL, so phrases are read only from
        // the first line and only before any URL in it.
        var firstLine = text.AsSpan();
        if (firstLine.IndexOfAny('\r', '\n') is var lineEnd and >= 0) firstLine = firstLine[..lineEnd];
        if (firstLine.IndexOf("://", StringComparison.Ordinal) is var url and >= 0) firstLine = firstLine[..url];
        if (!text.StartsWith("TargetClosedException", StringComparison.Ordinal)
            && !firstLine.Contains("Process exited", StringComparison.Ordinal)
            && !firstLine.Contains("Target page, context or browser has been closed", StringComparison.Ordinal)
            && !firstLine.Contains("Browser has been closed", StringComparison.Ordinal)) return null;
        return new(ContinualReceiptResolutionOutcome.KnownOutcome,
            $"Own-host browser open: the host's {tool.ToolId} tool failed for this exact call through {transport.Description} because its "
            + $"browser target or process closed (receipt result SHA-256 {digest}). The tool creates one blank tab and issues one navigation "
            + "to the recorded URL, so at most one top-level navigation request left the host and no tab was returned to act on; whether "
            + "the server received that request or the page loaded is not known. No action was replayed and no claim is made beyond that bound.");
    }

    private static CodingGoalOutcomeInspection? Act(Tool tool, OwnHostToolReceipts.Transport transport, string inputJson, string text, string digest)
    {
        var batch = ReadBatch(OwnHostToolReceipts.Arguments(inputJson, transport));
        if (TryReadEnvelope(text, out var completed, out var uncertain, out var mode, out var partial))
        {
            var count = batch is null ? "an unrecorded number of" : batch.Count.ToString();
            var facts = $"the host's {tool.ToolId} tool returned its action envelope for this exact call through {transport.Description} "
                + $"(mode {mode}, completed actions {completed} of {count}, outcome uncertain: {(uncertain ? "true" : "false")}; receipt result SHA-256 {digest})";
            if (uncertain)
            {
                // Rule 4: input may have reached the surface, so only a batch that cannot commit anything is settled. A surface
                // asserts exact partial progress only with the flag clear, so an envelope carrying both is not the host's.
                if (partial is not null || batch is null || batch.Count == 0 || completed > batch.Count || !batch.All(NonCommitting)) return null;
                return new(ContinualReceiptResolutionOutcome.KnownOutcome,
                    $"Own-host computer action: {facts}. An action's input may have been in flight when the host recorded this failure, but "
                    + $"every action in the recorded batch is non-committing ({Types(batch)}; keypresses limited to modifiers alone or one navigation "
                    + "key with at most SHIFT), so whichever of them reached the surface changed only focus, pointer or scroll position, the captured "
                    + "view, or dismissed transient page UI. No action was replayed and no claim is made beyond that bound.");
            }
            if (partial is not null)
            {
                // Rule 2a: only the Mac desktop session (computer.act, mode desktop) asserts exact partial progress, for the action at
                // index `completed`. The recorded batch must hold that action with the same type, the unit must be the type's, the total
                // must be the recorded action's size, and every completed action must be readable. Nothing was in flight at the
                // snapshot; the driver's finally blocks then released only the input still held.
                if (tool.ToolId != "computer.act" || mode != "desktop" || batch is null || completed >= batch.Count
                    || batch[completed].Type != partial.Type || ExpectedUnit(partial.Type) != partial.Unit
                    || ExpectedTotal(batch[completed]) != partial.Total
                    || !batch.Take(completed).All(action => action.Type is not null)) return null;
                var before = completed == 0
                    ? "No earlier action in the batch had run"
                    : $"The host awaited each completed action ({Types(batch.Take(completed))})";
                return new(ContinualReceiptResolutionOutcome.KnownOutcome,
                    $"Own-host computer action: {facts}. {before}, and of the next action ({partial.Type}, index {completed} in the recorded "
                    + $"batch) the host posted exactly {partial.Posted} of {partial.Total} {partial.Unit} to the surface before it recorded this "
                    + "failure; no post was in flight; afterwards the host only released the mouse button or keys that input still held (a drag's button at the last point it reached, a keypress's pressed keys in reverse order) and posted nothing else, so the remaining "
                    + $"{batch.Count - completed - 1} action(s) were never dispatched. No action was replayed and no claim is made about effects "
                    + "beyond those inputs and releases.");
            }
            if (completed == 0)
                // Rule 2: the surface refused or failed before dispatching any input.
                return new(ContinualReceiptResolutionOutcome.KnownNoEffect,
                    $"Own-host computer action: {facts}. The host refused or failed this batch before dispatching any action's input, so the "
                    + "operation had no effect on the surface. No action was replayed.");
            // Rule 3: each completed action was awaited and nothing was in flight at the failure.
            if (batch is null || completed > batch.Count || !batch.Take(completed).All(action => action.Type is not null)) return null;
            return new(ContinualReceiptResolutionOutcome.KnownOutcome,
                $"Own-host computer action: {facts}. The host awaited each completed action ({Types(batch.Take(completed))}) before it recorded this "
                + $"failure and no action's input was in flight when it failed, so the operation's outcome is exactly those {completed} completed "
                + $"action(s); the remaining {batch.Count - completed} were never dispatched. No action was replayed and no claim is made about "
                + "effects beyond their completion.");
        }
        // Rule 5: the surface's own capture exception, raised only after the batch's actions completed.
        if (tool.ToolId != "browser.act" || text != LayoutChangedDuringCapture || batch is null || batch.Count == 0
            || batch.Any(action => action.Type is null)) return null;
        var head = $"Own-host browser action capture: the host's {tool.ToolId} tool failed for this exact call through {transport.Description} "
            + $"after its surface raised layout-changed-during-capture (receipt result SHA-256 {digest}). The surface raises that only from the "
            + "fresh capture that follows completed actions";
        if (batch.Count == 1)
            return new(ContinualReceiptResolutionOutcome.KnownOutcome,
                $"{head}, and the recorded batch holds a single action ({Types(batch)}), so that action completed and only the capture after it "
                + "failed. No action was replayed and no claim is made about the action's effects beyond its completion.");
        if (!batch.All(NonCommitting)) return null;
        return new(ContinualReceiptResolutionOutcome.KnownOutcome,
            $"{head}; the recorded batch holds {batch.Count} actions and how many completed is not recorded, but every one of them is "
            + $"non-committing ({Types(batch)}; keypresses limited to modifiers alone or one navigation key with at most SHIFT), so whichever of them "
            + "reached the surface changed only focus, pointer or scroll position, the captured view, or dismissed transient page UI. No action was "
            + "replayed and no claim is made beyond that bound.");
    }

    /// <summary>
    /// The surface serializes a failed <see cref="ComputerActionResult"/> with exactly these members (nulls omitted, images never
    /// present): <c>Succeeded</c> false, <c>CompletedActions</c>, <c>Error</c>, <c>Mode</c>, <c>OutcomeUncertain</c>, optional
    /// <c>BeforeObservationId</c> and optional <c>PartialAction</c> (<c>Type</c> string, <c>Posted</c> and <c>Total</c> integers with
    /// 0 &lt;= <c>Posted</c> &lt;= <c>Total</c>, <c>Unit</c> string, nothing else). An <c>Observation</c>, a missing flag, a present
    /// null, or any other member or shape is not its failure envelope.
    /// </summary>
    internal static bool TryReadEnvelope(string text, out int completedActions, out bool outcomeUncertain, out string mode,
        out ComputerActionProgress? partialAction)
    {
        completedActions = 0; outcomeUncertain = false; mode = ""; partialAction = null;
        JsonObject? envelope;
        try { envelope = JsonNode.Parse(text) as JsonObject; }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return false; }
        if (envelope is null || envelope.Count is < 5 or > 7) return false;
        if (envelope[nameof(ComputerActionResult.Succeeded)] is not JsonValue succeeded || !succeeded.TryGetValue<bool>(out var ok) || ok
            || envelope[nameof(ComputerActionResult.CompletedActions)] is not JsonValue completed || !completed.TryGetValue(out completedActions) || completedActions < 0
            || envelope[nameof(ComputerActionResult.Error)] is not JsonValue error || !error.TryGetValue<string>(out _)
            || envelope[nameof(ComputerActionResult.Mode)] is not JsonValue modeValue || !modeValue.TryGetValue(out mode!) || mode is not ("browser" or "desktop")
            || envelope[nameof(ComputerActionResult.OutcomeUncertain)] is not JsonValue uncertain || !uncertain.TryGetValue(out outcomeUncertain))
            return false;
        foreach (var member in envelope)
        {
            switch (member.Key)
            {
                case nameof(ComputerActionResult.Succeeded) or nameof(ComputerActionResult.CompletedActions) or nameof(ComputerActionResult.Error)
                    or nameof(ComputerActionResult.Mode) or nameof(ComputerActionResult.OutcomeUncertain):
                    continue;
                case nameof(ComputerActionResult.BeforeObservationId):
                    if (member.Value is not JsonValue before || !before.TryGetValue<string>(out _)) return false;
                    continue;
                case nameof(ComputerActionResult.PartialAction):
                    if (!TryReadProgress(member.Value, out partialAction)) return false;
                    continue;
                default:
                    return false;
            }
        }
        return true;
    }

    /// <summary>Exactly the four members of a serialized <see cref="ComputerActionProgress"/>, with non-negative counts and <c>Posted &lt;= Total</c>.</summary>
    private static bool TryReadProgress(JsonNode? node, out ComputerActionProgress? progress)
    {
        progress = null;
        if (node is not JsonObject obj || obj.Count != 4) return false;
        if (obj[nameof(ComputerActionProgress.Type)] is not JsonValue type || !type.TryGetValue<string>(out var typeName)
            || obj[nameof(ComputerActionProgress.Posted)] is not JsonValue posted || !posted.TryGetValue<int>(out var postedCount) || postedCount < 0
            || obj[nameof(ComputerActionProgress.Total)] is not JsonValue total || !total.TryGetValue<int>(out var totalCount) || totalCount < 0
            || postedCount > totalCount
            || obj[nameof(ComputerActionProgress.Unit)] is not JsonValue unit || !unit.TryGetValue<string>(out var unitName))
            return false;
        progress = new(typeName, postedCount, totalCount, unitName);
        return true;
    }

    /// <summary>
    /// One recorded action: its type and keys as every rule reads them, plus the rune count of its <c>text</c> and the number of
    /// its <c>path</c> points (null when absent or not of the expected JSON kind), which rule 2a checks the asserted total
    /// against. The text itself is never kept.
    /// </summary>
    private sealed record RecordedAction(string? Type, IReadOnlyList<string>? Keys, int? TextRunes, int? PathCount);

    /// <summary>The unit the Mac driver's accounting (<see cref="Computer.MacInputProgress"/>) announces for an action type that posts input.</summary>
    private static string? ExpectedUnit(string? type) => type switch
    {
        "type" => "characters",
        "keypress" => "keys",
        "click" or "double_click" or "drag" or "scroll" or "move" => "events",
        _ => null,
    };

    /// <summary>The total the Mac driver's accounting announces for the recorded action; null when the type posts nothing or the size is unreadable.</summary>
    private static int? ExpectedTotal(RecordedAction action) => action.Type switch
    {
        "type" => action.TextRunes,
        "keypress" => action.Keys?.Count,
        "click" => 3,
        "double_click" => 5,
        "drag" => action.PathCount is int points ? points + 2 : null,
        "scroll" => 2,
        "move" => 1,
        _ => null,
    };

    /// <summary>
    /// The batch the host recorded as this call's input; null when the input does not carry one or spells a member
    /// ambiguously. The bridge deserializes case-insensitively with the last duplicate winning, so an object that names
    /// the same member twice in different cases cannot be read the way the surface read it and is declined.
    /// </summary>
    private static List<RecordedAction>? ReadBatch(JsonObject? arguments)
    {
        if (arguments is null || HasAmbiguousKeys(arguments) || Member(arguments, "actions") is not JsonArray actions) return null;
        var batch = new List<RecordedAction>(actions.Count);
        foreach (var node in actions)
        {
            if (node is not JsonObject action || HasAmbiguousKeys(action)) return null;
            var type = Member(action, "type") is JsonValue typeValue && typeValue.TryGetValue<string>(out var name) && ActionTypes.Contains(name) ? name : null;
            List<string>? keys = null;
            if (Member(action, "keys") is JsonArray keyNodes)
            {
                keys = new List<string>(keyNodes.Count);
                foreach (var keyNode in keyNodes)
                {
                    if (keyNode is not JsonValue keyValue || !keyValue.TryGetValue<string>(out var key)) { keys = null; type = null; break; }
                    keys.Add(key);
                }
            }
            int? textRunes = Member(action, "text") is JsonValue textValue && textValue.TryGetValue<string>(out var text) ? text.EnumerateRunes().Count() : null;
            int? pathCount = Member(action, "path") is JsonArray path ? path.Count : null;
            batch.Add(new(type, keys, textRunes, pathCount));
        }
        return batch;
    }

    private static bool HasAmbiguousKeys(JsonObject obj)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in obj)
            if (!seen.Add(pair.Key)) return true;
        return false;
    }

    /// <summary>The bridge deserializes call arguments case-insensitively, so the recorded input may spell members either way.</summary>
    private static JsonNode? Member(JsonObject obj, string name)
    {
        foreach (var pair in obj)
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) return pair.Value;
        return null;
    }

    private static bool NonCommitting(RecordedAction action) => action.Type switch
    {
        "wait" or "screenshot" or "move" or "scroll" => true,
        "keypress" => action.Keys is { Count: > 0 } keys && NonCommittingChord(keys),
        _ => false,
    };

    /// <summary>Modifiers alone, or exactly one navigation key with no modifier but SHIFT: CMD/ALT/CTRL plus a navigation key is a command.</summary>
    private static bool NonCommittingChord(IReadOnlyList<string> keys)
    {
        var navigation = 0;
        var commandModifier = false;
        foreach (var key in keys)
        {
            if (ModifierKeys.Contains(key)) { commandModifier |= !string.Equals(key, "SHIFT", StringComparison.OrdinalIgnoreCase); continue; }
            if (!NavigationKeys.Contains(key)) return false;
            navigation++;
        }
        return navigation == 0 || navigation == 1 && !commandModifier;
    }

    private static string Types(IEnumerable<RecordedAction> actions) => string.Join(", ", actions.Select(action => action.Type ?? "unknown"));
}
