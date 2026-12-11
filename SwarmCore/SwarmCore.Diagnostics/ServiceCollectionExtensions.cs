using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SwarmCore.Diagnostics.Coordination;
using SwarmCore.Diagnostics.LogStorms;
using SwarmCore.Diagnostics.Resilience;

namespace SwarmCore.Diagnostics;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the app-agnostic diagnostics core: error event bus, resilience
    /// policy, agent health monitor, investigation claims, and a log-storm
    /// detector (unless the host already registered one it feeds from its
    /// logger pipeline). Idempotent.
    /// </summary>
    public static IServiceCollection AddSwarmCoreDiagnostics(this IServiceCollection services)
    {
        services.TryAddSingleton<IErrorEventBus, ErrorEventBus>();
        services.TryAddSingleton<IResiliencePolicy, ResiliencePolicyService>();
        services.TryAddSingleton<IAgentHealthMonitor, AgentHealthMonitorService>();
        services.TryAddSingleton<IInvestigationClaims, InvestigationClaimCoordinator>();
        services.TryAddSingleton<ILogStormDetector>(_ => new LogStormDetector());
        return services;
    }

    /// <summary>
    /// Adds the storm supervisor. The host must register an
    /// <see cref="ILogStormRepairRuntime"/> first; without one the supervisor is not
    /// added (detection and suppression from <see cref="AddSwarmCoreDiagnostics"/>
    /// still are). Idempotent: the hosted service is added at most once.
    /// </summary>
    public static IServiceCollection AddLogStormSupervision(
        this IServiceCollection services,
        LogStormRepairOptions? options = null)
    {
        services.AddSwarmCoreDiagnostics();
        if (!services.Any(d => d.ServiceType == typeof(ILogStormRepairRuntime)))
        {
            return services;
        }

        if (options is not null)
        {
            services.TryAddSingleton(options);
        }

        // AddHostedService uses TryAddEnumerable, so a second call adds no second supervisor.
        services.AddHostedService<LogStormSupervisorService>();
        return services;
    }
}
