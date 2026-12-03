using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SwarmCode.Hosting;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.Services;
using Xunit;

namespace SwarmCode.Hosting.Tests;

public sealed class SubscriptionCliInstallerTests
{
    [Fact]
    public async Task EnsureInstalledAsync_installs_missing_cli_and_exposes_lanes_immediately()
    {
        var installed = false;
        var setup = new FakeSetupService
        {
            OnInstall = (provider, progress) =>
            {
                Assert.Equal(SubscriptionCliCatalog.GrokCliProvider, provider);
                progress?.Report("Installing @xai-official/grok...");
                installed = true;
                return new SubscriptionCliInstallResult(
                    true,
                    null,
                    new SubscriptionCliStatus(provider, SubscriptionCliStage.NotAuthenticated, @"C:\npm\grok.cmd", "grok 1.0.98", "Run grok login"));
            }
        };

        var installer = new SubscriptionCliInstaller(setup, laneSource: null, isCliInstalled: _ => installed);
        var log = new List<string>();
        var progress = new SyncProgress<string>(log.Add);

        var outcome = await installer.EnsureInstalledAsync("grok-build", progress);

        Assert.True(outcome.Succeeded);
        Assert.False(outcome.AlreadyInstalled);
        Assert.True(outcome.NeedsLogin);
        Assert.Equal("grok-build", outcome.Descriptor.NativeLaneName);
        Assert.Equal("@xai-official/grok", outcome.Descriptor.NpmPackage);
        Assert.Contains("Installing @xai-official/grok...", log);

        // Second call sees it already installed and skips reinstalling.
        setup.InstallCalls = 0;
        var second = await installer.EnsureInstalledAsync("grok", progress);
        Assert.True(second.Succeeded);
        Assert.True(second.AlreadyInstalled);
        Assert.Equal(0, setup.InstallCalls);
    }

    [Fact]
    public async Task MergeInstalledCliLanes_adds_newly_installed_cli_when_auto_seeded_and_preserves_custom_lanes()
    {
        var initial = CodingLaneDiscovery.NativeLanes(p => p == SubscriptionCliCatalog.ClaudeCodeProvider)
            .Concat(CodingLaneDiscovery.ToolLoopFallbackLanes(p => p == SubscriptionCliCatalog.ClaudeCodeProvider))
            .ToArray();
        Assert.DoesNotContain(initial, l => l.Name == "grok-build");

        var afterInstall = CodingLaneDiscovery.MergeInstalledCliLanes(
            initial,
            autoSeeded: true,
            cliInstalled: p => p is SubscriptionCliCatalog.ClaudeCodeProvider or SubscriptionCliCatalog.GrokCliProvider);
        Assert.Contains(afterInstall, l => l.Name == "grok-build" && l.Priority == 3);
        Assert.Contains(afterInstall, l => l.Name == "grok-tools" && l.Priority == 93);

        // Custom user-configured lanes must never be altered by discovery merges.
        var customOnly = CodingLaneDiscovery.MergeInstalledCliLanes(
            initial,
            autoSeeded: false,
            cliInstalled: _ => true);
        Assert.Equal(initial.Select(l => l.Name), customOnly.Select(l => l.Name));
    }

    [Fact]
    public async Task InstallAsync_and_StartLoginAsync_validate_names_and_propagate_failures()
    {
        var setup = new FakeSetupService
        {
            OnInstall = (provider, _) => new SubscriptionCliInstallResult(
                false,
                "Node.js / npm is required.",
                new SubscriptionCliStatus(provider, SubscriptionCliStage.NotInstalled, null, null, "npm missing")),
            LoginStarted = true,
        };
        var installer = new SubscriptionCliInstaller(setup, isCliInstalled: _ => false);

        await Assert.ThrowsAsync<ArgumentException>(() => installer.InstallAsync("not-a-cli"));
        var failed = await installer.InstallAsync("grok-build");
        Assert.False(failed.Succeeded);
        Assert.Contains("npm", failed.ErrorSummary, StringComparison.OrdinalIgnoreCase);

        Assert.True(await installer.StartLoginAsync("grok"));
        Assert.Equal(SubscriptionCliCatalog.GrokCliProvider, setup.LastLoginProvider);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class FakeSetupService : ISubscriptionCliSetupService
    {
        public int InstallCalls { get; set; }
        public string? LastLoginProvider { get; private set; }
        public bool LoginStarted { get; set; }
        public Func<string, IProgress<string>?, SubscriptionCliInstallResult>? OnInstall { get; set; }

        public Task<SubscriptionCliStatus> DetectAsync(string providerName, CancellationToken ct = default)
            => Task.FromResult(new SubscriptionCliStatus(providerName, SubscriptionCliStage.NotAuthenticated, @"C:\npm\grok.cmd", "grok 1.0.98", null));

        public Task<SubscriptionCliInstallResult> InstallAsync(string providerName, IProgress<string>? progress = null, CancellationToken ct = default)
        {
            InstallCalls++;
            return Task.FromResult(OnInstall!(providerName, progress));
        }

        public Task<bool> StartLoginAsync(string providerName, CancellationToken ct = default)
        {
            LastLoginProvider = providerName;
            return Task.FromResult(LoginStarted);
        }
    }
}
