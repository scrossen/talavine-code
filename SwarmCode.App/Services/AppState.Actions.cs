using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Actions;
using SwarmCode.Hosting.Procedures;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Actions;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Procedures;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.Missions;
using SwarmCore.Services.Abstractions;
using FileCodingActionStore = SwarmCode.Hosting.Actions.FileCodingActionStore;

namespace SwarmCode.App.Services;

public sealed partial class AppState
{
    private Func<string?, Task<bool>>? _openProjectCommandsCallback;
    private string? _activeSessionId;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CodingActionRunStatus> _lastRunStatus = new(StringComparer.Ordinal);

    /// <summary>File-backed store for Global and Project Actions plus personal UI pins.</summary>
    public FileCodingActionStore ActionStore { get; private set; } = default!;

    /// <summary>Shared Roslyn compile/run host for C# (.csx) Actions.</summary>
    public CodingActionScriptHost ActionScriptHost { get; private set; } = default!;

    /// <summary>Shared zero-token-by-default Action execution engine (shared across UI, slash commands, and agent tools).</summary>
    public CodingActionRunner ActionRunner { get; private set; } = default!;

    /// <summary>Native <c>crystal/0.1</c> executor for Crystal actions backed by <see cref="CrystalRuntime"/>.</summary>
    public CodingCrystalActionExecutor ActionCrystalExecutor { get; private set; } = default!;

    /// <summary>Fast 1-shot natural-language Action builder/editor (no repo scan or multi-turn coding loop).</summary>
    public CodingActionAuthoringService ActionAuthoring { get; private set; } = default!;

    /// <summary>Raised when Action definitions, pins, or run status transitions (started/finished) change.</summary>
    public event Action? ActionsChanged;

    /// <summary>Raised on throttled live run output/step updates without re-reading disk or triggering full app refresh.</summary>
    public event Action<CodingActionRunProgress>? ActionRunProgressChanged;

    /// <summary>Raised when a user clicks "Ask AI to build/edit an action" from the Actions page or "Fix with Agent" on a failed run.</summary>
    public string? PendingActionPrompt { get; private set; }

    private void InitializeActions(ICredentialStore credentialStore)
    {
        ActionStore = new FileCodingActionStore(Paths);
        ActionScriptHost = new CodingActionScriptHost();
        var backgroundStarter = new SwarmCodeActionBackgroundStarter(() => Workspace?.Services.GetService<BackgroundShellManager>());
        var llmCallback = new SwarmCodeActionLlmCallback(() => Workspace?.Services);
        var builtInHandler = new DesktopBuiltInActionHandler(this);
        ActionCrystalExecutor = new CodingCrystalActionExecutor(
            procedureStoreProvider: () => Workspace?.Services.GetService<IAgentProcedureStore>(),
            shellExecutor: CodingProcedureHostExecutor.ExecuteAsync,
            permissionPolicyResolver: async (workRoot, ct) =>
            {
                var services = Workspace?.Services;
                var mode = Preferences.Current.Mode;
                if (services is not null)
                    return await SwarmCodePermissions.PolicyAsync(mode, services, repositoryRoot: workRoot, ct: ct).ConfigureAwait(false);
                return await RepositoryPermissionRules.ReadForWorkspaceAsync(workRoot, mode, userRules: null, approvals: null, ct: ct).ConfigureAwait(false);
            },
            protectedPathsProvider: () => Workspace?.Services.GetService<IOptions<SandboxOptions>>()?.Value.ProtectedPaths?.ToArray() ?? []);

        ActionRunner = new CodingActionRunner(
            ActionStore,
            ActionScriptHost,
            () => credentialStore,
            () => llmCallback,
            () => backgroundStarter,
            () => builtInHandler,
            () => ActionCrystalExecutor);

        ActionAuthoring = new CodingActionAuthoringService(
            ActionStore,
            ActionScriptHost,
            () => llmCallback);

        ActionStore.Changed += OnActionsChanged;
        ActionRunner.RunChanged += OnActionRunChanged;
    }

    private void OnActionRunChanged(CodingActionRunProgress progress)
    {
        ActionRunProgressChanged?.Invoke(progress);
        var prevExists = _lastRunStatus.TryGetValue(progress.RunId, out var prev);
        if (!prevExists || prev != progress.Status)
        {
            if (progress.IsActive) _lastRunStatus[progress.RunId] = progress.Status;
            else _lastRunStatus.TryRemove(progress.RunId, out _);
            // Notify sidebar/buttons only on start/finish transitions — never on stdout chunks!
            ActionsChanged?.Invoke();
        }
    }

