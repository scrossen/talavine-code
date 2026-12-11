using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SwarmCore.Abstractions.Hosting;
using SwarmCore.Diagnostics.Coordination;
using SwarmCore.Diagnostics.Resilience;

namespace SwarmCore.Diagnostics.LogStorms;

/// <summary>
/// Hosts <see cref="LogStormRepairCoordinator"/> for the lifetime of the app.
/// Everything app-specific arrives through <see cref="ILogStormRepairRuntime"/>,
/// which the host registers; register the rest with
/// <c>services.AddLogStormSupervision()</c>.
/// </summary>
public sealed class LogStormSupervisorService : BackgroundService
{
    private readonly ILogStormDetector _detector;
    private readonly ILogStormRepairRuntime _runtime;
    private readonly IInvestigationClaims _claims;
    private readonly IErrorEventBus? _errorBus;
    private readonly ILogger<LogStormSupervisorService> _logger;
    private readonly LogStormRepairOptions _options;

    public LogStormSupervisorService(
        ILogStormDetector detector,
        ILogStormRepairRuntime runtime,
        IInvestigationClaims claims,
        ILogger<LogStormSupervisorService> logger,
        IErrorEventBus? errorBus = null,
        LogStormRepairOptions? options = null)
    {
        _detector = detector;
        _runtime = runtime;
        _claims = claims;
        _logger = logger;
        _errorBus = errorBus;
        _options = options ?? LogStormRepairOptions.Default;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Storms that begin during startup are still counted by the detector;
        // the delay only defers the first repair until the host is warm.
        try
        {
            await Task.Delay(
                BackgroundStartupDelay.Resolve(_options.StartupDelay, TimeSpan.FromSeconds(2)),
                stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var coordinator = new LogStormRepairCoordinator(
            _detector,
            _runtime,
            _claims,
            _errorBus,
            _options,
            _logger);

        _logger.LogInformation(
            "Log-storm supervisor active: threshold {Threshold} repeats per {Window}s, repair cooldown {Cooldown} min",
            _detector.Options.Threshold,
            _detector.Options.Window.TotalSeconds,
            _options.GlobalCooldown.TotalMinutes);

        try
        {
            await Task.WhenAll(
                coordinator.RunAsync(stoppingToken),
                coordinator.RunSweepLoopAsync(stoppingToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
