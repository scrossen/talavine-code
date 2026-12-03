using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Agent.Catalog;
using SwarmCore.Coding;
using SwarmCore.Coding.Context;

namespace SwarmCode.Hosting.Context;

/// <summary>
/// Host availability switch for the shared Coding Context Engine.
/// Precedence: explicit CLI/experiment override (<c>Coding:ContextEngine:Override</c>),
/// then the person's live desktop toggle (<see cref="AppPreferences.ContextEngineEnabled"/>).
/// </summary>
public sealed class SwarmCodeContextEngineAvailability(
    AppPreferencesStore? preferences,
    IConfiguration? configuration = null) : ICodingContextEngineAvailability
{
    public const string OverrideKey = "Coding:ContextEngine:Override";

    public ValueTask<bool> IsEnabledAsync(CancellationToken ct = default)
    {
        var rawOverride = configuration?[OverrideKey];
        if (bool.TryParse(rawOverride, out var forced))
            return ValueTask.FromResult(forced);

        return ValueTask.FromResult(preferences?.Current.ContextEngineEnabled ?? true);
    }
}

/// <summary>Publishes the read-only <c>context.search</c> tool on the host capability catalog.</summary>
public sealed class SwarmCodeContextToolRegistration(
    ICapabilityCatalog catalog,
    ICodingContextPackEngine engine,
    IOptions<CodingOptions> options,
    ICodingContextEngineAvailability availability,
    ActiveCodingWorkspaces activeWorkspaces,
    CodingContextTurnOverrides? turnOverrides = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var descriptor = CodingContextTools.CreateSearchTool(
            engine,
            workspaceRoot: () =>
            {
                var turn = SwarmCore.Agent.Runtime.AsyncLocalCurrentTurnContextAccessor.Ambient;
                if (turn is not null && activeWorkspaces.Get(turn.ConversationId) is { } active)
                    return active.FullRoot;
                if (!string.IsNullOrWhiteSpace(turn?.WorkspaceRoot))
                    return turn.WorkspaceRoot;
                return options.Value.RepositoryRoot;
            },
            options: () => options.Value,
            availability: availability,
            turnOverrides: turnOverrides);
        catalog.Register(descriptor);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class SwarmCodeContextEngineExtensions
{
    /// <summary>
    /// Wires the shared SwarmCore Coding Context Engine into a SwarmCode host:
    /// live On/Off availability backed by <see cref="AppPreferences.ContextEngineEnabled"/>,
    /// the <c>context.search</c> tool, and per-turn injection on both API and native lanes.
    /// Call before <c>AddSwarmCoreCoding</c> so the host availability provider wins over the default.
    /// </summary>
    public static IServiceCollection AddSwarmCodeContextEngine(this IServiceCollection services)
    {
        services.TryAddSingleton<ICodingContextEngineAvailability>(sp =>
            new SwarmCodeContextEngineAvailability(
                sp.GetService<AppPreferencesStore>(),
                sp.GetService<IConfiguration>()));
        services.AddHostedService<SwarmCodeContextToolRegistration>();
        services.PostConfigure<CodingOptions>(coding =>
        {
            AddName(coding.AdditionalInjectorNames, CodingContextEngineInjector.InjectorName);
            AddName(coding.NativeLaneInjectorNames, CodingContextEngineInjector.InjectorName);
        });
        return services;
    }

    private static void AddName(List<string> names, string name)
    {
        if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
    }
}
