using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding;
using SwarmCore.Coding.Actions;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.Missions;

namespace SwarmCode.Hosting.Actions;

/// <summary>
/// Bridges action background launches (<c>background: true</c> steps and <c>ctx.RunBackgroundAsync</c>)
/// to the active workspace's <see cref="BackgroundShellManager"/> so long-running apps keep process-tree containment
/// and appear with Stop controls.
/// </summary>
public sealed class SwarmCodeActionBackgroundStarter(Func<BackgroundShellManager?> resolveManager) : ICodingActionProcessBackgroundStarter
{
    public async Task<CodingActionBackgroundStartResult> StartAsync(
        string ownerId,
        string name,
        string command,
        string workingDirectory,
        bool replaceExisting,
        CancellationToken ct = default)
    {
        var manager = resolveManager()
            ?? throw new InvalidOperationException("Open a workspace before starting a background action.");

        StopExistingIfRequested(manager, ownerId, name, replaceExisting);
        var info = await manager.StartAsync(ownerId, command, workingDirectory, name, ct).ConfigureAwait(false);
        return new CodingActionBackgroundStartResult(info.Id, info.Name, info.WorkingDirectory);
    }

    public async Task<CodingActionBackgroundStartResult> StartProcessAsync(
        string ownerId,
        string name,
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        bool replaceExisting,
        IReadOnlySet<string>? allowedSecrets = null,
        CancellationToken ct = default)
    {
        var manager = resolveManager()
            ?? throw new InvalidOperationException("Open a workspace before starting a background action.");

        StopExistingIfRequested(manager, ownerId, name, replaceExisting);
        var info = await manager.StartProcessAsync(ownerId, executable, arguments, workingDirectory, name, allowedSecrets, ct).ConfigureAwait(false);
        return new CodingActionBackgroundStartResult(info.Id, info.Name, info.WorkingDirectory);
    }

    private static void StopExistingIfRequested(BackgroundShellManager manager, string ownerId, string name, bool replaceExisting)
    {
        if (!replaceExisting) return;
        foreach (var existing in manager.List(ownerId))
        {
            if (existing.IsRunning && string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                manager.Stop(ownerId, existing.Id);
            }
        }
    }

    public Task<bool> StopAsync(string ownerId, string shellId, CancellationToken ct = default)
    {
        var manager = resolveManager();
        if (manager is null) return Task.FromResult(false);
        var stopped = manager.Stop(ownerId, shellId);
        return Task.FromResult(stopped is not null);
    }

    public bool IsRunning(string ownerId, string shellId)
    {
        var manager = resolveManager();
        if (manager is null) return false;
        return manager.List(ownerId).Any(s => s.Id == shellId && s.IsRunning);
    }
}

