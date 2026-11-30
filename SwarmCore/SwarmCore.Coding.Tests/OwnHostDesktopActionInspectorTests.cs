using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCore.Coding.Tests;

public sealed class OwnHostDesktopActionInspectorTests
{
    [Theory]
    [InlineData("stale")][InlineData("selection")][InlineData("value")]
    public void Native_read_boundary_records_only_host_input_facts_without_replaying(string kind)
    {
        var receipt = NativeFailure(kind);
        var before = JsonSerializer.Serialize(receipt);
        var proof = new OwnHostDesktopActionInspector().Inspect(receipt);
        Assert.NotNull(proof);
        Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, proof.Outcome);
        Assert.Contains("No action was replayed", proof.Evidence);
        Assert.Contains("No claim is made about publication", proof.Evidence);
        Assert.Equal(before, JsonSerializer.Serialize(receipt));
        if (kind == "selection") Assert.Contains("does not establish whether selection ran", proof.Evidence);
        if (kind == "value") Assert.Contains("does not prove the application accepted or saved", proof.Evidence);
    }

    [Theory]
    [InlineData("stale", "foreign")][InlineData("selection", "foreign")][InlineData("value", "foreign")]
    [InlineData("stale", "message")][InlineData("stale", "attempted")][InlineData("stale", "alias")]
    [InlineData("selection", "invoke")][InlineData("selection", "click")][InlineData("selection", "type")]
    [InlineData("selection", "attempted")][InlineData("selection", "message")]
    [InlineData("value", "incomplete")][InlineData("value", "extra")][InlineData("value", "note")]
    [InlineData("value", "message")][InlineData("value", "duplicate")][InlineData("value", "started")]
    public void Native_boundary_declines_uncertain_submission_partial_input_and_foreign_evidence(string kind, string mutation)
    {
        var receipt = NativeFailure(kind);
        var input = JsonNode.Parse(receipt.InputJson!)!;
        var wrapper = JsonNode.Parse(receipt.Result!)!;
        var result = JsonNode.Parse(wrapper["content"]![0]!["text"]!.GetValue<string>())!;
        if (mutation == "foreign") input["server"] = "foreign";
        if (mutation == "alias") input["arguments"]!["control"] = "c2";
        if (mutation is "invoke" or "click") input["arguments"]!["action"] = mutation;
        if (mutation == "type") input["arguments"]!["controlType"] = "button";
        if (mutation == "attempted") result["Data"]!["attemptedStages"] = new JsonArray("invoke");
        if (mutation == "message") result["Error"] = "Submission timed out.";
        if (mutation == "incomplete") result["Data"]!["completedStages"] = new JsonArray();
        if (mutation == "extra") result["Data"]!["attemptedStages"] = new JsonArray("value-pattern", "target-click");
        if (mutation == "note") result["Data"]!["notes"] = new JsonArray("value-pattern failed; effect unknown.");
        if (mutation == "duplicate") result["Data"]!["Kind"] = "setValue";
        if (mutation == "started") receipt = receipt with { State = ContinualToolReceiptState.Started };
        wrapper["content"]![0]!["text"] = result.ToJsonString();
        Assert.Null(new OwnHostDesktopActionInspector().Inspect(receipt with { InputJson = input.ToJsonString(), Result = wrapper.ToJsonString() }));
    }

    private static ContinualToolReceipt NativeFailure(string kind)
    {
        const string timeout = "The native desktop read exceeded its consumption deadline. Its original work remains owned; no remaining input was sent.";
        const string warning = "Keyboard delivery is not atomic; previously attempted native stages may have effects.";
        var message = kind == "stale" ? "c1 refers to an earlier native control instance. Observe controls again before a new request." : timeout;
        var category = kind == "stale" ? "control-gone" : "timeout";
        var stages = kind == "value" ? new[] { "value-pattern" } : Array.Empty<string>();
        var data = JsonSerializer.SerializeToNode(new { kind = kind == "value" ? "setValue" : "invoke", message, category,
            attemptedStages = stages, completedStages = stages, notes = kind == "value" ? new[] { warning } : [] })!;
        if (kind == "value") data["dispatched"] = true;
        var result = JsonSerializer.Serialize(new { Ok = false, Text = message + (kind == "value" ? "\n" + warning : ""), Error = message,
            FailureCategory = category, Data = data, Dispatched = true, OutcomeUncertain = true });
        return Receipt() with
        {
            InputJson = JsonSerializer.Serialize(new { server = "swarmcode", tool = "desktop_act", arguments = new {
                window = "w1", control = "c1", action = kind == "value" ? "set" : kind == "selection" ? "select" : "invoke",
                controlType = "tabitem", value = "Example" } }),
            Result = JsonSerializer.Serialize(new { content = new[] { new { type = "text", text = result } } })
        };
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("foreign", false)]
    [InlineData("partial", false)]
    [InlineData("started", false)]
    public void Historical_connection_failure_proves_no_navigation_only_for_the_exact_host_error(string kind, bool known)
    {
        var result = "ComputerOperationException: " + SwarmCore.Coding.Computer.ChromeComputerSession.ConnectionUnavailableMessage;
        var receipt = Receipt() with { ToolName = kind == "foreign" ? "foreign.browser.open" : "browser.open",
            InputJson = "{\"url\":\"https://business.example/\"}", Result = kind == "partial" ? result + " Navigation started." : result,
            State = kind == "started" ? ContinualToolReceiptState.Started : ContinualToolReceiptState.Completed };
        var proof = new OwnHostDesktopActionInspector().Inspect(receipt);
        Assert.Equal(known, proof is not null);
        if (known) Assert.Contains("navigation was not dispatched", proof!.Evidence);
    }

    private static ContinualToolReceipt Receipt(string server = "swarmcode")
    {
        const string message = "Could not bring w1 (Browser: Draft) to the front: the OS refused activation.";
        var result = JsonSerializer.Serialize(new { Ok = false, Text = message, Error = message, FailureCategory = "os-refused",
            Data = new { kind = "click", message, category = "os-refused", attemptedStages = Array.Empty<string>(), completedStages = Array.Empty<string>(), notes = Array.Empty<string>() },
            Dispatched = true, OutcomeUncertain = true });
        return new(Guid.NewGuid(), 1, 1, "click-once", "codex.mcp_tool", ContinualToolReceiptState.Completed,
            ContinualSideEffectClass.ExternalSend,
            JsonSerializer.Serialize(new { server, tool = "desktop_act", arguments = new { window = "w1", control = "c1", action = "double-click" } }),
            JsonSerializer.Serialize(new { content = new[] { new { type = "text", text = result } } }), true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
        { WasDispatched = true };
    }

    [Fact] public void Canonical_legacy_activation_refusal_settles_only_the_known_input_boundary()
    {
        var receipt = Receipt(); var before = JsonSerializer.Serialize(receipt);
        var proof = new OwnHostDesktopActionInspector().Inspect(receipt);
        Assert.NotNull(proof); Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, proof.Outcome);
        Assert.Contains("click was not entered", proof.Evidence); Assert.Equal(before, JsonSerializer.Serialize(receipt));
    }

    [Theory]
    [InlineData("foreign")][InlineData("started")][InlineData("effect")][InlineData("input")][InlineData("message")]
    [InlineData("attempted")][InlineData("completed")][InlineData("dispatch")][InlineData("duplicate")]
    public void Foreign_ambiguous_or_partial_action_evidence_stays_unresolved(string mutation)
    {
        var receipt = Receipt(mutation == "foreign" ? "foreign" : "swarmcode");
        if (mutation == "started") receipt = receipt with { State = ContinualToolReceiptState.Started };
        if (mutation == "effect") receipt = receipt with { SideEffect = ContinualSideEffectClass.Exec };
        if (mutation == "input") receipt = receipt with { InputJson = receipt.InputJson!.Replace("double-click", "set") };
        var wrapper = JsonNode.Parse(receipt.Result!)!;
        var result = JsonNode.Parse(wrapper["content"]![0]!["text"]!.GetValue<string>())!;
        if (mutation == "message") result["Error"] = "Click failed after dispatch.";
        if (mutation == "attempted") result["Data"]!["attemptedStages"] = new JsonArray("target-click");
        if (mutation == "completed") result["Data"]!["completedStages"] = new JsonArray("target-click");
        if (mutation == "dispatch") result["Data"]!["dispatched"] = true;
        if (mutation == "duplicate") result["Data"]!["Kind"] = "click";
        wrapper["content"]![0]!["text"] = result.ToJsonString();
        Assert.Null(new OwnHostDesktopActionInspector().Inspect(receipt with { Result = wrapper.ToJsonString() }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Legacy_covered_control_refusal_preserves_the_dispatch_boundary(bool partialDispatch)
    {
        var receipt = Receipt();
        var wrapper = JsonNode.Parse(receipt.Result!)!;
        var result = JsonNode.Parse(wrapper["content"]![0]!["text"]!.GetValue<string>())!;
        const string message = "c15 edit 'Post text' is covered by group at 998,516; the click was not sent.";
        result["Text"] = message;
        result["Error"] = message;
        result["Data"]!["message"] = message;
        if (partialDispatch) result["Data"]!["dispatched"] = true;
        wrapper["content"]![0]!["text"] = result.ToJsonString();
        var proof = new OwnHostDesktopActionInspector().Inspect(receipt with { Result = wrapper.ToJsonString() });
        if (partialDispatch) Assert.Null(proof);
        else
        {
            Assert.NotNull(proof);
            Assert.Contains("before sending the click", proof.Evidence);
            Assert.Equal(ContinualReceiptResolutionOutcome.KnownOutcome, proof.Outcome);
        }
    }
}