    private void RegisterActionsInWorkspace(IServiceCollection services)
    {
        services.AddSingleton<ICodingActionStore>(ActionStore);
        services.AddSingleton(ActionScriptHost);
        services.AddSingleton<ICodingActionCrystalExecutor>(ActionCrystalExecutor);
        services.AddSingleton(ActionRunner);
        services.AddSingleton(ActionAuthoring);
    }

    public void NotifyActionsMayHaveChangedOnDisk() => OnActionsChanged();

    /// <summary>Builds, edits, pins, moves, or deletes an Action from plain English in one fast LLM call.</summary>
    public async Task<CodingActionAuthoringResult> AuthorActionAsync(
        string prompt,
        string? sessionId = null,
        string? sessionLane = null,
        string? sessionModel = null,
        CodingActionScope? preferredScope = null,
        CancellationToken ct = default)
    {
        if (Workspace is null)
        {
            await Task.Run(() => Directory.CreateDirectory(Paths.ChatWorkspaceDirectory), ct).ConfigureAwait(false);
            await OpenWorkspaceAsync(Paths.ChatWorkspaceDirectory, ct).ConfigureAwait(false);
        }

        var effectiveSessionId = sessionId ?? _activeSessionId;
        var session = string.IsNullOrWhiteSpace(effectiveSessionId)
            ? null
            : await Sessions.ObserveAsync(effectiveSessionId, ct).ConfigureAwait(false);
        var lane = sessionLane ?? session?.LaneName ?? Preferences.Current.DefaultLane;
        string? model = sessionModel;
        if (string.IsNullOrWhiteSpace(model) && session is not null && !string.IsNullOrEmpty(lane)
            && session.ModelChoices.TryGetValue(lane, out var chosenModel))
        {
            model = chosenModel;
        }
        if (string.IsNullOrWhiteSpace(model))
            model = Preferences.Current.DefaultModel;

        var repoRoot = HasProject ? RepositoryRoot : null;
        return await Task.Run(() => ActionAuthoring.AuthorAsync(
            new CodingActionAuthoringRequest(prompt, repoRoot, lane, model, preferredScope), ct), ct).ConfigureAwait(false);
    }

    private void OnActionsChanged()
    {
        ActionsChanged?.Invoke();
    }

    /// <summary>Called by the active Session page so built-in <c>build-run-test</c> opens its Build / Run / Test panel.</summary>
    public IDisposable RegisterSessionActionHost(string sessionId, Func<string?, Task<bool>> openProjectCommands)
    {
        _activeSessionId = sessionId;
        _openProjectCommandsCallback = openProjectCommands;
        return new SessionActionHostRegistration(this, sessionId, openProjectCommands);
    }

    public string? ConsumePendingActionPrompt()
    {
        var prompt = PendingActionPrompt;
        PendingActionPrompt = null;
        return prompt;
    }

    public void QueueActionPrompt(string prompt)
    {
        PendingActionPrompt = prompt;
    }

    /// <summary>Lists all Global and active Project actions (with personal pins resolved) off the UI dispatcher.</summary>
    public Task<IReadOnlyList<CodingActionResolved>> ListActionsAsync(string? repositoryRoot = null, CancellationToken ct = default)
    {
        var repo = repositoryRoot ?? RepositoryRoot;
        return Task.Run(() => ActionStore.ListAsync(repo, ct), ct);
    }

    /// <summary>Gets a single resolved Action off the UI dispatcher.</summary>
    public Task<CodingActionResolved?> GetActionAsync(string actionId, CodingActionScope? scope = null, string? repositoryRoot = null, CancellationToken ct = default)
    {
        var repo = repositoryRoot ?? RepositoryRoot;
        return Task.Run(() => ActionStore.GetAsync(actionId, scope, repo, ct), ct);
    }

    /// <summary>Approves a project Action for its exact content SHA-256 off the UI dispatcher.</summary>
    public Task ApproveProjectActionAsync(string repositoryRoot, string actionId, string contentSha256, CancellationToken ct = default)
        => Task.Run(() => ActionStore.ApproveProjectActionAsync(repositoryRoot, actionId, contentSha256, ct), ct);