/// <summary>
/// Bridges opt-in <c>ctx.AskAiAsync</c> calls from C# Actions to <see cref="ILlmRouter"/>.
/// Model selection follows user rules strictly:
/// 1) Explicit model/lane specified on the Action definition (if the user asked for one when creating it)
/// 2) Current session's selected lane and model
/// 3) Host default lane/model.
/// </summary>
public sealed class SwarmCodeActionLlmCallback(Func<IServiceProvider?> resolveWorkspaceServices) : ICodingActionLlmCallback
{
    public async Task<string> CompleteAsync(CodingActionLlmRequest request, CancellationToken ct = default)
    {
        var rootServices = resolveWorkspaceServices()
            ?? throw new InvalidOperationException("No AI workspace is available to handle this action's AI step.");

        using var scope = rootServices.CreateScope();
        var sp = scope.ServiceProvider;
        var router = sp.GetRequiredService<ILlmRouter>();
        var laneSource = sp.GetService<ICodingLaneSource>();
        var laneSet = laneSource?.GetLanes() ?? CodingLaneSet.Empty;
        var lanes = laneSet.Lanes;

        // Priority 1: Action explicit override; Priority 2: Session selected route; Priority 3: Default lane.
        var wantedLane = request.ActionOverride?.Lane ?? request.SessionLane ?? laneSet.DefaultLane;
        var wantedProvider = NormalizeRouterProvider(request.ActionOverride?.Provider);
        var wantedModel = request.ActionOverride?.Model ?? request.SessionModel;

        CodingLane? chosen = null;
        if (!string.IsNullOrWhiteSpace(wantedLane))
            chosen = lanes.FirstOrDefault(l => string.Equals(l.Name, wantedLane, StringComparison.OrdinalIgnoreCase));
        if (chosen is null && !string.IsNullOrWhiteSpace(wantedProvider))
            chosen = lanes.FirstOrDefault(l => string.Equals(NormalizeRouterProvider(l.Provider), wantedProvider, StringComparison.OrdinalIgnoreCase));
        chosen ??= lanes.FirstOrDefault(l => !l.IsNative) ?? lanes.FirstOrDefault();

        var provider = wantedProvider ?? NormalizeRouterProvider(chosen?.Provider);
        var model = !string.IsNullOrWhiteSpace(wantedModel) ? wantedModel : chosen?.Model;

        var fullPrompt = string.IsNullOrWhiteSpace(request.Input)
            ? request.Prompt
            : request.Prompt.TrimEnd() + "\n\n---\n" + request.Input;

        var options = new LlmRouterOptions
        {
            SourceType = "coding-action-micro-llm",
            OverrideProvider = string.IsNullOrWhiteSpace(provider) ? null : provider,
            OverrideModel = string.IsNullOrWhiteSpace(model) ? null : model,
            OverrideProvenance = LlmOverrideProvenance.User,
            MaxTokens = Math.Clamp(request.MaxTokens, 32, 8192),
            Temperature = 0.2f,
            RequestCancellationToken = ct,
            Interactivity = LlmInteractivity.UserWaiting,
        };

        var chatRequest = new ChatToolUseRequest
        {
            Options = options,
            Messages = [ChatMessage.Text(ChatRole.User, fullPrompt)],
            Tools = [],
            DisableToolCalls = true,
        };

        try
        {
            var response = await router.ChatWithToolsAsync(FunctionTypes.CodingAssistant, chatRequest, ct).ConfigureAwait(false);
            return response.Text ?? "";
        }
        catch (Exception) when (request.ActionOverride is null && (!string.IsNullOrWhiteSpace(options.OverrideProvider) || !string.IsNullOrWhiteSpace(options.OverrideModel)))
        {
            // When the user did not pin an explicit model on the Action and the session's route is unavailable for
            // direct text completion, fall back cleanly to the host's default router model.
            var fallbackOptions = new LlmRouterOptions
            {
                SourceType = "coding-action-micro-llm",
                MaxTokens = Math.Clamp(request.MaxTokens, 32, 8192),
                Temperature = 0.2f,
                RequestCancellationToken = ct,
                Interactivity = LlmInteractivity.UserWaiting,
            };
            var fallbackResponse = await router.ChatWithToolsAsync(
                FunctionTypes.CodingAssistant,
                new ChatToolUseRequest
                {
                    Options = fallbackOptions,
                    Messages = [ChatMessage.Text(ChatRole.User, fullPrompt)],
                    Tools = [],
                    DisableToolCalls = true,
                },
                ct).ConfigureAwait(false);
            return fallbackResponse.Text ?? "";
        }
    }

    /// <summary>Maps native CLI lane provider IDs (e.g. GeminiCliNative) to their ILlmRouter provider IDs (e.g. GeminiCli).</summary>
    internal static string? NormalizeRouterProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return null;
        return provider.Trim() switch
        {
            var p when p.Equals("ClaudeCodeNative", StringComparison.OrdinalIgnoreCase) => "ClaudeCode",
            var p when p.Equals("CodexNative", StringComparison.OrdinalIgnoreCase) => "CodexCli",
            var p when p.Equals("GeminiCliNative", StringComparison.OrdinalIgnoreCase) => "GeminiCli",
            var p when p.Equals("GrokBuildNative", StringComparison.OrdinalIgnoreCase) => "GrokCli",
            var p => p,
        };
    }
}

/// <summary>Resolves a session's currently selected lane and model from <see cref="WorkspaceSessionCatalog"/>.</summary>
public sealed class SessionCatalogActionRouteResolver(WorkspaceSessionCatalog sessions) : ICodingActionSessionRouteResolver
{
    public async Task<(string? Lane, string? Model)> ResolveAsync(string? sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return (null, null);
        var info = await sessions.ObserveAsync(sessionId, ct).ConfigureAwait(false);
        var lane = info?.LaneName;
        string? model = null;
        if (info is not null && !string.IsNullOrEmpty(lane) && info.ModelChoices.TryGetValue(lane, out var chosen))
            model = chosen;
        return (lane, model);
    }
}

/// <summary>
/// Bridges <c>ctx.RunAgentAsync(...)</c> from C# Actions to the active workspace's <see cref="AgentTeam"/>,
/// inheriting session authority, permission mode, depth/fan-out caps, and task model budgets.
/// </summary>
public sealed class SwarmCodeActionAgentCallback(Func<AgentTeam?> resolveTeam) : ICodingActionAgentCallback
{
    private readonly TimeSpan? _waitTimeoutOverride;

    internal SwarmCodeActionAgentCallback(Func<AgentTeam?> resolveTeam, TimeSpan waitTimeoutOverride)
        : this(resolveTeam)
    {
        _waitTimeoutOverride = waitTimeoutOverride;
    }

