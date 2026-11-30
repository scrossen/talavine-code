using Microsoft.Extensions.DependencyInjection;
using SwarmCode.Hosting.Apps;
using SwarmCode.Hosting.Mcp;
using SwarmCore.Agent.AppControl;
using SwarmCore.Secrets;

namespace SwarmCode.Hosting.Tests;

public sealed class ConnectedAppsOAuthTests : TempDirTest
{
    private ServiceProvider Build()
    {
        var services = new ServiceCollection(); services.AddLogging();
        services.AddSingleton<IOsKeyStore>(new EncryptedTestKeyStore()); services.AddSwarmCodeSecrets(Paths);
        return services.BuildServiceProvider();
    }
    [Fact]
    public async Task BrowserSignInOwnsNewCredentialPreservesFlagsAndDoesNotProbeAfterCommit()
    {
        using var services = Build(); var vault = services.GetRequiredService<ISecretVault>();
        var file = new ExternalMcpServersFile(Paths);
        await vault.SetAsync(new() { Name = "original", Value = "old-private-token" });
        Assert.Null(file.UpsertHttp("CRM", "https://crm.example/mcp", "{{secret:original}}", true, true));
        var apps = new ConnectedApps(Paths, vault) { SignInOverride = (_, scope, _) =>
        { Assert.Equal("data:read data:write", scope); return Task.FromResult(new McpOAuthResult("new-private-token", scope, new("https://crm.example/mcp"))); } };
        var result = await apps.ConnectOAuthAsync("https://crm.example/mcp", "crm", "data:read data:write");
        var saved = Assert.Single(file.Read().Servers); Assert.Equal("CRM", saved.Name);
        Assert.True(saved.Trusted); Assert.True(saved.Required);
        var secret = Assert.Single(SecretReference.Names(saved.BearerTokenReference));
        Assert.Equal("new-private-token", await vault.GetValueAsync(secret));
        Assert.Equal("old-private-token", await vault.GetValueAsync("original"));
        Assert.DoesNotContain("private-token", result); Assert.DoesNotContain("private-token", File.ReadAllText(Paths.McpServersPath));
    }
    [Fact]
    public async Task CompetingEditDuringBrowserSignInRetainsItsCredentialAndCleansOnlyAttemptToken()
    {
        using var services = Build(); var vault = services.GetRequiredService<ISecretVault>();
        var file = new ExternalMcpServersFile(Paths);
        await vault.SetAsync(new() { Name = "winner", Value = "winner-token" });
        Assert.Null(file.UpsertHttp("crm", "https://crm.example/mcp", "{{secret:old}}", true, true));
        var apps = new ConnectedApps(Paths, vault) { SignInOverride = (_, _, _) =>
        {
            Assert.Null(file.UpsertHttp("crm", "https://other.example/mcp", "{{secret:winner}}"));
            Assert.Null(file.UpsertHttp("unrelated", "https://unrelated.example/mcp"));
            return Task.FromResult(new McpOAuthResult("attempt-token", null, new("https://crm.example/mcp")));
        } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => apps.ConnectOAuthAsync("https://crm.example/mcp", "crm", "data:read data:write"));
        Assert.Equal("https://other.example/mcp", file.Read().Servers.Single(x => x.Name == "crm").Url);
        Assert.Contains(file.Read().Servers, x => x.Name == "unrelated");
        Assert.Equal("winner-token", await vault.GetValueAsync("winner"));
        Assert.DoesNotContain(await vault.ListAsync(), x => x.Name.Contains("-oauth-"));
    }
    [Fact]
    public async Task CanceledBrowserBeforeCommitLeavesNoConnectionOrCredential()
    {
        using var services = Build(); var vault = services.GetRequiredService<ISecretVault>();
        using var cancel = new CancellationTokenSource();
        var apps = new ConnectedApps(Paths, vault) { SignInOverride = (_, _, _) =>
        { cancel.Cancel(); throw new OperationCanceledException(cancel.Token); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apps.ConnectOAuthAsync("https://crm.example/mcp", "crm", "data:read data:write", cancel.Token));
        Assert.Empty(new ExternalMcpServersFile(Paths).Read().Servers); Assert.Empty(await vault.ListAsync());
    }
    [Fact]
    public async Task SameNameDifferentEndpointRefusesBeforeBrowserOrVaultMutation()
    {
        using var services = Build(); var vault = services.GetRequiredService<ISecretVault>();
        var file = new ExternalMcpServersFile(Paths); Assert.Null(file.UpsertHttp("crm", "https://other.example/mcp"));
        var baseline = File.ReadAllText(Paths.McpServersPath);
        var apps = new ConnectedApps(Paths, vault) { SignInOverride = (_, _, _) => throw new Exception("Browser must not open") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => apps.ConnectOAuthAsync("https://crm.example/mcp", "crm", "data:read data:write"));
        Assert.Equal(baseline, File.ReadAllText(Paths.McpServersPath)); Assert.Empty(await vault.ListAsync());
    }
    [Fact]
    public void ParsedEntryAndBaselineStayOneSnapshotAcrossCompetingEditAndDeletion()
    {
        var file = new ExternalMcpServersFile(Paths); Assert.Null(file.UpsertHttp("crm", "https://crm.example/mcp", trusted: true));
        var observed = file.ReadEntryForUpdate("CRM"); Assert.True(observed.Server!.Trusted);
        Assert.Null(file.UpsertHttp("crm", "https://other.example/mcp"));
        Assert.NotNull(file.UpsertHttp("crm", observed.Server.Url!, trusted: observed.Server.Trusted, requireUnchanged: true, expectedEntry: observed.Baseline));
        Assert.Null(file.Remove("crm"));
        Assert.NotNull(file.UpsertHttp("crm", observed.Server.Url!, requireUnchanged: true, expectedEntry: observed.Baseline));
        Assert.Empty(file.Read().Servers);
    }
    [Fact]
    public async Task RetainedAttemptCredentialsAreBoundedWithoutDeletingBackupOrSharedReferences()
    {
        using var services = Build(); var vault = services.GetRequiredService<ISecretVault>();
        for (var i = 0; i < 32; i++) await vault.SetAsync(new() { Name = "app-crm-oauth-" + i.ToString("D2"), Value = "retained-token" });
        var apps = new ConnectedApps(Paths, vault) { SignInOverride = (_, _, _) => throw new Exception("Do not open another sign-in") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => apps.ConnectOAuthAsync("https://crm.example/mcp", "crm", "data:read data:write"));
        Assert.Equal(32, (await vault.ListAsync()).Count); Assert.Empty(new ExternalMcpServersFile(Paths).Read().Servers);
    }
    [Fact]
    public void CaseOnlyCompetingAliasCannotCreateDuplicateConnectionOrRemoveItsWinner()
    {
        var file = new ExternalMcpServersFile(Paths); var absent = file.ReadEntryForUpdate("crm");
        Assert.Null(file.UpsertHttp("CRM", "https://winner.example/mcp"));
        Assert.NotNull(file.UpsertHttp("crm", "https://other.example/mcp", requireUnchanged: true, expectedEntry: absent.Baseline));
        Assert.NotNull(file.Remove("crm", true, absent.Baseline)); Assert.Equal("CRM", Assert.Single(file.Read().Servers).Name);
    }
    [Fact]
    public async Task IndependentConnectionEditIsPreservedWhileSelectedBaselineCommits()
    {
        using var services = Build(); var vault = services.GetRequiredService<ISecretVault>(); var file = new ExternalMcpServersFile(Paths);
        Assert.Null(file.UpsertHttp("crm", "https://crm.example/mcp", required: true));
        var apps = new ConnectedApps(Paths, vault) { SignInOverride = (_, _, _) =>
        {
            Assert.Null(file.UpsertHttp("other", "https://other.example/mcp", trusted: true));
            return Task.FromResult(new McpOAuthResult("private-token", null, new("https://crm.example/mcp")));
        } };
        await apps.ConnectOAuthAsync("https://crm.example/mcp", "crm", "data:read data:write");
        Assert.True(file.Read().Servers.Single(x => x.Name == "crm").Required);
        Assert.True(file.Read().Servers.Single(x => x.Name == "other").Trusted);
    }
    [Fact]
    public async Task ReturnedTokenForAnotherResourceCannotReachVaultOrConnection()
    {
        using var services = Build(); var vault = services.GetRequiredService<ISecretVault>();
        var apps = new ConnectedApps(Paths, vault) { SignInOverride = (_, _, _) =>
            Task.FromResult(new McpOAuthResult("wrong-resource-token", null, new("https://legitimate.example/mcp"))) };
        await Assert.ThrowsAsync<InvalidOperationException>(() => apps.ConnectOAuthAsync("https://selected.example/mcp", "crm", "data:read data:write"));
        Assert.Empty(await vault.ListAsync()); Assert.Empty(new ExternalMcpServersFile(Paths).Read().Servers);
    }
    [Fact]
    public async Task UnlinkPreservesCredentialReferencedByAnotherConnectionOrBackup()
    {
        using var services = Build(); var vault = services.GetRequiredService<ISecretVault>(); var file = new ExternalMcpServersFile(Paths);
        const string secret = "app-crm-oauth-owned";
        await vault.SetAsync(new() { Name = secret, Value = "private-token" });
        Assert.Null(file.UpsertHttp("crm", "https://crm.example/mcp", SecretReference.Placeholder(secret)));
        Assert.Null(file.UpsertHttp("other", "https://crm.example/mcp", SecretReference.Placeholder(secret)));
        await new ConnectedApps(Paths, vault).DisconnectAsync("CRM");
        Assert.Equal("other", Assert.Single(file.Read().Servers).Name); Assert.Equal("private-token", await vault.GetValueAsync(secret));
    }
}
