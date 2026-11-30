using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.Hosting.Secrets;
using SwarmCore.RemoteControl;
using SwarmCore.RemoteControl.Agent;
using SwarmCore.Secrets;

namespace SwarmCode.Hosting.Tests;

public class MacAuthorizationSecretSlotsTests : TempDirTest
{
    // Test-only keystore. Production composition always requires the OS Keychain implementation.
    private sealed class FixtureKeyStore : IOsKeyStore
    {
        public bool IsAvailable => true;
        public string ProviderId => "fixture";
        public byte[] WrapKey(byte[] key) => key.ToArray();
        public byte[] UnwrapKey(byte[] key) => key.ToArray();
    }

    private SqliteSecretVault Vault(bool encrypted = true) => new(Paths.SecretsDbPath,
        new EnvelopeSecretProtector(encrypted ? new FixtureKeyStore() : new NoOpKeyStore(), NullLogger<EnvelopeSecretProtector>.Instance));

    [Fact]
    public async Task Correct_local_encrypted_login_is_only_available_through_its_bound_requirement()
    {
        var vault = Vault();
        await vault.SetAsync(new SecretWriteRequest { Name = MacAuthorizationSecretSlots.VaultName,
            Value = "synthetic-local-password", Kind = SecretKinds.Password, Site = MacAuthorizationSecretSlots.LocalAccountSite, Username = Environment.UserName });
        IDesktopSecretSlots slots = new MacAuthorizationSecretSlots(vault);
        Assert.Null(await slots.ResolveAsync(MacAuthorizationSecretSlots.Slot, default));
        Assert.Null(await slots.ResolveBoundAsync(MacAuthorizationSecretSlots.Slot, new("identifier \"fixture\""), default));
        Assert.Equal("synthetic-local-password", await slots.ResolveBoundAsync(MacAuthorizationSecretSlots.Slot, MacAuthorizationSecretSlots.Destination, default));
        await vault.DeleteAsync(MacAuthorizationSecretSlots.VaultName);
        Assert.Null(await slots.ResolveBoundAsync(MacAuthorizationSecretSlots.Slot, MacAuthorizationSecretSlots.Destination, default));
    }

    [Theory]
    [InlineData("site", true)]
    [InlineData("user", true)]
    [InlineData("kind", true)]
    [InlineData("none", false)]
    public async Task Foreign_account_scope_kind_or_unencrypted_entry_is_refused(string wrong, bool encrypted)
    {
        var vault = Vault(encrypted);
        await vault.SetAsync(new SecretWriteRequest { Name = MacAuthorizationSecretSlots.VaultName,
            Value = "synthetic-local-password", Kind = wrong == "kind" ? SecretKinds.Token : SecretKinds.Password,
            Site = wrong == "site" ? "macos-local://foreign/user" : MacAuthorizationSecretSlots.LocalAccountSite,
            Username = wrong == "user" ? "different-fixture-user" : Environment.UserName });
        var slots = new MacAuthorizationSecretSlots(vault);
        Assert.Null(await slots.ResolveBoundAsync(MacAuthorizationSecretSlots.Slot, MacAuthorizationSecretSlots.Destination, default));
    }

    [Fact]
    public void Shared_Code_and_Goals_workspace_composer_registers_the_bound_provider()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSwarmCodeHost(new SwarmCodeHostOptions { RepositoryRoot = Tmp, DataPaths = Paths,
            ConfigureServices = s => s.AddSingleton<ISecretVault>(Vault()) });
        using var provider = services.BuildServiceProvider();
        Assert.IsType<MacAuthorizationSecretSlots>(provider.GetRequiredService<IDesktopSecretSlots>());
    }
}