    public async Task<CodingActionAgentResult> RunAgentAsync(CodingActionAgentRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SessionId))
            throw new InvalidOperationException("Run this action from an active session to spawn sub-agents.");

        var team = resolveTeam()
            ?? throw new InvalidOperationException("Agents are not available in this workspace.");

        var ownerId = request.SessionId;
        var spawnRequest = new AgentSpawnRequest(
            request.Task,
            Title: request.Title,
            Lane: request.Lane,
            Model: request.Model,
            Isolation: request.Isolation,
            Agent: request.AgentRole,
            Independent: false);

        var spawned = await team.SpawnAsync(ownerId, spawnRequest, ct).ConfigureAwait(false);
        var waitTimeout = _waitTimeoutOverride ?? TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 10, 600));

        try
        {
            var settled = await team.WaitAsync(ownerId, [spawned.Id], all: true, waitTimeout, ct).ConfigureAwait(false);
            var finalRecord = settled.FirstOrDefault(r => string.Equals(r.Id, spawned.Id, StringComparison.Ordinal))
                ?? team.Get(spawned.Id)
                ?? spawned;

            var timedOut = finalRecord.State is AgentState.Queued or AgentState.Running;
            if (timedOut)
            {
                try
                {
                    await team.CancelAsync(ownerId, spawned.Id, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort cancellation cleanup when sub-agent wait times out.
                }
                finalRecord = team.Get(spawned.Id) ?? finalRecord;
            }

            var succeeded = !timedOut && finalRecord.State == AgentState.Idle && string.IsNullOrWhiteSpace(finalRecord.Error);
            var error = timedOut
                ? $"Sub-agent timed out after {waitTimeout.TotalSeconds:0.##}s and was cancelled."
                : !string.IsNullOrWhiteSpace(finalRecord.Error)
                    ? finalRecord.Error
                    : finalRecord.State == AgentState.Idle
                        ? null
                        : $"Sub-agent ended in state '{finalRecord.State}'.";
            return new CodingActionAgentResult(
                succeeded,
                finalRecord.Id,
                finalRecord.State.ToString().ToLowerInvariant(),
                finalRecord.Result ?? string.Empty,
                error,
                finalRecord.Worktree?.Branch,
                finalRecord.Worktree?.Path,
                finalRecord.Turns,
                finalRecord.ToolCalls);
        }
        catch (OperationCanceledException)
        {
            try
            {
                await team.CancelAsync(ownerId, spawned.Id, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cancellation cleanup when the parent action is stopped.
            }
            throw;
        }
    }
}

public static class SwarmCodeActionsRegistration
{
    public static IServiceCollection AddSwarmCodeActions(this IServiceCollection services, SwarmCodeDataPaths paths)
    {
        services.TryAddSingleton<ICodingActionStore>(_ => new FileCodingActionStore(paths));
        services.TryAddSingleton<ICodingActionBackgroundStarter>(sp =>
            new SwarmCodeActionBackgroundStarter(() => sp.GetService<BackgroundShellManager>()));
        services.TryAddSingleton<ICodingActionLlmCallback>(sp =>
            new SwarmCodeActionLlmCallback(() => sp));
        services.TryAddSingleton<ICodingActionAgentCallback>(sp =>
            new SwarmCodeActionAgentCallback(() => sp.GetService<AgentTeam>()));
        services.TryAddSingleton<ICodingActionSessionRouteResolver>(sp =>
            sp.GetService<WorkspaceSessionCatalog>() is { } catalog
                ? new SessionCatalogActionRouteResolver(catalog)
                : new NullRouteResolver());
        services.TryAddSingleton<ICodingActionCrystalExecutor>(sp =>
            new CodingCrystalActionExecutor(
                procedureStoreProvider: () => sp.GetService<IAgentProcedureStore>(),
                permissionPolicyResolver: (workRoot, ct) =>
                    SwarmCodePermissions.PolicyAsync(
                        SwarmCore.Coding.Permissions.CodingPermissionMode.AskRisky,
                        sp,
                        repositoryRoot: workRoot,
                        ct: ct),
                protectedPathsProvider: () => sp.GetService<IOptions<SandboxOptions>>()?.Value.ProtectedPaths?.ToArray() ?? []));
        services.AddSwarmCoreCodingActions();
        return services;
    }

    private sealed class NullRouteResolver : ICodingActionSessionRouteResolver
    {
        public Task<(string? Lane, string? Model)> ResolveAsync(string? sessionId, CancellationToken ct = default)
            => Task.FromResult<(string?, string?)>((null, null));
    }
}