    /// <summary>Updates UI placements or hidden state for an Action off the UI dispatcher.</summary>
    public Task<CodingActionResolved> SetActionPlacementsAsync(
        string actionId,
        CodingActionScope scope,
        IReadOnlyList<CodingActionPlacement> placements,
        bool personalOverrideOnly,
        bool hidden = false,
        string? repositoryRoot = null,
        CancellationToken ct = default)
    {
        var repo = repositoryRoot ?? RepositoryRoot;
        return Task.Run(() => ActionStore.SetPlacementsAsync(actionId, scope, repo, placements, personalOverrideOnly, hidden, ct), ct);
    }

    /// <summary>Deletes (or hides if default-installed) an Action off the UI dispatcher.</summary>
    public Task<bool> DeleteActionAsync(string actionId, CodingActionScope scope, string? repositoryRoot = null, CancellationToken ct = default)
    {
        var repo = repositoryRoot ?? RepositoryRoot;
        return Task.Run(() => ActionStore.DeleteAsync(actionId, scope, repo, ct), ct);
    }

    /// <summary>Runs an action immediately in the active session's checkout/worktree (or the open repository).</summary>
    public async Task<CodingActionRunResult> RunActionAsync(
        CodingActionResolved action,
        string? sessionId = null,
        string? workingRoot = null,
        string? sessionLane = null,
        string? sessionModel = null,
        IReadOnlyDictionary<string, string>? arguments = null,
        bool bypassApproval = false,
        bool confirmed = false,
        bool isUserInitiated = true,
        CancellationToken ct = default)
    {
        var effectiveSessionId = sessionId ?? _activeSessionId;
        var session = string.IsNullOrWhiteSpace(effectiveSessionId)
            ? null
            : await Sessions.ObserveAsync(effectiveSessionId, ct).ConfigureAwait(false);
        var repoRoot = session?.RepositoryRoot ?? RepositoryRoot;
        var effectiveWorkingRoot = workingRoot
            ?? session?.WorkingRoot
            ?? repoRoot;
        var lane = sessionLane ?? session?.LaneName;
        string? model = sessionModel;
        if (string.IsNullOrWhiteSpace(model) && session is not null && !string.IsNullOrEmpty(lane)
            && session.ModelChoices.TryGetValue(lane, out var chosenModel))
        {
            model = chosenModel;
        }

        // Always execute off the MAUI/Blazor UI dispatcher so Roslyn compilation, safety checks,
        // and child-process I/O can never block UI rendering or input.
        return await Task.Run(() => ActionRunner.RunAsync(new CodingActionRunRequest
        {
            ActionId = action.Id,
            Scope = action.Scope,
            RepositoryRoot = repoRoot,
            WorkingRoot = effectiveWorkingRoot,
            SessionId = effectiveSessionId,
            SessionLane = lane,
            SessionModel = model,
            Arguments = arguments,
            BypassRepoApproval = bypassApproval,
            Confirmed = confirmed,
            IsUserInitiated = isUserInitiated,
        }, ct), ct).ConfigureAwait(false);
    }

