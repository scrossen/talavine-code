using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Native;

namespace SwarmCore.Coding.Goals;

/// <summary>Reconciles this host's canonical activation or covered-control refusal before a click.
/// The requested click was never entered. No action is replayed.</summary>
public sealed class OwnHostDesktopActionInspector(ICapabilityCatalog? catalog = null) : ICodingGoalOutcomeInspector
{
    public string Identity => "swarmcore.coding.own-host-desktop-activation/v4";

    public Task<CodingGoalOutcomeInspection?> InspectAsync(ContinualObjectiveSnapshot goal, ContinualToolReceipt target,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Inspect(target));
    }

    public CodingGoalOutcomeInspection? Inspect(ContinualToolReceipt receipt)
    {
        try { if (InspectBrowserConnection(receipt) is { } browser) return browser; }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return null; }
        if (receipt.State != ContinualToolReceiptState.Completed || !receipt.WasDispatched || !receipt.IsError
            || receipt.SideEffect != ContinualSideEffectClass.ExternalSend || receipt.Result is null
            || !OwnHostToolReceipts.TryIdentify(receipt.ToolName, receipt.InputJson, "desktop.act", catalog, out var transport)
            || !OwnHostToolReceipts.TryReadResultText(receipt.Result, transport, out var text)) return null;
        try
        {
            var args = OwnHostToolReceipts.Arguments(receipt.InputJson, transport);
            if (args is not null && Unique(args) && InspectNativeReadBoundary(args, text, receipt.Result) is { } native)
                return native;
            if (args is null || !Unique(args) || String(args, "action") is not ("click" or "double-click" or "right-click")
                || string.IsNullOrWhiteSpace(String(args, "control"))) return null;
            if (JsonNode.Parse(text) is not JsonObject result || !Unique(result)
                || Value(result, "Ok")?.GetValueKind() != JsonValueKind.False
                || String(result, "FailureCategory") is not ("os-refused" or "target-elevated")
                || Value(result, "Data") is not JsonObject data || String(data, "kind") != "click"
                || String(data, "category") != String(result, "FailureCategory")
                || Value(data, "attemptedStages") is not JsonArray { Count: 0 }
                || Value(data, "completedStages") is not JsonArray { Count: 0 }
                || Value(data, "notes") is not JsonArray { Count: 0 }) return null;
            var message = String(result, "Error");
            if (message is null || String(result, "Text") != message || String(data, "message") != message) return null;
            var suffix = String(data, "category") == "os-refused" ? " to the front: the OS refused activation."
                : " to the front: it runs elevated. Run the remote control elevated to drive it.";
            var activationRefused = message.StartsWith("Could not bring ", StringComparison.Ordinal)
                && message.EndsWith(suffix, StringComparison.Ordinal) && message.Length > "Could not bring ".Length + suffix.Length;
            var coveredControl = String(data, "category") == "os-refused"
                && System.Text.RegularExpressions.Regex.IsMatch(message,
                    @"\Ac[0-9]+ .+ is covered by .+ at -?[0-9]+,-?[0-9]+; the click was not sent\.\z",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            if ((!activationRefused && !coveredControl)
                || Value(data, "dispatched") is { } dispatched && dispatched.GetValueKind() != JsonValueKind.False) return null;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(receipt.Result)));
            return new(ContinualReceiptResolutionOutcome.KnownOutcome,
                (coveredControl
                    ? "The own-host desktop.act control-click handler rejected an obstructed target before sending the click. "
                    : "The own-host desktop.act control-click handler attempted window activation, which the OS refused before the click handler sent input. ")
                + "Its canonical failure and empty attempted/completed stages establish that the requested click was not entered. "
                + $"No action was replayed; no claim is made about remote publication or application state. Receipt result SHA-256 {hash}.");
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    // These are host input-boundary proofs, not assertions about the application's resulting state.
    // In particular, an empty legacy Invoke stage list does NOT prove that no input ran:
    // its read can fail while settling after Perform. Only tab selection is bounded below.
    private static CodingGoalOutcomeInspection? InspectNativeReadBoundary(JsonObject args, string text, string raw)
    {
        const string timeout = "The native desktop read exceeded its consumption deadline. Its original work remains owned; no remaining input was sent.";
        const string warning = "Keyboard delivery is not atomic; previously attempted native stages may have effects.";
        var action = String(args, "action");
        var control = String(args, "control");
        if (string.IsNullOrWhiteSpace(control) || JsonNode.Parse(text) is not JsonObject result || !Unique(result)
            || Value(result, "Ok")?.GetValueKind() != JsonValueKind.False
            || Value(result, "Dispatched")?.GetValueKind() != JsonValueKind.True
            || Value(result, "OutcomeUncertain")?.GetValueKind() != JsonValueKind.True
            || Value(result, "Data") is not JsonObject data
            || String(data, "category") != String(result, "FailureCategory")
            || String(data, "message") != String(result, "Error")) return null;
        var message = String(result, "Error");
        string evidence;
        if (action is "invoke" or "select" && String(data, "kind") == "invoke"
            && String(data, "category") == "control-gone"
            && System.Text.RegularExpressions.Regex.IsMatch(control, @"\Ac[0-9]+\z")
            && message == control + " refers to an earlier native control instance. Observe controls again before a new request."
            && String(result, "Text") == message && EmptyStages(data)
            && (Value(data, "dispatched") is null || Value(data, "dispatched")!.GetValueKind() == JsonValueKind.False))
            evidence = "The own-host control resolver rejected a stale native instance before entering the requested action. No requested input was sent.";
        else if (message == timeout && String(data, "category") == "timeout" && action == "select"
            && String(args, "controlType") == "tabitem" && String(data, "kind") == "invoke"
            && String(result, "Text") == timeout && EmptyStages(data) && Value(data, "dispatched") is null)
            evidence = "The own-host tab selection command issued at most one native Select action before its read deadline expired. "
                + "The legacy empty stage list does not establish whether selection ran. The remaining owned work is a read; no later input can run from this command.";
        else if (message == timeout && String(data, "category") == "timeout" && action == "set"
            && String(data, "kind") == "setValue" && Value(args, "value")?.GetValueKind() == JsonValueKind.String
            && Value(data, "dispatched")?.GetValueKind() == JsonValueKind.True
            && One(data, "attemptedStages", "value-pattern") && One(data, "completedStages", "value-pattern")
            && One(data, "notes", warning) && String(result, "Text") == timeout + "\n" + warning)
            evidence = "The own-host value-pattern call returned before its readback timed out. Exactly that native call completed; "
                + "no keyboard fallback ran. Its return does not prove the application accepted or saved the value. The remaining owned work is a read.";
        else return null;
        return new(ContinualReceiptResolutionOutcome.KnownOutcome, evidence
            + " No action was replayed. Observe current state before further input; never repeat an uncertain submission. "
            + "No claim is made about publication, delivery or business completion. Receipt result SHA-256 "
            + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))) + ".");
    }

    private static bool EmptyStages(JsonObject data) => Value(data, "attemptedStages") is JsonArray { Count: 0 }
        && Value(data, "completedStages") is JsonArray { Count: 0 } && Value(data, "notes") is JsonArray { Count: 0 };
    private static bool One(JsonObject data, string key, string expected) => Value(data, key) is JsonArray { Count: 1 } array
        && array[0] is JsonValue value && value.TryGetValue<string>(out var text) && text == expected;

    private CodingGoalOutcomeInspection? InspectBrowserConnection(ContinualToolReceipt receipt)
    {
        if (receipt.State != ContinualToolReceiptState.Completed || !receipt.WasDispatched || !receipt.IsError
            || receipt.SideEffect != ContinualSideEffectClass.ExternalSend || receipt.Result is null
            || !OwnHostToolReceipts.TryIdentify(receipt.ToolName, receipt.InputJson, "browser.open", catalog, out var transport)
            || !OwnHostToolReceipts.TryReadResultText(receipt.Result, transport, out var text)
            || text != "ComputerOperationException: " + Computer.ChromeComputerSession.ConnectionUnavailableMessage)
            return null;
        var args = OwnHostToolReceipts.Arguments(receipt.InputJson, transport);
        if (args is null || !Unique(args) || !Uri.TryCreate(String(args, "url"), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")) return null;
        return new(ContinualReceiptResolutionOutcome.KnownOutcome,
            "The own-host Chrome connection handshake failed in EnsureAsync before browser.open could create a tab or navigate. "
            + "The requested navigation was not dispatched. No browser action was replayed. Receipt result SHA-256 "
            + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(receipt.Result))) + ".");
    }

    private static JsonNode? Value(JsonObject node, string key) => node.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
    private static string? String(JsonObject node, string key) => Value(node, key) is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static bool Unique(JsonNode node) => node switch
    {
        JsonObject obj => obj.Select(p => p.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() == obj.Count
            && obj.All(p => p.Value is null || Unique(p.Value)),
        JsonArray array => array.All(n => n is null || Unique(n)),
        _ => true,
    };
}
