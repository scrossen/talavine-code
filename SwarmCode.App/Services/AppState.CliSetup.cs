using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCode.Hosting;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.LlmRouting.Services;

namespace SwarmCode.App.Services;

public sealed partial class AppState
{
    private SubscriptionCliInstaller? _fallbackCliInstaller;

    /// <summary>Test seam so component tests can exercise CLI detection/install without spawning npm.</summary>
    internal SubscriptionCliInstaller? SubscriptionCliInstallerOverride { get; set; }

    private SubscriptionCliInstaller ResolveCliInstaller()
    {
        if (SubscriptionCliInstallerOverride is { } custom) return custom;
        if (Workspace?.Services.GetService<SubscriptionCliInstaller>() is { } workspaceInstaller)
            return workspaceInstaller;
        return _fallbackCliInstaller ??= new SubscriptionCliInstaller(
            new SubscriptionCliSetupService(
                _secretServices.GetRequiredService<ILoggerFactory>().CreateLogger<SubscriptionCliSetupService>(),
                Options.Create(new SubscriptionCliProviderOptions())));
    }

    public Task<IReadOnlyList<SubscriptionCliEntry>> GetSubscriptionCliStatusesAsync(CancellationToken ct = default)
        => Task.Run(() => ResolveCliInstaller().GetStatusesAsync(ct), ct);

    public async Task<SubscriptionCliInstallOutcome> InstallSubscriptionCliAsync(
        string nameOrAlias,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var outcome = await Task.Run(() => ResolveCliInstaller().EnsureInstalledAsync(nameOrAlias, progress, ct), ct)
            .ConfigureAwait(false);
        if (outcome.Succeeded)
        {
            NotifySetupChanged();
            if (Workspace is not null)
                await ReloadWorkspaceAsync(ct).ConfigureAwait(false);
        }
        return outcome;
    }

    public Task<bool> StartSubscriptionCliLoginAsync(string nameOrAlias, CancellationToken ct = default)
        => Task.Run(() => ResolveCliInstaller().StartLoginAsync(nameOrAlias, ct), ct);
}