    /// <summary>Imports a portable <c>crystal/0.1</c> JSON document as a Talavine Code Action off the UI dispatcher.</summary>
    public Task<CodingActionResolved> ImportCrystalActionAsync(
        string crystalJson,
        CodingActionScope scope,
        string? overrideId = null,
        string? repositoryRoot = null,
        CancellationToken ct = default)
    {
        var repo = repositoryRoot ?? RepositoryRoot;
        return Task.Run(async () =>
        {
            var def = CodingActionCrystalBridge.FromPortableCrystal(crystalJson, scope, overrideId);
            // Imported Project Crystals MUST go through the explicit approval gate before running.
            return await ActionStore.SaveAsync(def, repo, expectedRevision: null, ct, autoApproveProject: false).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>Exports a deterministic Crystal or Commands Action as portable zero-secret <c>crystal/0.1</c> JSON off the UI dispatcher.</summary>
    public Task<string> ExportCrystalActionAsync(
        string actionId,
        CodingActionScope? scope = null,
        string? repositoryRoot = null,
        CancellationToken ct = default)
    {
        var repo = repositoryRoot ?? RepositoryRoot;
        return Task.Run(async () =>
        {
            var existing = await ActionStore.GetAsync(actionId, scope, repo, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Action '{actionId}' was not found.");
            var (_, json) = CodingActionCrystalBridge.ToPortableCrystal(existing.Definition, indented: true);
            return json;
        }, ct);
    }

    /// <summary>Promotes a verified learned Crystal into a pinned Talavine Code Action off the UI dispatcher.</summary>
    public Task<CodingActionResolved> PromoteProcedureToActionAsync(
        CodingCrystalSummary crystal,
        CodingActionScope scope = CodingActionScope.Project,
        string? repositoryRoot = null,
        CancellationToken ct = default)
    {
        var repo = repositoryRoot ?? RepositoryRoot;
        var effectiveScope = scope == CodingActionScope.Project && string.IsNullOrWhiteSpace(repo)
            ? CodingActionScope.Global
            : scope;
        return Task.Run(async () =>
        {
            var def = CodingActionCrystalBridge.FromLearnedProcedure(crystal, effectiveScope);
            return await ActionStore.SaveAsync(def, repo, expectedRevision: null, ct).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>Promotes a verified learned procedure history into a pinned Talavine Code Action off the UI dispatcher.</summary>
    public Task<CodingActionResolved> PromoteProcedureToActionAsync(
        AgentProcedureHistory history,
        CodingActionScope scope = CodingActionScope.Project,
        string? repositoryRoot = null,
        CancellationToken ct = default)
    {
        var repo = repositoryRoot ?? RepositoryRoot;
        var effectiveScope = scope == CodingActionScope.Project && string.IsNullOrWhiteSpace(repo)
            ? CodingActionScope.Global
            : scope;
        return Task.Run(async () =>
        {
            var def = CodingActionCrystalBridge.FromLearnedProcedure(history, effectiveScope);
            return await ActionStore.SaveAsync(def, repo, expectedRevision: null, ct).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>Builds a concise natural-language handoff prompt when an action fails and the user clicks "Fix with Agent".</summary>
    public static string BuildFailureHandoffPrompt(CodingActionRunProgress run)
    {
        var scrubbedOutput = CredentialPatterns.Scrub(run.Output ?? "", "[redacted]");
        var tail = string.IsNullOrWhiteSpace(scrubbedOutput)
            ? ""
            : scrubbedOutput.Length <= 4000 ? scrubbedOutput : "…\n" + scrubbedOutput[^4000..];
        var scrubbedError = CredentialPatterns.Scrub(run.Error ?? "Unknown error", "[redacted]");

        var repairSection = "";
        if (run.RepairPacket is { } packet)
        {
            var packetJson = CredentialPatterns.Scrub(JsonSerializer.Serialize(packet, CodingActionJson.Options), "[redacted]");
            if (packetJson.Length > 6000)
                packetJson = packetJson[..6000] + "\n…";
            repairSection = $"""

            Crystal FailureCode: `{run.FailureCode ?? packet.FailureCode}`
            Scrubbed CrystalRepairPacket:
            ```json
            {packetJson}
            ```
            """;
        }

        return $"""
            The Action "{run.ActionName}" (`{run.ActionId}`, {run.Scope.ToString().ToLowerInvariant()} scope) failed.
            Error: {scrubbedError}{repairSection}

            Output:
            ```
            {tail.Trim()}
            ```

            Please inspect what failed, fix the issue (or resolve the conflict/error), and let me know if we should also update the `{run.ActionId}` action so it handles this cleanly next time.
            """;
    }

    private sealed class DesktopBuiltInActionHandler(AppState state) : ICodingActionBuiltInHandler
    {
        public async Task<CodingActionBuiltInResult?> TryExecuteAsync(CodingActionDefinition action, CodingActionRunRequest request, CancellationToken ct = default)
        {
            if (!string.Equals(action.BuiltInHandler, CodingActionDefinition.ProjectCommandsBuiltInHandler, StringComparison.OrdinalIgnoreCase))
                return null;

            var callback = state._openProjectCommandsCallback;
            if (callback is null)
            {
                return new CodingActionBuiltInResult(false, "Open a project session first.",
                    Error: "Open a session in a repository to use Build / Run / Test.");
            }

            var opened = await callback(request.SessionId).ConfigureAwait(false);
            return opened
                ? new CodingActionBuiltInResult(true, "Opened Build / Run / Test.")
                : new CodingActionBuiltInResult(false, "Build / Run / Test is not available in this session.",
                    Error: "Open a repository task to use Build / Run / Test.");
        }
    }

    private sealed class SessionActionHostRegistration(AppState state, string sessionId, Func<string?, Task<bool>> callback) : IDisposable
    {
        public void Dispose()
        {
            if (state._activeSessionId == sessionId && ReferenceEquals(state._openProjectCommandsCallback, callback))
            {
                state._activeSessionId = null;
                state._openProjectCommandsCallback = null;
            }
        }
    }
}
