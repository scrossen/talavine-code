using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Continual;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.SelfImprovement;

namespace SwarmCore.Coding.Tests;

public sealed class CodingBlockerPolicyTests
{
    [Theory]
    [InlineData("permission denied")]
    [InlineData("ApprovalPending")]
    [InlineData("Rate limit 429")]
    [InlineData("credential missing")]
    [InlineData("outcome unknown")]
    [InlineData("{\"success\":false,\"refused\":true,\"error\":\"invalid mode\"}")]
    public void Holds_are_not_automatically_rewritten_as_product_repairs(string failure)
        => Assert.Null(CodingBlockerPolicy.ToolRecovery("shell.exec", [("a", failure), ("b", failure), ("c", RepeatedToolCallGuard.RecoveryMarker)], DateTimeOffset.UtcNow));

    [Fact]
    public async Task Actual_guard_advice_does_not_turn_safe_contract_failures_into_uncertain_outcomes()
    {
        var transcript = new List<ChatMessage> { ChatMessage.Text(ChatRole.User, "Run a fixture") };
        const string error = "{\"success\":false,\"error\":\"invalid mode\",\"refused\":false}";
        for (var i = 0; i < 2; i++)
        {
            transcript.Add(new(ChatRole.Assistant, [new ToolUsePart("call" + i, "shell.exec", new JsonObject { ["mode"] = i })]));
            transcript.Add(new(ChatRole.Tool, [new ToolResultPart("call" + i, error, IsError: false)]));
        }
        var guard = new RepeatedToolCallGuard(Options.Create(new CodingOptions { RepeatedCallLimit = 2 }));
        var decision = await guard.InspectAsync(new("shell.exec", ToolSideEffect.Exec, new { mode = 3 }, "conversation", transcript));
        Assert.True(decision.IsRecoveryRedirect);
        Assert.Contains("outcome is uncertain", decision.BlockReason);
        var blocker = CodingBlockerPolicy.ToolRecovery("shell.exec", [("a", error), ("b", error), ("c", decision.BlockReason!)], DateTimeOffset.UtcNow);
        Assert.Equal(CodingBlockerKind.ToolRecovery, blocker!.Kind);
        Assert.Equal(["a", "b", "c"], blocker.ToolCallIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Canonical_receipts_preserve_structured_failures_and_reset_after_any_real_progress(bool progress)
    {
        var now = DateTimeOffset.UtcNow; var id = Guid.NewGuid();
        ContinualToolReceipt Receipt(string call, string tool, string result, int seq) => new(id, 1, seq, call, tool,
            ContinualToolReceiptState.Completed, ContinualSideEffectClass.ReadOnly, "{}", result, false, now, now);
        var receipts = new List<ContinualToolReceipt>
        {
            Receipt("a", "shell.exec", "{\"ok\":false,\"error\":\"invalid mode\"}", 1),
            Receipt("b", "shell.exec", "{\"exitCode\":7}", 2),
            Receipt("c", "shell.exec", "{\"success\":false,\"error\":\"tool recovery exhausted\"}", 3),
        };
        if (progress) receipts.Add(Receipt("d", "fs.read_file", "read", 4));
        var goal = new ContinualObjectiveSnapshot { Id = id, Surface = "test", PartitionKey = "test", IdempotencyKey = "test",
            ConversationId = "test", ExecutorKey = "test", ObjectiveText = "test", ObjectiveSummary = "test", Authority = ContinualObjectiveAuthority.UserRequested("test"), Receipts = receipts };
        Assert.Equal(progress, CodingBlockerPolicy.FromReceipts(goal, now) is null);
    }

    [Fact]
    public void Marker_alone_and_a_policy_wrapped_capability_gap_are_not_repair_evidence()
    {
        Assert.Null(CodingBlockerPolicy.ToolRecovery("shell.exec", [("a", RepeatedToolCallGuard.RecoveryMarker)], DateTimeOffset.UtcNow));
        Assert.Null(CodingBlockerPolicy.CapabilityGap("No tool is available until permission is granted", "decline", DateTimeOffset.UtcNow));
        Assert.NotNull(CodingBlockerPolicy.CapabilityGap("No tool implements this missing capability", "decline", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void A_capability_decline_followed_by_a_successful_workaround_is_no_longer_a_blocker()
    {
        var now = DateTimeOffset.UtcNow; var id = Guid.NewGuid();
        var goal = new ContinualObjectiveSnapshot { Id = id, Surface = "test", PartitionKey = "test", IdempotencyKey = "test",
            ConversationId = "test", ExecutorKey = "test", ObjectiveText = "test", ObjectiveSummary = "test", Authority = ContinualObjectiveAuthority.UserRequested("test"),
            Receipts = [new(id, 1, 1, "decline", "harness.decline", ContinualToolReceiptState.Completed, ContinualSideEffectClass.ReadOnly,
                "{\"reason\":\"No tool implements this missing capability\"}", "declined", false, now, now),
                new(id, 1, 2, "workaround", "fs.read_file", ContinualToolReceiptState.Completed, ContinualSideEffectClass.ReadOnly, "{}", "verified output", false, now, now)] };
        Assert.Null(CodingBlockerPolicy.FromReceipts(goal, now));
    }
}
