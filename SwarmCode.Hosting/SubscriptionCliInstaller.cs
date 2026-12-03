using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting.Services;

namespace SwarmCode.Hosting;

/// <summary>Live status of one installable subscription coding CLI.</summary>
public sealed record SubscriptionCliEntry(
    SubscriptionCliLaneDescriptor Descriptor,
    SubscriptionCliStatus Status)
{
    public bool IsInstalled => Status.Stage is SubscriptionCliStage.Ready
        or SubscriptionCliStage.NotAuthenticated
        or SubscriptionCliStage.ProbeUnavailable;

    public bool IsReady => Status.Stage == SubscriptionCliStage.Ready;
    public bool NeedsLogin => Status.Stage == SubscriptionCliStage.NotAuthenticated;
}

/// <summary>Outcome of installing or verifying a subscription coding CLI.</summary>
public sealed record SubscriptionCliInstallOutcome(
    bool Succeeded,
    bool AlreadyInstalled,
    SubscriptionCliLaneDescriptor Descriptor,
    SubscriptionCliStatus Status,
    string? ErrorSummary)
{
    public bool NeedsLogin => Status.Stage == SubscriptionCliStage.NotAuthenticated;
    public bool IsReady => Status.Stage == SubscriptionCliStage.Ready;
}

/// <summary>
/// Coordinates detecting, installing, and launching sign-in for subscription coding CLIs
/// (Claude Code, Codex, Gemini CLI, Grok Build CLI) and immediately refreshes the host's
/// coding lanes after a successful install so the new lane can be used without restarting.
/// </summary>
public sealed class SubscriptionCliInstaller(
    ISubscriptionCliSetupService setup,
    OllamaCodingLaneSource? laneSource = null,
    Func<string, bool>? isCliInstalled = null)
{
    private readonly Func<string, bool> _isCliInstalled = isCliInstalled ?? CodingLaneDiscovery.IsCliInstalled;

    /// <summary>Detects all built-in subscription coding CLIs without blocking a UI dispatcher.</summary>
    public async Task<IReadOnlyList<SubscriptionCliEntry>> GetStatusesAsync(CancellationToken ct = default)
    {
        var results = new List<SubscriptionCliEntry>(CodingLaneDiscovery.SubscriptionCliLanes.Count);
        foreach (var descriptor in CodingLaneDiscovery.SubscriptionCliLanes)
        {
            ct.ThrowIfCancellationRequested();
            var status = await setup.DetectAsync(descriptor.ProviderName, ct).ConfigureAwait(false);
            results.Add(new SubscriptionCliEntry(descriptor, status));
        }
        return results;
    }

    /// <summary>Installs the named CLI (by lane, provider, command, or alias) and refreshes discovered lanes.</summary>
    public async Task<SubscriptionCliInstallOutcome> InstallAsync(
        string nameOrAlias,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!CodingLaneDiscovery.TryResolveSubscriptionCli(nameOrAlias, out var descriptor))
            throw new ArgumentException($"Unknown subscription CLI '{nameOrAlias}'. Choose claude, codex, gemini-cli, or grok-build.", nameof(nameOrAlias));

        var result = await setup.InstallAsync(descriptor.ProviderName, progress, ct).ConfigureAwait(false);
        if (result.Succeeded && laneSource is not null)
        {
            try { await laneSource.RefreshAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* lane refresh failure must not hide a completed CLI install */ }
        }
        return new SubscriptionCliInstallOutcome(
            result.Succeeded,
            AlreadyInstalled: false,
            descriptor,
            result.Status,
            result.ErrorSummary);
    }

    /// <summary>
    /// Ensures the CLI behind <paramref name="nameOrAlias"/> is installed. When already installed,
    /// detects its current status and refreshes lanes without reinstalling; otherwise installs it directly.
    /// </summary>
    public async Task<SubscriptionCliInstallOutcome> EnsureInstalledAsync(
        string nameOrAlias,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!CodingLaneDiscovery.TryResolveSubscriptionCli(nameOrAlias, out var descriptor))
            throw new ArgumentException($"Unknown subscription CLI '{nameOrAlias}'. Choose claude, codex, gemini-cli, or grok-build.", nameof(nameOrAlias));

        if (_isCliInstalled(descriptor.ProviderName))
        {
            var status = await setup.DetectAsync(descriptor.ProviderName, ct).ConfigureAwait(false);
            if (laneSource is not null)
            {
                try { await laneSource.RefreshAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }
            return new SubscriptionCliInstallOutcome(true, AlreadyInstalled: true, descriptor, status, null);
        }

        return await InstallAsync(nameOrAlias, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Launches the CLI's supported sign-in flow.</summary>
    public Task<bool> StartLoginAsync(string nameOrAlias, CancellationToken ct = default)
    {
        if (!CodingLaneDiscovery.TryResolveSubscriptionCli(nameOrAlias, out var descriptor))
            throw new ArgumentException($"Unknown subscription CLI '{nameOrAlias}'. Choose claude, codex, gemini-cli, or grok-build.", nameof(nameOrAlias));

        return setup.StartLoginAsync(descriptor.ProviderName, ct);
    }
}
