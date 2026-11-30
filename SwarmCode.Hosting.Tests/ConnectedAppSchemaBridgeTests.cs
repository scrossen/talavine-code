using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCode.Hosting.Apps;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Agent.ToolUseEngine;
using SwarmCore.Coding.Native;

namespace SwarmCode.Hosting.Tests;

public sealed class ConnectedAppSchemaBridgeTests
{
    [Fact]
    public void NativeAppManifestAdvertisesAnOptionalObjectPayload()
    {
        var descriptor = ConnectedAppsTools.Create(null!).Single(t => t.ToolId == "apps.call_tool");
        var manifest = HostToolBridgeCatalog.Manifest("apps_call_tool", descriptor);

        Assert.Equal(typeof(AppsCallInput), descriptor.InputType);
        var payload = manifest.InputSchema["properties"]!["input"]!.AsObject();
        Assert.Equal("object", (string?)payload["type"]);
        Assert.False(payload.ContainsKey("items"));
        Assert.False(payload.ContainsKey("properties"));
        Assert.DoesNotContain("input", manifest.InputSchema["required"]!.AsArray().Select(x => (string?)x));
    }

    [Theory]
    [InlineData("{\"probe\":false,\"cursor\":null,\"nested\":{\"items\":[1,\"é\",true,null]}}", false)]
    [InlineData("[]", true)]
    public async Task NativeBridgeDeserializesObjectPayloadBeforeAppInvocation(string payload, bool rejected)
    {
        AppsCallInput? received = null;
        var descriptor = ToolDescriptor.Create<AppsCallInput, string>("apps.call_tool", "apps",
            "Synthetic app tool; no remote app is invoked.", ToolCostClass.Trivial, ToolSideEffect.ExternalSend,
            (input, _) => { received = input; return Task.FromResult("captured"); });
        var host = new SchemaHost(descriptor);
        await using var bridge = new HostToolBridgeBroker(host);
        var arguments = JsonSerializer.SerializeToElement(new
        {
            app = "synthetic-app", tool = "synthetic.read", input = JsonNode.Parse(payload), request = "Read the fixture."
        });

        var result = await bridge.CallAsync(Guid.NewGuid().ToString("N"), "apps_call_tool", arguments, default);

        Assert.Equal(rejected, result.IsError);
        if (rejected)
        {
            Assert.Null(received);
            Assert.False(result.WasDispatched);
            Assert.Equal(0, host.GuardCalls);
        }
        else
        {
            Assert.NotNull(received);
            Assert.Equal("synthetic-app", received.App);
            Assert.Equal("synthetic.read", received.Tool);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(payload), received.Input));
            Assert.True(result.WasDispatched);
            Assert.Equal(1, host.GuardCalls);
        }
    }

    private sealed class SchemaHost(ToolDescriptor tool) : IHostToolBridgeHost
    {
        public int GuardCalls { get; private set; }
        public HostToolProfile? Admit(string conversationId) => HostToolProfile.Full;
        public Task<IReadOnlyList<ToolDescriptor>> ToolsAsync(string conversationId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<ToolDescriptor>>([tool]);
        public Task<ToolGuardDecision> InspectAsync(ToolInvocationRequest request, CancellationToken ct)
        {
            GuardCalls++;
            return Task.FromResult(ToolGuardDecision.Allow());
        }
        public IDisposable BeginCall(string conversationId) => new Scope();
        private sealed class Scope : IDisposable { public void Dispose() { } }
    }
}
