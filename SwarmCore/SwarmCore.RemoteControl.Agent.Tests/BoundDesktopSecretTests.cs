using System.Diagnostics;
using System.Text.Json;
using Moq;

namespace SwarmCore.RemoteControl.Agent.Tests;

public class BoundDesktopSecretTests
{
    private const string Canary = "synthetic-private-value-73519";
    private static readonly DesktopSecretRequirement Requirement = new("fixture-signing-requirement");
    private sealed class Slots : IDesktopSecretSlots
    {
        public int Reads;
        public Action? OnRead;
        public IReadOnlyCollection<string> SlotNames => ["fixture"];
        public DesktopSecretRequirement? GetRequirement(string slot) => slot == "fixture" ? Requirement : null;
        public Task<string?> ResolveAsync(string slot, CancellationToken ct) => throw new Exception("Unbound resolution must never run.");
        public Task<string?> ResolveBoundAsync(string slot, DesktopSecretRequirement requirement, CancellationToken ct)
        {
            Assert.Equal(Requirement, requirement);
            Reads++;
            OnRead?.Invoke();
            return Task.FromResult<string?>(Canary);
        }
    }

    private static (DesktopControlTools Tools, Mock<IDesktopAutomation> Native, Slots Slots) Fixture(bool password = true)
    {
        var native = new Mock<IDesktopAutomation>();
        var window = new WindowInfo(40, "Fixture", "fixture", 50, new(0, 0, 400, 300), false, true, 1);
        var field = new ControlInfo("field", "edit", "Password", null, null, null, true, false, true,
            new(10, 10, 100, 20), 1, [ControlAction.SetValue]) { InstanceId = "instance", IsPassword = password };
        native.Setup(x => x.GetWindow(40)).Returns(window);
        native.Setup(x => x.GetWindows()).Returns([window]);
        native.Setup(x => x.GetControls(40, It.IsAny<ControlQuery>())).Returns([field]);
        native.Setup(x => x.RefreshControl(40, "field")).Returns(field);
        native.Setup(x => x.InspectSecretTarget(40, "field", "instance", Requirement))
            .Returns(new DesktopSecretTarget(40, 50, 60, "field", "instance", Requirement, Stopwatch.GetTimestamp()));
        native.Setup(x => x.DeliverSecret(It.IsAny<DesktopSecretTarget>(), Canary)).Returns(new DesktopSecretDelivery(true, true, "issued-not-verified"));
        var slots = new Slots();
        var session = new RemoteControlSession(native.Object, new RemoteControlSessionOptions { CaptureDirectory = AppContext.BaseDirectory, UserIdleRequired = TimeSpan.Zero });
        return (new DesktopControlTools(session, slots), native, slots);
    }

    [Fact]
    public async Task Delivers_only_through_bound_native_api_and_does_not_claim_authentication()
    {
        var (tools, native, slots) = Fixture();
        var result = await tools.ActAsync(new("Password", "set", "40", Secret: "fixture"));
        Assert.True(result.Ok);
        Assert.True(result.OutcomeUncertain);
        Assert.Equal("issued, not verified", result.Outcome);
        Assert.Equal(1, slots.Reads);
        Assert.DoesNotContain(Canary, JsonSerializer.Serialize(result));
        native.Verify(x => x.DeliverSecret(It.Is<DesktopSecretTarget>(t => t.WindowHandle == 40 && t.InstanceId == "instance" && t.Requirement == Requirement), Canary), Times.Once);
        native.Verify(x => x.TypeText(It.IsAny<string>()), Times.Never);
        native.Verify(x => x.PerformActionOnInstance(It.IsAny<long>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ControlAction>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Raw_or_implicit_destination_cannot_resolve_bound_secret()
    {
        var (tools, native, slots) = Fixture();
        Assert.False((await tools.InputAsync(new("type", Secret: "fixture"))).Ok);
        Assert.False((await tools.ActAsync(new("Password", "set", Secret: "fixture"))).Ok);
        Assert.Equal(0, slots.Reads);
        native.Verify(x => x.DeliverSecret(It.IsAny<DesktopSecretTarget>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Ordinary_field_or_wrong_signed_destination_never_reads_vault()
    {
        var (tools, _, slots) = Fixture(password: false);
        Assert.False((await tools.ActAsync(new("Password", "set", "40", Secret: "fixture"))).Ok);
        Assert.Equal(0, slots.Reads);
        var other = Fixture();
        other.Native.Setup(x => x.InspectSecretTarget(40, "field", "instance", Requirement)).Throws(new Exception("wrong signature"));
        Assert.False((await other.Tools.ActAsync(new("Password", "set", "40", Secret: "fixture"))).Ok);
        Assert.Equal(0, other.Slots.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_refusal_retains_actual_dispatch_evidence(bool dispatched)
    {
        var (tools, native, _) = Fixture();
        native.Setup(x => x.DeliverSecret(It.IsAny<DesktopSecretTarget>(), Canary)).Returns(new DesktopSecretDelivery(false, dispatched, "changed"));
        var result = await tools.ActAsync(new("Password", "set", "40", Secret: "fixture"));
        Assert.False(result.Ok);
        Assert.Equal(dispatched, result.Dispatched);
        Assert.Equal(dispatched, result.OutcomeUncertain);
    }

    [Fact]
    public async Task Cancellation_after_vault_read_prevents_delivery()
    {
        var (tools, native, slots) = Fixture();
        using var cancellation = new CancellationTokenSource();
        slots.OnRead = cancellation.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.ActAsync(new("Password", "set", "40", Secret: "fixture"), cancellation.Token));
        native.Verify(x => x.DeliverSecret(It.IsAny<DesktopSecretTarget>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Vault_exception_cannot_leak_private_text()
    {
        var (tools, _, slots) = Fixture();
        slots.OnRead = () => throw new Exception(Canary);
        var result = await tools.ActAsync(new("Password", "set", "40", Secret: "fixture"));
        Assert.False(result.Dispatched);
        Assert.DoesNotContain(Canary, JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task Unexpected_native_status_is_not_serialized_as_private_text()
    {
        var (tools, native, _) = Fixture();
        native.Setup(x => x.DeliverSecret(It.IsAny<DesktopSecretTarget>(), Canary)).Returns(new DesktopSecretDelivery(false, true, Canary));
        var result = await tools.ActAsync(new("Password", "set", "40", Secret: "fixture"));
        Assert.Equal("secret-delivery-failed", result.Error);
        Assert.DoesNotContain(Canary, JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task Composition_cannot_downgrade_a_bound_slot_to_raw_resolution()
    {
        var (tools, native, slots) = Fixture();
        var composed = tools.WithSlots(new DesktopSecretSlots(new Dictionary<string, string> { ["fixture"] = "other" }));
        Assert.False((await composed.InputAsync(new("type", Secret: "fixture"))).Ok);
        Assert.True((await composed.ActAsync(new("Password", "set", "40", Secret: "fixture"))).Ok);
        Assert.Equal(1, slots.Reads);
        native.Verify(x => x.DeliverSecret(It.IsAny<DesktopSecretTarget>(), Canary), Times.Once);
    }
}
