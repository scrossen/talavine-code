using System.Text.Json.Nodes;
using SwarmCore.Coding.Native;

namespace SwarmCore.Coding.Tests;

public sealed class CodexConnectorTransportTests
{
    [Fact]
    public void AccountAndNativeHomeArePinnedWhileSubscriptionRefreshFieldsAreExcluded()
    {
        var account = new JsonObject { ["account"] = new JsonObject { ["type"] = "chatgpt", ["planType"] = "fixture" },
            ["workspaceRouting"] = new JsonObject { ["chatgptAccountId"] = "account-a", ["backendOrigin"] = "https://fixture.invalid", ["accountRoutingOverride"] = "routing-a" } };
        var home = Path.Combine(Path.GetTempPath(), "fixture-native-home");
        var original = CodexConnectorTransport.AuthenticationScope(account, home);
        account["account"]!["planType"] = "changed-plan";
        Assert.Equal(original, CodexConnectorTransport.AuthenticationScope(account, home));
        Assert.NotEqual(original, CodexConnectorTransport.AuthenticationScope(account, home + "-other"));
        account["workspaceRouting"]!["chatgptAccountId"] = "account-b";
        Assert.NotEqual(original, CodexConnectorTransport.AuthenticationScope(account, home));
        account["workspaceRouting"]!.AsObject().Remove("chatgptAccountId");
        Assert.Throws<InvalidOperationException>(() => CodexConnectorTransport.AuthenticationScope(account, home));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("connector_other")]
    public void EffectiveDescriptorMustBelongToSelectedConnector(string? owner)
    {
        var tool = new JsonObject { ["_meta"] = new JsonObject { ["connector_id"] = owner },
            ["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["destructiveHint"] = false } };
        Assert.Throws<InvalidOperationException>(() => CodexConnectorTransport.ReadDescriptor("connector_selected", tool));
    }

    [Fact]
    public void MissingEffectMetadataFailsClosedAndDescriptorIsFrozen()
    {
        var tool = new JsonObject { ["_meta"] = new JsonObject { ["connector_id"] = "connector_selected" } };
        var descriptor = CodexConnectorTransport.ReadDescriptor("connector_selected", tool);
        Assert.False(descriptor.ReadOnly); Assert.True(descriptor.Destructive);
        tool["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["destructiveHint"] = false };
        Assert.Null(descriptor.Schema["annotations"]);
        var declared = CodexConnectorTransport.ReadDescriptor("connector_selected", tool);
        Assert.True(declared.ReadOnly); Assert.False(declared.Destructive);
    }
}
