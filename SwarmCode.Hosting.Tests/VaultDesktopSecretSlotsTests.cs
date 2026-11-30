using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.Hosting.Secrets;
using SwarmCore.Secrets;
using SwarmCore.RemoteControl;
using SwarmCore.RemoteControl.Agent;
using SwarmCore.RemoteControl.Tests;
using System.Text.Json;

namespace SwarmCode.Hosting.Tests;

public class VaultDesktopSecretSlotsTests : TempDirTest
{
    [Fact]
    public async Task Synthetic_vault_value_reaches_fixture_password_field_without_appearing_in_result()
    {
        const string secret = "disposable-test-password-84391";
        var vault = new SqliteSecretVault(Paths.SecretsDbPath,
            new EnvelopeSecretProtector(new NoOpKeyStore(), NullLogger<EnvelopeSecretProtector>.Instance));
        await vault.SetAsync(new SecretWriteRequest { Name = "fixture.password", Value = secret, Kind = SecretKinds.Password });
        var slots = new VaultDesktopSecretSlots(vault, new Dictionary<string, string> { ["password"] = "fixture.password" });
        var desktop = new FakeDesktopAutomation();
        var field = FakeDesktopAutomation.Control("fixture-field", "edit", "Password", new ScreenRect(10, 10, 100, 30),
            actions: [ControlAction.SetValue]) with { IsPassword = true };
        desktop.AddWindow(400, "fixture", "Fixture", foreground: true, controls: [field]);
        var session = new RemoteControlSession(desktop, new RemoteControlSessionOptions
        {
            CaptureDirectory = Path.Combine(Tmp, "captures"), UserIdleRequired = TimeSpan.Zero,
        });
        var result = await new DesktopControlTools(session, slots).ActAsync(new("Password", "set", "400", ControlType: "edit", Secret: "password"));

        Assert.True(result.Ok, result.Error);
        Assert.Contains(desktop.Actions, action => action.Value == secret);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(result));
        Assert.Equal("issued, not verified", result.Outcome);
    }

    [Fact]
    public async Task Resolves_only_the_frozen_explicit_bindings_at_dispatch()
    {
        var vault = new SqliteSecretVault(Paths.SecretsDbPath,
            new EnvelopeSecretProtector(new NoOpKeyStore(), NullLogger<EnvelopeSecretProtector>.Instance));
        await vault.SetAsync(new SecretWriteRequest { Name = "fixture.password", Value = "fixture-first", Kind = SecretKinds.Password });
        await vault.SetAsync(new SecretWriteRequest { Name = "fixture.other", Value = "fixture-other" });
        var bindings = new Dictionary<string, string> { ["password"] = "fixture.password" };
        var slots = new VaultDesktopSecretSlots(vault, bindings);
        bindings["password"] = "fixture.other";
        bindings["other"] = "fixture.other";

        Assert.Equal(new[] { "password" }, slots.SlotNames);
        Assert.Null(await slots.ResolveAsync("other", default));
        Assert.Null(await slots.ResolveAsync("fixture.other", default));
        Assert.Equal("fixture-first", await slots.ResolveAsync("password", default));
        await vault.SetAsync(new SecretWriteRequest { Name = "fixture.password", Value = "fixture-replaced", Kind = SecretKinds.Password });
        Assert.Equal("fixture-replaced", await slots.ResolveAsync("password", default));
        await vault.DeleteAsync("fixture.password");
        Assert.Null(await slots.ResolveAsync("password", default));
    }

    [Fact]
    public void Rejects_noncanonical_vault_names()
    {
        var vault = new SqliteSecretVault(Paths.SecretsDbPath,
            new EnvelopeSecretProtector(new NoOpKeyStore(), NullLogger<EnvelopeSecretProtector>.Instance));
        Assert.Throws<ArgumentException>(() => new VaultDesktopSecretSlots(vault,
            new Dictionary<string, string> { ["password"] = "Fixture Password" }));
    }
}
