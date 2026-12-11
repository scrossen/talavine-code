using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Llm;
using SwarmCode.Hosting.Secrets;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Files;
using SwarmCore.Secrets;
using SwarmCore.Services.Abstractions;

namespace SwarmCode.App.Services;

/// <summary>
/// App-level state shared by every Blazor component: the open workspace (one repository,
/// one SwarmCore runtime), the session catalog, per-session conversation runners, the
/// protected secret vault, and preferences. Runners outlive page navigation so a turn
/// keeps running while the user looks at another session.
/// </summary>
public sealed partial class AppState : IAsyncDisposable, SwarmCode.Hosting.Agents.IConversationRunnerSource, SwarmCore.Coding.SelfImprovement.ISelfImprovementActivitySource, SwarmCore.Coding.Goals.ICodingGoalRuntimeHandoff
{
    /// <summary>The app's state once built (crash handlers report through it without resolving services).</summary>
    internal static AppState? Instance { get; private set; }

    private readonly SwarmCore.Coding.Procedures.CrystalTraceObserver _crystalTraces = new();
    private readonly Dictionary<string, ConversationRunner> _runners = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _workspaceGate = new(1, 1);
    private readonly string? _editorDiscoveryDirectory;
    private readonly SwarmCore.Coding.RuntimeWorkAdmission _runtimeWork = new();
    // Outlives every interactive, scheduled and learning workspace provider, including settings reloads.
    private readonly SwarmCore.RemoteControl.NativeDesktopReadOwner _desktopReads;
    private readonly SwarmCore.Coding.DeferredRuntimeChange _settingsReload = new();
    private readonly ConversationRunAdmission _runAdmission;
    private Task _settingsReloadTask = Task.CompletedTask;
    private volatile bool _disposing;
    private int _settingsCheckQueued;
    private readonly UiPermissionBroker _broker = new();
    private readonly ServiceProvider _secretServices;
    private readonly CancellationTokenSource _learningLifetime = new();
    private readonly Task _learningWorkspaceTask;
    private readonly KeyStoreBrokerServer? _vaultBroker;
    private SwarmCore.Coding.Tools.BackgroundShell.BackgroundShellManager? _activityShells;
    private readonly SwarmCode.Hosting.Goals.GoalMailboxServer _goalMailboxServer;
    private readonly Task _goalMailboxStart;
    private readonly Task _emailWatchTask;
    private readonly Task _scheduledRecovery;
    private readonly SwarmCode.Hosting.Goals.CodingGoalHostLifetime? _goalHostLifetime;
    private readonly DesktopGoalMaintenance? _goalMaintenance;
    private readonly OllamaDownloadCoordinator? _ollamaDownloads;
    public string? EmailNotificationError { get; private set; }

    public AppState(SwarmCodeDataPaths paths, AppPreferencesStore preferences, WorkspaceSessionCatalog sessions, UserSettingsFile userSettings, ILoggerFactory loggerFactory, IOsKeyStore? keyStore = null,
        SwarmCore.Coding.Computer.IMacDesktopDriver? macDesktop = null,
        Action<IServiceCollection>? configureWorkspaceServices = null,
        SwarmCore.RemoteControl.IDesktopUiDispatcher? desktopUiDispatcher = null,
        Func<SwarmCore.Coding.Scheduling.IScheduledRunHost, SwarmCode.Hosting.Scheduling.IScheduledRunWorkspaces,
            SwarmCore.Coding.Scheduling.IScheduledRunHost>? scheduledRunHostFactory = null,
        Func<System.Net.Sockets.Socket, bool>? vaultHelperPeerPolicy = null,
        SwarmCode.Hosting.Goals.CodingGoalHostLifetime? goalHostLifetime = null,
        SwarmCode.Hosting.Improvement.NativeRebuildProduct? nativeRebuildProduct = null,
        DesktopGoalObservationDefaults? goalObservationDefaults = null, DesktopGoalMaintenance? goalMaintenance = null,
        OllamaDownloadCoordinator? ollamaDownloads = null, string? editorDiscoveryDirectory = null,
        SwarmCore.Coding.Projects.ITaskPreviewAgent? taskPreviewAgent = null)
    {
        _goalHostLifetime = goalHostLifetime;
        _goalMaintenance = goalMaintenance;
        _ollamaDownloads = ollamaDownloads;
        if (_ollamaDownloads is not null) _ollamaDownloads.AdmissionChanged += NotifySetupChanged;
        _desktopReads = SwarmCore.RemoteControl.Platform.DesktopAutomationFactory.CreateReadOwner(desktopUiDispatcher);
        Paths = paths;
        ComposerDrafts = new(paths, loggerFactory.CreateLogger<SessionComposerDraftHost>());
        InitializeWebChatDrafts();
        Preferences = preferences;
        Sessions = sessions;
        _taskWorkspaces = new(sessions, paths);
        _editorDiscoveryDirectory = editorDiscoveryDirectory;
        UserSettings = userSettings;
        _runAdmission = new(_runtimeWork);
        _runtimeWork.ActivityChanged += OnRuntimeWorkChanged;
        var goals = new SwarmCode.Hosting.Goals.FileCodingGoalStore(paths, logger: loggerFactory.CreateLogger<SwarmCode.Hosting.Goals.FileCodingGoalStore>());
        Goals = goals;
        GoalMailbox = new SwarmCode.Hosting.Goals.FileGoalMailbox(paths, goals);
        GoalLedger = new SwarmCode.Hosting.Goals.FileGoalLedger(goals);
        GoalResults = new SwarmCode.Hosting.Goals.FileGoalResults(paths, goals);
        GoalReports = new SwarmCode.Hosting.Goals.FileGoalReports(paths, goals);
        _goalMailboxServer = new(GoalMailbox, paths, loggerFactory.CreateLogger<SwarmCode.Hosting.Goals.GoalMailboxServer>());
        _goalMailboxStart = Task.Run(async () =>
        {
            try { await _goalMailboxServer.StartAsync().ConfigureAwait(false); }
            catch (Exception exception)
            {
                GoalMailboxConnectionError = exception.Message;
                loggerFactory.CreateLogger<SwarmCode.Hosting.Goals.GoalMailboxServer>().LogError(exception, "Goal conversation connection could not start");
                Changed?.Invoke();
            }
        });
        _settingsActivation.ReloadRequested += RequestSettingsReload;
        // Requests reach the broker only when a turn's permission policy asks (SwarmCodePermissions), so they always
        // wait for the person; in Auto mode nothing is escalated. Agents may run under a stricter inherited mode.
        _broker.AutoApprove = false;

        // The vault lives outside any workspace: Settings and /secret work before a repository
        // is open, and every workspace shares these instances so the console and both heads
        // read one secrets.db protected by one OS keystore.
        var secretServices = new ServiceCollection();
        secretServices.AddSingleton(loggerFactory);
        secretServices.AddLogging();
        if (keyStore is not null) secretServices.AddSingleton(keyStore);
        secretServices.AddSwarmCodeSecrets(paths);
        _secretServices = secretServices.BuildServiceProvider();
        KeyStore = _secretServices.GetRequiredService<IOsKeyStore>();
        if ((OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst())
            && SwarmCode.Hosting.Secrets.MacVaultBridge.BundledHelper(Environment.ProcessPath ?? AppContext.BaseDirectory) is { } helper)
            _vaultBroker = new KeyStoreBrokerServer(KeyStore, paths.RootDirectory,
                vaultHelperPeerPolicy ?? SwarmCode.Hosting.Secrets.MacVaultBridge.HelperPeerPolicy(helper), loggerFactory.CreateLogger<KeyStoreBrokerServer>());
        Vault = _secretServices.GetRequiredService<ISecretVault>();
        SecretIntake = _secretServices.GetRequiredService<SecretIntake>();
        PasswordImporter = _secretServices.GetRequiredService<PasswordCsvImporter>();
        var vaultKeys = _secretServices.GetRequiredService<VaultApiKeyProvider>();
        var credentialStore = _secretServices.GetRequiredService<ICredentialStore>();
        var protector = _secretServices.GetRequiredService<ISecretProtector>();

        var configuration = SwarmCodeHostComposer.BuildConfiguration(paths);
        var providerOptions = new SwarmCore.LlmRouting.Configuration.LlmProvidersOptions();
        configuration.GetSection(SwarmCore.LlmRouting.Configuration.LlmProvidersOptions.SectionName).Bind(providerOptions);
        ApiKeys = new SwarmCodeApiKeyProvider(vaultKeys, new SettingsApiKeyProvider(new JsonLlmSettingsProvider(paths)), providerOptions,
            loggerFactory.CreateLogger<SwarmCodeApiKeyProvider>());
        void AddDesktopVault(IServiceCollection services)
        {
            services.AddSingleton(KeyStore);
            services.AddSingleton(protector);
            services.AddSingleton(Vault);
            services.AddSingleton(credentialStore);
            services.AddSingleton(vaultKeys);
            services.AddSingleton(SecretIntake);
            services.AddSingleton(PasswordImporter);
        }
        EditorOwners = new(paths, root => SwarmCodeHostComposer.BuildConfiguration(paths, WorkspaceOverrides(root, preferences, paths, background: true)),
            editorDiscoveryDirectory, _runtimeWork, configureDesktop: services =>
            {
                configureWorkspaceServices?.Invoke(services);
                services.AddSingleton(_runAdmission);
                services.AddSingleton(_settingsActivation);
                if (taskPreviewAgent is not null) services.AddSingleton(taskPreviewAgent);
                AddDesktopVault(services);
            });

        // Personal memory and repository-memory proposals live outside any workspace too: Settings > Memory works without
        // an open repository, and every workspace shares the same store instance (one file under SWARMCODE_HOME).
        MemoryStore = new SwarmCode.Hosting.Memory.FilePersonalMemoryStore(paths);
        InitializeActions(credentialStore);
        InitializeCrystals();
        MemoryOptions = SwarmCode.Hosting.Memory.SwarmCodePersonalMemoryRegistration.BindOptions(configuration);
        MemoryScope = SwarmCode.Hosting.Memory.SwarmCodeMemoryScope.ForCurrentUser();
        var memoryAvailability = new SwarmCode.Hosting.Memory.SwarmCodeMemoryAvailability(preferences);
        Memory = new SwarmCode.Hosting.Memory.SwarmCodeMemoryTools(MemoryStore, MemoryOptions, memoryAvailability,
            new SwarmCore.PersonalMemory.AmbientPersonalMemoryTurnContextProvider(), SwarmCode.Hosting.Memory.SwarmCodePersonalMemoryRegistration.SharedGate,
            loggerFactory).Service;
        RepoMemoryProposals = new SwarmCode.Hosting.Memory.FileRepoMemoryProposalStore(paths);

        // Saved sessions across every repository, for the History view: search works without an open workspace;
        // a model-written summary needs the open workspace's lanes (WorkSummaryService lives in its services).
        History = new ConversationHistorySource(paths, sessions);
        ComparisonWins = new SwarmCode.Hosting.Comparison.FileSideBySideWinStore(paths);

        // One agent team for the app: the Agents view lists agents across workspace switches, and each open workspace
        // binds its session host to it while it runs.
        var agentOptions = new SwarmCore.Coding.Agents.AgentTeamOptions();
        configuration.GetSection(SwarmCore.Coding.Agents.AgentTeamOptions.SectionName).Bind(agentOptions);
        Agents = new SwarmCore.Coding.Agents.AgentTeam(new SwarmCore.Coding.Agents.JsonFileAgentTeamStore(paths.AgentsDirectory),
            () => agentOptions, loggerFactory.CreateLogger<SwarmCore.Coding.Agents.AgentTeam>(), work: _runtimeWork);

        // Scheduled runs are app level: a schedule targets its own repository and fires whichever repository is open
        // (in the open workspace when it matches, otherwise in a workspace opened for the run in the background).
        ScheduledRuns = new SwarmCode.Hosting.Scheduling.ScheduledRunWorkspaces(OpenScheduledRunnerAsync,
            (root, ct) => WorkspaceHost.CreateAsync(WorkspaceOptions(root, background: true), ConfigureWorkspaceLogging, ct),
            loggerFactory.CreateLogger<SwarmCode.Hosting.Scheduling.ScheduledRunWorkspaces>(), _runtimeWork);
        ScheduledRuns.Changed += OnSettingsActivityChanged;
        EditorOwners.OwnerPublished += OnEditorOwnerPublished;
        var scheduleOptions = new SwarmCore.Coding.Scheduling.CodingSchedulerOptions();
        configuration.GetSection(SwarmCore.Coding.Scheduling.CodingSchedulerOptions.SectionName).Bind(scheduleOptions);
        SwarmCore.Coding.Scheduling.IScheduledRunHost scheduledRunHost = new SwarmCode.Hosting.Scheduling.SwarmCodeScheduledRunHost(sessions, preferences, ScheduledRuns,
            logger: loggerFactory.CreateLogger<SwarmCode.Hosting.Scheduling.SwarmCodeScheduledRunHost>());
        scheduledRunHost = scheduledRunHostFactory?.Invoke(scheduledRunHost, ScheduledRuns) ?? scheduledRunHost;
        Schedules = new SwarmCore.Coding.Scheduling.CodingScheduler(
            new SwarmCore.Coding.Scheduling.JsonFileCodingScheduleStore(paths.SchedulesDirectory), scheduledRunHost,
            scheduleOptions, logger: loggerFactory.CreateLogger<SwarmCore.Coding.Scheduling.CodingScheduler>(), work: _runtimeWork);


        // Explicit product feedback is durable in every build, but does not register a worker, capture, tool or
        // developer control. The Debug-only self-improvement lifecycle below shares this same backlog.
        SelfImprovementBacklog = new SwarmCore.Coding.SelfImprovement.JsonFileSelfImprovementBacklog(paths.SelfImprovementDirectory);
        VendorBugReporter = new SwarmCode.Hosting.Improvement.SwarmCodeVendorBugReporter(
            paths, preferences, configuration, ResolveInstalledVersion(),
            logger: loggerFactory.CreateLogger<SwarmCode.Hosting.Improvement.SwarmCodeVendorBugReporter>());
        UserBugIntake = new UserBugIntake(SelfImprovementBacklog, SelfImprovementOptions, VendorBugReporter);
        _ = Task.Run(() => VendorBugReporter.DispatchPendingAsync());

        // Self-improvement is app level too: one worker above every workspace. Workspaces get its reporter (so turns
        // report into it) and the workspace overrides a cycle sets for its session. This remains a Debug-only feature.
        if (SelfImprovementAvailable)
        {
            SelfImprovementReporter = new SwarmCore.Coding.SelfImprovement.SelfImprovementReporter(SelfImprovementBacklog, SelfImprovementOptions,
                logger: loggerFactory.CreateLogger<SwarmCore.Coding.SelfImprovement.SelfImprovementReporter>());
            SelfImprovementReporter.Reported += (_, _) => { SelfImprovement?.Wake(); Changed?.Invoke(); };
            SelfImprovementGate = new SwarmCore.Coding.SelfImprovement.SelfImprovementIdleGate(SelfImprovementOptions);
            SelfImprovementGate.AddSource(this);
            WorkspaceOverridesForSessions = new SwarmCode.Hosting.Improvement.SessionWorkspaceOverrides();
            SelfImprovement = new SwarmCore.Coding.SelfImprovement.SelfImprovementWorker(SelfImprovementBacklog,
                new SwarmCode.Hosting.Improvement.SwarmCodeSelfImprovementCycleHost(sessions, preferences, ScheduledRuns, WorkspaceOverridesForSessions, paths,
                    SelfImprovementOptions, loggerFactory.CreateLogger<SwarmCode.Hosting.Improvement.SwarmCodeSelfImprovementCycleHost>()),
                SelfImprovementGate, SelfImprovementOptions, paused: () => preferences.Current.SelfImprovementPaused,
                logger: loggerFactory.CreateLogger<SwarmCore.Coding.SelfImprovement.SelfImprovementWorker>());
            SelfImprovement.Changed += () => { Changed?.Invoke(); TryApplyGoalRepair(); };
            SelfImprovement.Checkpoint += TryApplyGoalRepair;
            // "Build and relaunch": merge verified fixes into the checkout, rebuild the Debug app and restart on it.
            SelfImprovementRebuild = new SwarmCode.Hosting.Improvement.SwarmCodeRebuild(paths, SelfImprovementOptions, SelfImprovementBacklog,
                loggerFactory.CreateLogger<SwarmCode.Hosting.Improvement.SwarmCodeRebuild>(), nativeProduct: nativeRebuildProduct);
        }

        SwarmCodeHostOptions WorkspaceOptions(string root, bool background) => new()
        {
            RepositoryRoot = root,
            DataPaths = paths,
            Configuration = SwarmCodeHostComposer.BuildConfiguration(paths, WorkspaceOverrides(root, preferences, paths, background)),
            SelfImprovement = SelfImprovementAvailable,
            ConfigureServices = services =>
            {
                services.AddSingleton(_crystalTraces);
                services.AddSingleton(_runtimeWork);
                services.AddSingleton(_desktopReads);
                services.AddSingleton(_runAdmission);
                if (_goalHostLifetime is not null)
                    services.AddSingleton<SwarmCore.Coding.Goals.ICodingGoalHostLifetime>(_goalHostLifetime);
                // Workspaces have separate containers; retain the native host's main-queue adapter on every rebuild.
                if (desktopUiDispatcher is not null) services.TryAddSingleton(desktopUiDispatcher);
                configureWorkspaceServices?.Invoke(services);
                services.AddSingleton(sessions);
                services.AddSingleton(GoalMailbox);
                services.AddSingleton(GoalLedger);
                services.AddSingleton(GoalResults);
                services.AddSingleton(GoalReports);
                if (macDesktop is not null) services.AddSingleton(macDesktop);
                services.AddSingleton(preferences);
                services.AddSingleton(userSettings);
                services.AddSingleton(_settingsActivation);
                // The profile owns the preview. Workspace rebuilds borrow this instance for foreground turns.
                if (!background && taskPreviewAgent is not null) services.AddSingleton(taskPreviewAgent);
                services.AddSingleton<SwarmCore.Coding.Goals.ICodingGoalRuntimeHandoff>(this);
                services.AddSingleton<IPermissionBroker>(_broker);
                services.AddSingleton(_broker);
                AddDesktopVault(services);
                services.AddSingleton<SwarmCore.PersonalMemory.IPersonalMemoryStore>(MemoryStore);
                services.AddSingleton<SwarmCore.Coding.Memory.IRepoMemoryProposalStore>(RepoMemoryProposals);
                RegisterActionsInWorkspace(services);
                RegisterCrystalsInWorkspace(services);
                services.AddSingleton(Schedules!);
                if (SelfImprovementAvailable) services.AddSingleton(SelfImprovementBacklog!);
                if (SelfImprovementReporter is not null) services.AddSingleton(SelfImprovementReporter);
                if (WorkspaceOverridesForSessions is not null) services.AddSingleton(WorkspaceOverridesForSessions);
                if (background)
                {
                    // A run's background workspace never binds the app's agent team (one host at a time): agents are
                    // off there, and its bridge admits the scheduled session's runner.
                    services.AddSingleton<SwarmCore.Coding.Agents.IAgentTeamStore>(new SwarmCore.Coding.Agents.InMemoryAgentTeamStore());
                    services.AddSingleton<SwarmCode.Hosting.Agents.IConversationRunnerSource>(ScheduledRuns!);
                    return;
                }
                services.AddSingleton(Agents);
                services.AddSingleton<SwarmCode.Hosting.Agents.IConversationRunnerSource>(this);
            },
        };
        void ConfigureWorkspaceLogging(ILoggingBuilder logging)
        {
            logging.AddFilter("SwarmCore", LogLevel.Information);
            logging.AddFilter("Microsoft", LogLevel.Warning);
            logging.AddProvider(new FileLoggerProvider(Path.Combine(paths.LogsDirectory, "swarmcode-app.log")));
        }

        Workspaces = new WorkspaceHostManager(paths, root => WorkspaceOptions(root, background: false), ConfigureWorkspaceLogging);
        Workspaces.Changed += OnWorkspaceActivityChanged;
        sessions.Changed += () => Changed?.Invoke();
        preferences.Changed += OnPreferencesChanged;
        Agents.Changed += OnSettingsActivityChanged;
        Schedules.Changed += OnSettingsActivityChanged;
        var startupAcknowledgment = SwarmCode.Hosting.Improvement.GoalRepairStartupAcknowledgment.TryAcknowledgeAsync(Paths);
        StartSupervisor(startupAcknowledgment, goalObservationDefaults is not null);
        _goalHostLifetime?.BindProfileOwnership(() => SupervisorRuntime.OwnsProfile);

        SelfImprovement?.Start();
        // The automatic preparation learner also works with no project selected. Its private scratch
        // workspace exposes no task tools to the experimental model; ordinary host services own routing.
        _learningWorkspaceTask = Task.Run(async () =>
        {
            WorkspaceHost? learningWorkspace = null;
            try
            {
                while (!_learningLifetime.IsCancellationRequested)
                {
                    try
                    {
                        var learningStore = new SwarmCore.HarnessLearning.FileHarnessLearningState(Path.Combine(paths.RootDirectory, "harness-learning"));
                        var wanted = Workspace is null && !await learningStore.IsPausedAsync(_learningLifetime.Token);
                        if (wanted && learningWorkspace is null)
                        {
                            var root = Path.Combine(paths.RootDirectory, "harness-learning", "workspace");
                            Directory.CreateDirectory(root);
                            learningWorkspace = await WorkspaceHost.CreateAsync(WorkspaceOptions(root, background: true), ConfigureWorkspaceLogging, _learningLifetime.Token);
                        }
                        else if (!wanted && learningWorkspace is not null)
                        {
                            await learningWorkspace.DisposeAsync(); learningWorkspace = null;
                        }
                    }
                    catch (OperationCanceledException) when (_learningLifetime.IsCancellationRequested) { throw; }
                    catch (Exception ex) { loggerFactory.CreateLogger<AppState>().LogWarning("Learning host will retry: {FailureType}", ex.GetType().Name); }
                    await Task.Delay(TimeSpan.FromSeconds(10), _learningLifetime.Token);
                }
            }
            catch (OperationCanceledException) when (_learningLifetime.IsCancellationRequested) { }
            finally { if (learningWorkspace is not null) await learningWorkspace.DisposeAsync(); }
        });
        Instance = this;
        _emailWatchTask = Task.Run(async () =>
        {
            if (!SupervisorRuntime.OwnsProfile) return;
            try
            {
                var emailApps = new SwarmCode.Hosting.Apps.ConnectedApps(Paths, Vault, loggerFactory.CreateLogger("GoalEmail"));
                var emailDispatcher = new SwarmCode.Hosting.Goals.GoalEmailDispatcher(Sessions, ScheduledRuns, goals.EmailOwnerProfileIdentity);
                var emailMonitor = new SwarmCode.Hosting.Goals.GoalEmailCoordinator(goals,
                    (app, input, token) => emailApps.CallToolAsync(app, "message_watch.wait", input,
                        "Read the mailbox for the goal's saved email dependency.", null, token),
                    emailDispatcher.DispatchAsync);
                await emailMonitor.RunAsync(_learningLifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_learningLifetime.IsCancellationRequested) { }
            catch (Exception exception)
            {
                EmailNotificationError = "Email notifications could not start. Your saved watches are retained. Restart Talavine Code or check the app log for the cause.";
                loggerFactory.CreateLogger<AppState>().LogWarning(exception, "Email notification monitor could not start; saved dependencies were retained.");
                Changed?.Invoke();
            }
        });


        _scheduledRecovery = Task.Run(async () =>
        {
            try
            {
                if (!SupervisorRuntime.OwnsProfile) return;
                if (_vaultBroker is not null && !await _vaultBroker.StartAsync(_learningLifetime.Token).ConfigureAwait(false))
                    throw new InvalidOperationException("The protected worker credential broker could not start.");
                if (scheduledRunHost is SwarmCore.Coding.Scheduling.IScheduledRunRecoveryHost recovery)
                    await recovery.RecoverAsync(Schedules, _learningLifetime.Token).ConfigureAwait(false);
                Schedules.Start();
            }
            catch (OperationCanceledException) when (_learningLifetime.IsCancellationRequested) { }
            catch (Exception ex) { loggerFactory.CreateLogger<AppState>().LogWarning(ex, "Scheduled recovery could not start; saved executions were retained."); }
        });
    }

    /// <summary>A scheduled run in the open repository runs in this window (null sends it to a background workspace).</summary>
    private async Task<ConversationRunner?> OpenScheduledRunnerAsync(string repositoryRoot, string sessionId, CancellationToken ct)
    {
        if (IsOpeningWorkspace || Workspace is not { } workspace || !SameRepository(workspace.RepositoryRoot, repositoryRoot)) return null;
        return await OpenRunnerAsync(sessionId, ct).ConfigureAwait(false);
    }

    private static bool SameRepository(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Per-workspace configuration: repository root, hand-off preference, and the MCP vault bridge for native lanes.</summary>
    private static Dictionary<string, string?> WorkspaceOverrides(string root, AppPreferencesStore preferences, SwarmCodeDataPaths paths, bool background = false)
    {
        var overrides = new Dictionary<string, string?>
        {
            ["Coding:RepositoryRoot"] = root,
            ["CodingLanes:HandOffOnRefusal"] = preferences.Current.HandOffOnRefusal ? "true" : "false",
        };
        SwarmCode.Hosting.Mcp.McpBridgeLocator.AddOverrides(overrides, paths);
        if (background) overrides[SwarmCore.Coding.Agents.AgentTeamOptions.SectionName + ":Enabled"] = "false";
        return overrides;
    }

    /// <summary>BYOK key provider over the protected vault; independent of any open workspace.</summary>
    public SwarmCodeApiKeyProvider ApiKeys { get; }

    /// <summary>The OS keystore in use (DPAPI, Keychain, or none).</summary>
    public IOsKeyStore KeyStore { get; }

    /// <summary>Protected secret vault shared with the console host through the data directory.</summary>
    public ISecretVault Vault { get; }

    public SecretIntake SecretIntake { get; }

    /// <summary>The person's memory (shared with every workspace): controls for Settings &gt; Memory. Never calls a model.</summary>
    public SwarmCore.PersonalMemory.PersonalMemoryService Memory { get; }

    public SwarmCore.PersonalMemory.IPersonalMemoryStore MemoryStore { get; }

    /// <summary>Admin/global options (<c>PersonalMemory</c> section of settings.json).</summary>
    public SwarmCore.PersonalMemory.PersonalMemoryOptions MemoryOptions { get; }

    public SwarmCore.PersonalMemory.MemoryScope MemoryScope { get; }

    /// <summary>Reviewable repository-memory edits proposed by agents.</summary>
    public SwarmCore.Coding.Memory.IRepoMemoryProposalStore RepoMemoryProposals { get; }

    public PasswordCsvImporter PasswordImporter { get; }

    /// <summary>Agents that sessions started (the Agents view). Records survive restarts; running ones resume only on a message.</summary>
    public SwarmCore.Coding.Agents.AgentTeam Agents { get; }

    /// <summary>The person's scheduled runs (the Schedules view). Runs fire while the app is open.</summary>
    public SwarmCore.Coding.Scheduling.CodingScheduler Schedules { get; }

    /// <summary>Runners of scheduled sessions running outside the open workspace.</summary>
    public SwarmCode.Hosting.Scheduling.ScheduledRunWorkspaces ScheduledRuns { get; }
    internal EditorTaskOwners EditorOwners { get; }

    /// <summary>
    /// Self-improvement is a developer feature: compiled into Debug builds only, so a shipped Release build carries no
    /// loop, no capture, no page and no setting, and nothing in settings.json can turn it on. Debug builds still stay
    /// inert unless the executable runs inside a SwarmCode source checkout (or one is configured).
    /// </summary>
    public static bool SelfImprovementAvailable =>
#if DEBUG && !SWARMCODE_DISABLE_SELF_IMPROVEMENT
        true;
#else
        false;
#endif

    /// <summary>The self-improvement loop: works through <see cref="SelfImprovementBacklog"/> while the app is idle. Null outside Debug builds.</summary>
    public SwarmCore.Coding.SelfImprovement.SelfImprovementWorker? SelfImprovement { get; }

    /// <summary>Durable explicit product-feedback backlog. Release does not expose it to automatic capture or workers.</summary>
    public SwarmCore.Coding.SelfImprovement.ISelfImprovementBacklog SelfImprovementBacklog { get; }

    /// <summary>Explicit /bug intake, available without the Debug-only self-improvement lifecycle.</summary>
    internal UserBugIntake UserBugIntake { get; }
    internal SwarmCode.Hosting.Improvement.SwarmCodeVendorBugReporter VendorBugReporter { get; }

    /// <summary>The one way sightings enter the backlog (turns, unknown commands, crash handlers).</summary>
    public SwarmCore.Coding.SelfImprovement.SelfImprovementReporter? SelfImprovementReporter { get; }

    /// <summary>Knows when the person is away and nothing is running, so a cycle may start.</summary>
    public SwarmCore.Coding.SelfImprovement.SelfImprovementIdleGate? SelfImprovementGate { get; }

    /// <summary>Workspace overrides a cycle sets for its session (worktree root plus its build and test checks).</summary>
    public SwarmCode.Hosting.Improvement.SessionWorkspaceOverrides? WorkspaceOverridesForSessions { get; }

    /// <summary>Merges verified fixes, rebuilds the Debug app and restarts SwarmCode on the new build (the page's "Build and relaunch").</summary>
    public SwarmCode.Hosting.Improvement.SwarmCodeRebuild? SelfImprovementRebuild { get; }

    /// <summary>The self-improvement options as settings.json has them right now (read fresh, so a save applies at the next check).</summary>
    public SwarmCore.Coding.SelfImprovement.SelfImprovementOptions SelfImprovementOptions()
        => SwarmCode.Hosting.Improvement.SwarmCodeSelfImprovement.BindOptions(SwarmCodeHostComposer.BuildConfiguration(Paths));

    /// <summary>The person did something (typed, clicked, sent, opened): the idle clock restarts.</summary>
    public void ReportUserActivity() => SelfImprovementGate?.ReportUserActivity();

    private int _applyingGoalRepair;
    public string? GoalRepairActivity { get; private set; }
    private IReadOnlyDictionary<Guid, SwarmCore.Coding.SelfImprovement.SelfImprovementItem> _goalRepairs =
        new Dictionary<Guid, SwarmCore.Coding.SelfImprovement.SelfImprovementItem>();
    private HashSet<Guid> _activatingGoalRepairs = [];
    private SwarmCode.Hosting.Improvement.RelaunchStatus? _goalRepairActivationStatus;

    public string? GoalRepairProgress(SwarmCore.Agent.Continual.ContinualObjectiveSnapshot goal)
    {
        lock (_gate)
        {
            if (!_goalRepairs.TryGetValue(goal.Id, out var item)) return null;
            if (item.Stage != SwarmCore.Coding.SelfImprovement.SelfImprovementStage.InProgress
                && item.GoalRepair?.CanResume(goal, DateTimeOffset.UtcNow) != true) return null;
            if (_goalRepairActivationStatus is { InProgress: true } pending
                && pending.RepairedItems?.Contains(SwarmCode.Hosting.Improvement.RelaunchInstalledFixVerifier.Binding(item)) == true)
                return "Harness update is waiting for its helper to report a result. Saved progress is retained.";
            if (_goalRepairActivationStatus is { BuildExitCode: not null and not 0 } failed
                && failed.RepairedItems?.Contains(SwarmCode.Hosting.Improvement.RelaunchInstalledFixVerifier.Binding(item)) == true)
                return $"Harness update failed during {failed.FailurePhase ?? "installation"} (exit {failed.BuildExitCode}). Saved progress is held; view the repair result.";
            if (_activatingGoalRepairs.Contains(goal.Id)) return GoalRepairActivity;
            return item.Stage switch
            {
                SwarmCore.Coding.SelfImprovement.SelfImprovementStage.InProgress => "Repairing the harness: " + SelfImprovement?.Status,
                SwarmCore.Coding.SelfImprovement.SelfImprovementStage.Queued => "Harness repair saved. " + SelfImprovement?.Status,
                SwarmCore.Coding.SelfImprovement.SelfImprovementStage.Verified => "Harness repair verified; waiting for a safe point to install it.",
                SwarmCore.Coding.SelfImprovement.SelfImprovementStage.Merged => "Harness repair verified; waiting for installation and startup checks.",
                SwarmCore.Coding.SelfImprovement.SelfImprovementStage.NeedsHuman => "Harness repair needs attention: " + item.Note,
                _ => null,
            };
        }
    }

    private bool AutomaticGoalRepairEnabled()
    {
        var options = SelfImprovementOptions();
        return options.Enabled && options.AutoApplyGoalRepairs && !Preferences.Current.SelfImprovementPaused;
    }

    // The existing improvement worker owns source repair. Activation happens only at a natural
    // stopping point and only for exact goal-linked verified items, never the whole backlog.
    private void TryApplyGoalRepair()
    {
        if (SupervisorRuntime is not { OwnsProfile: true } || Interlocked.CompareExchange(ref _applyingGoalRepair, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (SelfImprovementReporter is { } reporter && AutomaticGoalRepairEnabled())
                {
                    var capture = new SwarmCode.Hosting.Improvement.GoalSelfImprovementCoordinator(reporter, Goals,
                        new SwarmCode.Hosting.Improvement.RelaunchInstalledFixVerifier(Paths), paused: () => Preferences.Current.SelfImprovementPaused);
                    foreach (var contact in await GoalMailbox.ListAsync().ConfigureAwait(false))
                        if (await Goals.GetAsync(contact.GoalId).ConfigureAwait(false) is { } goal
                            && SwarmCore.Coding.Goals.CodingGoalPayload.Read(goal).RepairBlocker is not null)
                            await capture.ObserveAsync(goal).ConfigureAwait(false);
                }
                var backlog = await SelfImprovementBacklog.ListAsync().ConfigureAwait(false);
                var activation = SelfImprovementRebuild?.ReadStatus();
                lock (_gate)
                {
                    _goalRepairs = backlog.Where(i => i.GoalRepair is not null)
                        .GroupBy(i => i.GoalRepair!.GoalId).ToDictionary(g => g.Key, g => g.OrderByDescending(i => i.LastSeenUtc).First());
                    _goalRepairActivationStatus = activation;
                }
                Changed?.Invoke();
                if (!AutomaticGoalRepairEnabled()
                    || SelfImprovement is not { IsRunning: false } || SelfImprovementRebuild is not { } rebuild
                    || SelfImprovementGate?.IsIdle(out _) != true) return;
                // The detached helper owns installation and its bounded startup check.
                // A newly started host must acknowledge it before another activation can begin.
                if (rebuild.ReadStatus() is { InProgress: true }) return;
                var goals = new SwarmCode.Hosting.Goals.FileCodingGoalStore(Paths);
                await new SwarmCode.Hosting.Improvement.GoalRepairActivationFeedback(Paths, SelfImprovementBacklog,
                    goals, SelfImprovementOptions, () => Preferences.Current.SelfImprovementPaused)
                    .RequeueAsync().ConfigureAwait(false);
                backlog = await SelfImprovementBacklog.ListAsync().ConfigureAwait(false);
                var items = backlog
                    .Where(i => i.GoalRepair is not null && i.Stage is SwarmCore.Coding.SelfImprovement.SelfImprovementStage.Verified
                        or SwarmCore.Coding.SelfImprovement.SelfImprovementStage.Merged)
                    .ToArray();
                if (items.Length == 0) return;
                var eligible = new HashSet<string>(StringComparer.Ordinal);
                var continuation = new SwarmCode.Hosting.Improvement.GoalSelfImprovementCoordinator(SelfImprovementReporter!, goals,
                    new SwarmCode.Hosting.Improvement.RelaunchInstalledFixVerifier(Paths), paused: () => Preferences.Current.SelfImprovementPaused);
                foreach (var item in items)
                {
                    if (!await Supervision.AllowsRepairAsync(item.GoalRepair!.GoalId).ConfigureAwait(false)) continue;
                    if (item.Stage == SwarmCore.Coding.SelfImprovement.SelfImprovementStage.Merged
                        && await continuation.ContinueInstalledAsync(item.GoalRepair!.GoalId, OpenRunnerAsync).ConfigureAwait(false)) return;
                    var goal = await goals.GetAsync(item.GoalRepair!.GoalId).ConfigureAwait(false);
                    if (goal is not null && item.GoalRepair.CanResume(goal, DateTimeOffset.UtcNow)
                        && (await goals.GetLatestForConversationAsync(goal.PartitionKey, goal.ConversationId).ConfigureAwait(false))?.Id == goal.Id) eligible.Add(item.Id);
                }
                if (eligible.Count == 0) return;
                lock (_gate) _activatingGoalRepairs = items.Where(i => eligible.Contains(i.Id)).Select(i => i.GoalRepair!.GoalId).ToHashSet();
                var plan = rebuild.Plan(OperatingSystem.IsWindows());
                if (!plan.Possible) { GoalRepairActivity = plan.Message; Changed?.Invoke(); return; }
                if (!AutomaticGoalRepairEnabled() || SelfImprovement?.IsRunning == true
                    || SelfImprovementGate?.IsIdle(out _) != true) return;
                GoalRepairActivity = "Installing a verified harness repair; saved goals and completed actions are retained.";
                Changed?.Invoke();
                var merged = await rebuild.MergeVerifiedAsync(plan.RepositoryRoot!, itemIds: eligible).ConfigureAwait(false);
                if (!merged.Any(o => o.Merged))
                {
                    GoalRepairActivity = merged.FirstOrDefault()?.Message ?? "The verified repair could not be merged yet.";
                    Changed?.Invoke(); return;
                }
                // Exclude new turns before the final idle check. A racing existing turn wins
                // admission and postpones restart; a user message stays saved in its queue.
                var restart = _runAdmission.TryQuiesce();
                if (restart is null) return;
                System.Diagnostics.Process? helper = null;
                string? preparedAttempt = null;
                var launchInvoked = false;
                try
                {
                    if (!AutomaticGoalRepairEnabled() || SelfImprovement?.IsRunning == true
                        || SelfImprovementGate?.IsIdle(out _) != true) return;
                    var script = rebuild.WriteRelaunchScript(plan, Environment.ProcessId,
                        merged.Where(o => o.Merged).Select(o => o.Item.Title).ToArray());
                    preparedAttempt = rebuild.ReadStatus()?.AttemptId;
                    if (!await SupervisorRuntime.ExitAsync(SwarmCore.Coding.Supervision.SupervisorExit.Maintenance).ConfigureAwait(false)) return;
                    await DesktopPlatform.InvokeAsync(() =>
                    {
                        if (!AutomaticGoalRepairEnabled() || SelfImprovement?.IsRunning == true
                            || SelfImprovementGate?.IsIdle(out _) != true) return;
                        // Capture the actual process handle before asking the OS to quit.
                        // If quit is refused, keep admission closed until this helper exits.
                        launchInvoked = true;
                        helper = rebuild.StartRelaunchTracked(script);
                        DesktopPlatform.Quit();
                    }).ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        if (helper is not null)
                        {
                            await helper.WaitForExitAsync().ConfigureAwait(false);
                            GoalRepairActivity = helper.ExitCode == 125
                                ? "Harness repair retained. Restart was postponed because the app did not close."
                                : $"Harness repair helper exited ({helper.ExitCode}); see the rebuild result before continuation.";
                            Changed?.Invoke();
                        }
                    }
                    finally { var helperPostponed = helper?.HasExited == true && helper.ExitCode == 125;
                        helper?.Dispose(); restart.Dispose();
                        if (helper is null && !launchInvoked && preparedAttempt is not null)
                        {
                            await rebuild.AbortPreparedAsync(preparedAttempt).ConfigureAwait(false);
                            await SupervisorRuntime.ExitAsync(SwarmCore.Coding.Supervision.SupervisorExit.Running).ConfigureAwait(false);
                        }
                        else if (helperPostponed && !_disposing)
                            await SupervisorRuntime.ExitAsync(SwarmCore.Coding.Supervision.SupervisorExit.Running).ConfigureAwait(false); }
                }
            }
            catch (Exception error)
            {
                GoalRepairActivity = "Harness repair is retained, but activation needs attention: " + error.Message;
                Changed?.Invoke();
            }
            finally
            {
                lock (_gate) _activatingGoalRepairs.Clear();
                Interlocked.Exchange(ref _applyingGoalRepair, 0);
                Changed?.Invoke();
            }
        });
    }

    /// <summary>What is going on in the app that should keep a self-improvement cycle from starting. Empty = idle.</summary>
    public IReadOnlyList<string> BusyReasons()
    {
        var reasons = new List<string>();
        // A debugging session is the developer's own work in progress: a cycle never starts under it, unless the launch
        // profile is the self-improvement one (Coding:SelfImprovement:AllowUnderDebugger, set through SWARMCODE_ env).
        if (System.Diagnostics.Debugger.IsAttached && !SelfImprovementOptions().AllowUnderDebugger) reasons.Add("A debugger is attached.");
        if (IsOpeningWorkspace) reasons.Add("A repository is being opened.");
        var cycleSession = SelfImprovement?.ActiveSessionId;
        int running;
        lock (_gate) running = _runners.Values.Count(r => r.IsRunning || (r.QueuedMessages.Count > 0 && !r.QueuePaused));
        running += ScheduledRuns.BackgroundRunners.Count(r => r.ConversationId != cycleSession && r.IsRunning);
        if (running > 0) reasons.Add(running == 1 ? "A session is working." : $"{running} sessions are working.");
        var agents = Agents.RunningCount;
        if (agents > 0) reasons.Add(agents == 1 ? "An agent is working." : $"{agents} agents are working.");
        var shells = Workspace?.Services.GetService<SwarmCore.Coding.Tools.BackgroundShell.BackgroundShellManager>()?.RunningCount ?? 0;
        if (shells > 0) reasons.Add(shells == 1 ? "A background shell is running." : $"{shells} background shells are running.");
        var scheduled = Schedules.ActiveRunCount;
        if (scheduled > 0) reasons.Add(scheduled == 1 ? "A scheduled run is going." : $"{scheduled} scheduled runs are going.");
        return reasons;
    }

    public void ClearError()
    {
        LastError = null;
        Changed?.Invoke();
    }

    // At most one ticket per open conversation. The saved snapshot is the durable checkpoint; this
    // process-local capability cannot grant Resume authority after a crash or an explicit reopen.
    private sealed record RuntimeGoalHandoff(SwarmCore.Agent.Continual.ContinualObjectiveSnapshot Goal,
        SwarmCore.Coding.Routing.CodingTurnRequest Request, Guid Scope, Func<bool> IsCurrent);
    private readonly Dictionary<string, RuntimeGoalHandoff> _runtimeGoalHandoffs = new();

    bool SwarmCore.Coding.Goals.ICodingGoalRuntimeHandoff.TryYield(
        SwarmCore.Coding.Routing.CodingTurnRequest request, SwarmCore.Agent.Continual.ContinualObjectiveSnapshot goal)
    {
        lock (_gate)
        {
            // Scheduled/background leases have their own completion owner. Leave them intact;
            // their active work remains a reload blocker through the existing admission contract.
            if (_disposing || !_settingsReload.IsPending || Workspace is not { } workspace
                || goal.Mission is not null || goal.PausedByParentId is not null || goal.ExternalDependency is not null
                || goal.TargetClarification is not null || goal.ConstraintConflict is not null || goal.IntegrationConflict is not null
                || Agents.WorkingCount > 0 || Schedules.ActiveRunCount > 0 || ScheduledRuns.TryGetRunner(request.ConversationId) is not null
                || !_runners.TryGetValue(request.ConversationId, out var runner)
                || runner.CaptureRuntimeHandoff(goal.Id) is not { } current) return false;
            _runtimeGoalHandoffs[request.ConversationId] = new(goal, request, workspace.RuntimeReloadScope, current);
            return true;
        }
    }

    private async Task ContinueRuntimeGoalsAsync()
    {
        // Serialize replacement and continuation admission, including a newer saved edit arriving
        // while runners are being reopened. Never lose a ticket to a concurrently retired runner.
        await _workspaceGate.WaitAsync(_learningLifetime.Token).ConfigureAwait(false);
        try
        {
            RuntimeGoalHandoff[] pending;
            lock (_gate)
            {
                if (_disposing || _settingsReload.IsPending) return;
                pending = _runtimeGoalHandoffs.Values.ToArray();
            }
            foreach (var handoff in pending)
            {
                if (_disposing || _settingsReload.IsPending) return;
                if (!handoff.IsCurrent() || Workspace?.RuntimeReloadScope != handoff.Scope)
                {
                    lock (_gate)
                        if (ReferenceEquals(_runtimeGoalHandoffs.GetValueOrDefault(handoff.Request.ConversationId), handoff))
                            _runtimeGoalHandoffs.Remove(handoff.Request.ConversationId);
                    continue;
                }
                var runner = await OpenRunnerAsync(handoff.Request.ConversationId, _learningLifetime.Token).ConfigureAwait(false);
                if (runner is null) continue;
                if (_settingsReload.IsPending) return;
                // A later saved edit is handled by the next normal pre-claim boundary, not by
                // cancelling an admitted continuation and losing its capability.
                bool Current() => !_disposing && handoff.IsCurrent() && runner.RuntimeHandoffBirthControlFence()
                    && Workspace?.RuntimeReloadScope == handoff.Scope;
                await runner.TryContinueHostOwnedGoalAsync(handoff.Goal.Id, handoff.Goal.Version,
                    _ => Task.FromResult(Current()), _learningLifetime.Token,
                    handoff.Request.Permissions?.Mode ?? SwarmCore.Coding.Permissions.CodingPermissionMode.Auto,
                    handoff.Request.AllowHandOff, handoff.Request.LaneName, handoff.Request.ModelOverride).ConfigureAwait(false);
                // A changed durable version/control is deliberately not retried or rewritten.
                lock (_gate)
                    if (ReferenceEquals(_runtimeGoalHandoffs.GetValueOrDefault(handoff.Request.ConversationId), handoff))
                        _runtimeGoalHandoffs.Remove(handoff.Request.ConversationId);
            }
        }
        finally { _workspaceGate.Release(); }
    }

    private readonly SwarmCode.Hosting.Settings.SettingsActivation _settingsActivation = new() { AppliesWhenIdle = true };
    private void OnSettingsActivityChanged() { Changed?.Invoke(); ApplyPendingSettings(); }
    private void OnEditorOwnerPublished() { if (!_disposing) Changed?.Invoke(); }
    private void OnRuntimeWorkChanged() { _settingsReload.ActivityChanged(); ApplyPendingSettings(); }
    private void RequestSettingsReload() { _settingsReload.Request(); NotifySetupChanged(); ApplyPendingSettings(); }
    private void ApplyPendingSettings()
    {
        if (_disposing || !_settingsReload.IsPending || Interlocked.CompareExchange(ref _settingsCheckQueued, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            Interlocked.Exchange(ref _settingsCheckQueued, 0);
            TryApplyPendingSettings();
        });
    }

    private void TryApplyPendingSettings()
    {
        lock (_gate)
        {
            if (_disposing || !_settingsReload.IsPending || HasActiveOrQueuedWork
                || _settingsReload.TryBegin() is not { } attempt) return;
            _settingsReloadTask = Task.Run(async () =>
            {
                var applied = false;
                var failed = false;
                try
                {
                    await _workspaceGate.WaitAsync(_learningLifetime.Token).ConfigureAwait(false);
                    try
                    {
                        if (HasActiveOrQueuedWork) return;
                        var revision = _runtimeWork.Revision;
                        var previousHost = Workspace?.Services.GetService<SwarmCode.Hosting.Agents.SwarmCodeAgentHost>();
                        SwarmCore.Coding.RuntimeWorkAdmission.ChangeLease? change = null;
                        applied = await Workspaces.ReloadWhenIdleAsync(() =>
                        {
                            var admission = _runtimeWork.TryBeginChange(revision);
                            if (admission is null) return null;
                            // Admission excludes new starts; inspect every persistent busy state again
                            // immediately before the old workspace can be retired.
                            if (!_disposing && !HasActiveOrQueuedWork) return change = admission;
                            admission.Dispose();
                            return null;
                        }, () => EditorOwners.ReloadAsync(change!, CloseRunnersAsync, _learningLifetime.Token),
                            () => { if (previousHost is not null) Agents.AttachHost(previousHost); },
                            committed =>
                            {
                                var memoryOptions = committed.MemoryOptions;
                                MemoryOptions.Enabled = memoryOptions.Enabled; MemoryOptions.FunctionType = memoryOptions.FunctionType;
                                MemoryOptions.PrivacyClass = memoryOptions.PrivacyClass; MemoryOptions.RouteProvider = memoryOptions.RouteProvider; MemoryOptions.RouteModel = memoryOptions.RouteModel;
                                MemoryOptions.Admission = memoryOptions.Admission; MemoryOptions.Digest = memoryOptions.Digest;
                                MemoryOptions.Consolidation = memoryOptions.Consolidation; MemoryOptions.Recall = memoryOptions.Recall;
                                LastError = null;
                                applied = true; // Retirement failure cannot undo an already committed runtime.
                            },
                            _learningLifetime.Token, () => EditorOwners.HasOwners).ConfigureAwait(false);
                        if (applied)
                        {
                            LastError = null;
                            DesktopHost.LogToFile("Saved runtime settings applied after active work finished.");
                        }
                    }
                    finally { _workspaceGate.Release(); }
                }
                catch (OperationCanceledException) when (!applied) { /* Retain the saved request; shutdown or a later lifecycle owns retry. */ }
                catch (Exception ex)
                {
                    failed = !applied;
                    LastError = applied
                        ? "Settings applied, but cleanup of the previous workspace failed: " + ex.Message
                        : "Settings were saved, but the workspace could not reload: " + ex.Message;
                    Changed?.Invoke();
                }
                finally
                {
                    var retry = _settingsReload.Finish(attempt, applied, failed);
                    if (applied || failed) NotifySetupChanged();
                    Changed?.Invoke();
                    // Own reload completion/false/error is not an activity transition. In particular,
                    // a permanent configuration error must not create a background retry loop.
                    if (retry) ApplyPendingSettings();
                    if (applied && !_settingsReload.IsPending)
                    {
                        try { await ContinueRuntimeGoalsAsync().ConfigureAwait(false); }
                        catch (OperationCanceledException) when (_disposing) { }
                        catch (Exception ex)
                        {
                            LastError = "Settings applied, but the saved goal could not continue: " + ex.Message;
                            Changed?.Invoke();
                        }
                    }
                }
            });
        }
    }

    public SwarmCodeDataPaths Paths { get; }
    /// <summary>The profile's goal inventory (storage inspection and compaction; execution goes through each workspace's host).</summary>
    public SwarmCode.Hosting.Goals.FileCodingGoalStore Goals { get; }
    public SwarmCore.Agent.Communication.IGoalMailbox GoalMailbox { get; }
    /// <summary>What each goal has done, derived from its saved receipts.</summary>
    public SwarmCore.Coding.Goals.ICodingGoalLedger GoalLedger { get; }
    private SwarmCore.Coding.Observability.ICodingGoalProgressReader? _goalProgressReader;
    public SwarmCore.Coding.Observability.ICodingGoalProgressReader GoalProgressReader => _goalProgressReader ??=
        new SwarmCode.Hosting.Goals.GoalProgressReader(Goals, GoalResults, GoalReports, GoalLedger, SelfImprovementBacklog,
            id => TryGetRunner(id)?.ObservedModelRoutes ?? []);
    /// <summary>The owner-facing results each goal's worker records: posts, messages, emails, submissions, releases.</summary>
    public SwarmCore.Agent.Communication.IGoalResultLedger GoalResults { get; }
    public SwarmCore.Agent.Communication.IGoalReportLedger GoalReports { get; }
    public string? GoalMailboxConnectionError { get; private set; }
    public AppPreferencesStore Preferences { get; }
    public WorkspaceSessionCatalog Sessions { get; }

    /// <summary>Saved sessions across every repository, with their turns, for the History view (no workspace needed).</summary>
    public ConversationHistorySource History { get; }
    public SwarmCode.Hosting.Comparison.FileSideBySideWinStore ComparisonWins { get; }
    public UserSettingsFile UserSettings { get; }
    public WorkspaceHostManager Workspaces { get; }
    public UiPermissionBroker PermissionBroker => _broker;

    public SessionComposerDraftHost ComposerDrafts { get; }
    partial void InitializeWebChatDrafts();
    partial void ClearWebChatDrafts(string? sessionId);

    public WorkspaceHost? Workspace => Workspaces.Current;

    public ModelSelectionCatalog CreateModelSelectionCatalog() => new(new SwarmCodeHostOptions
    {
        RepositoryRoot = RepositoryRoot ?? Paths.RootDirectory,
        DataPaths = Paths,
        Configuration = SwarmCodeHostComposer.BuildConfiguration(Paths),
        ConfigureServices = services =>
        {
            services.AddSingleton(_desktopReads);
            services.AddSingleton(Vault);
            services.AddSingleton(KeyStore);
            services.AddSingleton<SwarmCore.LlmRouting.Configuration.ILlmApiKeyProvider>(ApiKeys);
        }
    });
    public string? RepositoryRoot => Workspace?.RepositoryRoot;
    public bool HasProject => RepositoryRoot is { } root && !Paths.IsChatWorkspace(root);
    public string SessionListRoot => RepositoryRoot ?? Paths.ChatWorkspaceDirectory;
    public string ProjectName(string? root) => Paths.IsChatWorkspace(root) || root is null ? "No project" : AppNavigation.FolderName(root);
    public bool IsOpeningWorkspace { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Raised on any thread when workspace, sessions, or preferences change. Components marshal to the renderer.</summary>
    public event Action? Changed;
    // Setup depends on persisted choices and the active, already-observed runtime. Chat output shares
    // Changed with many other consumers and must never start setup metadata reads.
    internal event Action? SetupChanged;
    private long _setupRevision;
    private WorkspaceHost? _lastSetupWorkspace;
    internal (long Revision, WorkspaceHost? Workspace, bool Pending) SetupIdentity =>
        (Interlocked.Read(ref _setupRevision), Workspace, RuntimeSettingsReloadPending);

    private void NotifySetupChanged()
    {
        Interlocked.Increment(ref _setupRevision);
        SetupChanged?.Invoke();
    }

    private void OnPreferencesChanged() { NotifySetupChanged(); Changed?.Invoke(); }

    /// <summary>Opens (or rebuilds) the runtime for a repository. Running turns in the previous workspace are cancelled.</summary>
    public async Task<bool> OpenWorkspaceAsync(string repositoryRoot, CancellationToken ct = default, bool requireIdleForeground = false)
    {
        await _workspaceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var work = _runtimeWork.TryEnter();
            if (requireIdleForeground && (work is null || HasForegroundWork))
                throw new InvalidOperationException("Other work is active in the open folder. Pause it or wait for it to finish before opening this goal.");
            return await Task.Run(() => OpenWorkspaceCoreAsync(repositoryRoot, ct), ct).ConfigureAwait(false);
        }
        finally { _workspaceGate.Release(); }
    }

    private async Task<bool> OpenWorkspaceCoreAsync(string repositoryRoot, CancellationToken ct)
    {
        ReportUserActivity();
        lock (_gate) _runtimeGoalHandoffs.Clear();
        IsOpeningWorkspace = true;
        LastError = null;
        Changed?.Invoke();
        try
        {
            if (_vaultBroker is not null) await _vaultBroker.StartAsync(ct).ConfigureAwait(false);
            // The closing workspace's agents are interrupted first (they resume on a message), so the runner cancellation
            // that follows does not record them as stopped by the person. The new workspace attaches its own host before
            // the old one is disposed, which is why the old host's own StopAsync detach would otherwise find itself unbound.
            if (Workspace?.Services.GetService<SwarmCode.Hosting.Agents.SwarmCodeAgentHost>() is { } closingHost)
                Agents.DetachHost(closingHost, interruptRunning: true);
            await CloseRunnersAsync().ConfigureAwait(false);
            await Workspaces.OpenAsync(repositoryRoot, ct).ConfigureAwait(false);
            ComposerDrafts.Store.Clear();
            ClearWebChatDrafts(null);
            await Sessions.RememberRepositoryAsync(repositoryRoot, ct).ConfigureAwait(false);
            Preferences.Update(p => p.LastRepositoryRoot = Workspaces.Current!.RepositoryRoot);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
            DesktopHost.LogToFile($"Open workspace failed: {ex}");
            return false;
        }
        finally
        {
            IsOpeningWorkspace = false;
            Changed?.Invoke();
        }
    }

    /// <summary>Closes the selected project, retaining its files and saved chats.</summary>
    public async Task CloseProjectAsync(CancellationToken ct = default)
    {
        await _workspaceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var work = _runtimeWork.TryEnter();
            await Task.Run(async () =>
            {
                ReportUserActivity();
                lock (_gate) _runtimeGoalHandoffs.Clear();
                IsOpeningWorkspace = true;
                LastError = null;
                Changed?.Invoke();
                try
                {
                    if (Workspace?.Services.GetService<SwarmCode.Hosting.Agents.SwarmCodeAgentHost>() is { } host)
                        Agents.DetachHost(host, interruptRunning: true);
                    await CloseRunnersAsync().ConfigureAwait(false);
                    await Workspaces.CloseAsync().ConfigureAwait(false);
                    ComposerDrafts.Store.Clear();
                    ClearWebChatDrafts(null);
                    Preferences.Update(p => { p.LastRepositoryRoot = null; p.LastSessionId = null; });
                }
                finally { IsOpeningWorkspace = false; Changed?.Invoke(); }
            }, ct).ConfigureAwait(false);
        }
        finally { _workspaceGate.Release(); }
    }

    public bool RuntimeSettingsReloadPending => _settingsReload.IsPending;
    internal (bool Pending, bool Failed) RuntimeSettingsReloadStatus => _settingsReload.Status;
    public string RuntimeSettingsReloadMessage => _settingsActivation.Message;

    /// <summary>
    /// Requests activation of saved runtime settings. True means accepted, including deferred
    /// activation while work is busy. Only an explicit project Open/Close cancels existing work.
    /// </summary>
    public Task<bool> ReloadWorkspaceAsync(CancellationToken ct = default)
    {
        RequestSettingsReload();
        return ct.IsCancellationRequested ? Task.FromCanceled<bool>(ct) : Task.FromResult(true);
    }

    public async Task UpdateProviderKeyAsync(string provider, string? key)
    {
        if (key is null) await ApiKeys.ClearApiKeyAsync(provider).ConfigureAwait(false);
        else await ApiKeys.SetApiKeyAsync(provider, key).ConfigureAwait(false);
        // A first editor host may already be preparing while no owner or foreground workspace is published.
        RequestSettingsReload();
    }

    public async Task<WorkspaceSessionInfo> NewSessionAsync(CancellationToken ct = default)
    {
        await _workspaceGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var work = _runtimeWork.TryEnter();
            if (Workspace is null)
            {
                await Task.Run(() => Directory.CreateDirectory(Paths.ChatWorkspaceDirectory), ct).ConfigureAwait(false);
                if (!await Task.Run(() => OpenWorkspaceCoreAsync(Paths.ChatWorkspaceDirectory, ct), ct).ConfigureAwait(false))
                    throw new InvalidOperationException(LastError ?? "Could not start the chat workspace.");
            }
            var root = RepositoryRoot!;
            var (lane, model, selected) = DefaultSessionModel();
            var session = await Sessions.CreateAsync(root, laneName: lane, ct: ct,
                model: model, userSelected: selected).ConfigureAwait(false);
            Preferences.Update(p => p.LastSessionId = session.Id);
            return session;
        }
        finally { _workspaceGate.Release(); }
    }

    private (string? Lane, string? Model, bool Selected) DefaultSessionModel()
    {
        var preferences = Preferences.Current;
        var lane = preferences.DefaultLane ?? Workspace?.LaneOptions.DefaultLane;
        var model = preferences.DefaultLane is not null
            ? preferences.DefaultModel ?? Workspace?.Lanes.FirstOrDefault(l => l.Name == lane)?.Model : null;
        return (lane, model, preferences.DefaultLane is not null);
    }

    /// <summary>Opens a new chat and sends the person's own request in it, as the Settings and setup "just ask" boxes do.</summary>
    public async Task<WorkspaceSessionInfo> StartChatAsync(string request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request)) throw new ArgumentException("Type what you would like changed.", nameof(request));
        var session = await NewSessionAsync(ct).ConfigureAwait(false);
        var runner = await GetRunnerAsync(session.Id, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("The chat could not open.");
        var prefs = Preferences.Current;
        if (!runner.TrySend(request.Trim(), session.LaneName, prefs.Mode, prefs.HandOffOnRefusal, session.Selection?.Model ?? prefs.DefaultModel))
            throw new InvalidOperationException("The request was not sent. Open the chat and try again.");
        return session;
    }

    /// <summary>Saved setup choices and any already observed fallback inventory, without a provider request.</summary>
    public Task<SetupStatus> ReadSetupStatusAsync(CancellationToken ct = default)
        => SetupStatus.ReadAsync(Paths, new UserSettingsFile(Paths), ApiKeys.HasConfiguredApiKeyAsync, ct: ct, preferences: Preferences.Current,
            live: RuntimeSettingsReloadPending ? null : Workspace?.Services.GetService<OllamaCodingLaneSource>());

    /// <summary>Gets the runner for a session in the open workspace, loading its history on first use.</summary>
    public async Task<ConversationRunner?> GetRunnerAsync(string sessionId, CancellationToken ct = default)
    {
        var runner = await OpenRunnerAsync(sessionId, ct).ConfigureAwait(false);
        if (runner is not null) Preferences.Update(p => p.LastSessionId = sessionId);
        return runner;
    }

    // Agents open their sessions' runners without changing which session the person last looked at.
    Task<ConversationRunner?> SwarmCode.Hosting.Agents.IConversationRunnerSource.GetRunnerAsync(string conversationId, CancellationToken ct)
        => OpenRunnerAsync(conversationId, ct);

    private Task<ConversationRunner?> OpenRunnerAsync(string sessionId, CancellationToken ct)
        => Task.Run(() => OpenRunnerCoreAsync(sessionId, ct), ct);

    private async Task<ConversationRunner?> OpenRunnerCoreAsync(string sessionId, CancellationToken ct)
    {
        using var admission = await _runtimeWork.EnterAsync(ct).ConfigureAwait(false);
        // A scheduled run in a background workspace owns its session's runner until the session is idle.
        if (EditorOwners.Find(sessionId) is { } editor) return editor;
        if (ScheduledRuns.TryGetRunner(sessionId) is { } scheduled) return scheduled;
        var workspace = Workspace;
        if (workspace is null) return null;
        ConversationRunner? runner;
        Task? loading = null;
        TaskCompletionSource? load = null;
        lock (_gate)
        {
            if (!_runners.TryGetValue(sessionId, out runner))
            {
                runner = workspace.OpenSession(sessionId);
                _runners[sessionId] = runner;
                load = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _loading[sessionId] = load.Task;
            }
            else _loading.TryGetValue(sessionId, out loading);
        }
        if (load is not null)
        {
            try
            {
                runner.Changed += () => { Changed?.Invoke(); ApplyPendingSettings(); };
                // Every runner reports its turns: agents' turns settle them, and a parent's idle moment receives their results.
                var agents = workspace.Services.GetService<SwarmCode.Hosting.Agents.SwarmCodeAgentHost>();
                agents?.Observe(runner);
                // The load is not tied to the caller's token: a page that navigates away must not leave a half-read runner behind.
                try { await runner.LoadHistoryAsync(CancellationToken.None).ConfigureAwait(false); }
                catch
                {
                    lock (_gate) _runners.Remove(sessionId);
                    agents?.Forget(runner);
                    await runner.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
                // SessionStart hooks: "new" for a session with no history yet, "resume" for one being reopened. Their
                // context rides in front of the session's next message. Never throws; warnings become notices.
                await runner.RunSessionStartHooksAsync(runner.Entries.Count == 0 ? "new" : "resume").ConfigureAwait(false);
                try { await runner.PublishDesktopControlAsync(discoveryDirectory: _editorDiscoveryDirectory).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // The existing desktop owner remains usable if OS endpoint publication is unavailable.
                    workspace.Services.GetService<ILogger<AppState>>()?.LogWarning(ex, "Editor control is unavailable for {SessionId}.", sessionId);
                }
                load.SetResult();
            }
            catch (Exception ex)
            {
                load.SetException(ex);
                throw;
            }
            finally { lock (_gate) _loading.Remove(sessionId); }
        }
        // A second caller (the page and an agent host opening the same session at once) waits for the first load
        // instead of sending to a runner whose history is still being read.
        else if (loading is not null) await loading.WaitAsync(ct).ConfigureAwait(false);
        return runner;
    }

    private readonly Dictionary<string, Task> _loading = new();

    public ConversationRunner? TryGetRunner(string sessionId)
    {
        if (EditorOwners.Find(sessionId) is { } editor) return editor;
        if (ScheduledRuns.TryGetRunner(sessionId) is { } scheduled) return scheduled;
        lock (_gate) return _runners.GetValueOrDefault(sessionId);
    }

    public bool AnyTurnRunning
    {
        get { lock (_gate) return _runners.Values.Any(r => r.IsRunning); }
    }

    /// <summary>Optional invitations never compete with foreground, queued or background work.</summary>
    public bool HasActiveOrQueuedWork
        => HasForegroundWork || _runtimeWork.HasReservations || Schedules.ActiveRunCount > 0 || ScheduledRuns.HasActiveOrQueuedWork || EditorOwners.HasActiveOrQueuedWork;

    private bool HasForegroundWork
    {
        get
        {
            lock (_gate)
                if (_loading.Count > 0 || _runners.Values.Any(r => r.HasActiveOrQueuedWork)) return true;
            return IsOpeningWorkspace || Agents.WorkingCount > 0
                || (Workspace?.Services.GetService<SwarmCore.Coding.Tools.BackgroundShell.BackgroundShellManager>()?.RunningCount ?? 0) > 0;
        }
    }

    private void OnWorkspaceActivityChanged()
    {
        var workspace = Workspace;
        if (!ReferenceEquals(Interlocked.Exchange(ref _lastSetupWorkspace, workspace), workspace)) NotifySetupChanged();
        var shells = Workspace?.Services.GetService<SwarmCore.Coding.Tools.BackgroundShell.BackgroundShellManager>();
        if (!ReferenceEquals(shells, _activityShells))
        {
            if (_activityShells is not null) _activityShells.Changed -= OnShellActivityChanged;
            _activityShells = shells;
            if (_activityShells is not null) _activityShells.Changed += OnShellActivityChanged;
        }
        Changed?.Invoke();
    }

    private void OnShellActivityChanged(SwarmCore.Coding.Tools.BackgroundShell.BackgroundShellChange change)
    {
        // Output already has its own coalesced view. Only lifecycle changes affect invitation availability.
        if (change.Kind != SwarmCore.Coding.Tools.BackgroundShell.BackgroundShellChangeKind.Output)
        {
            Changed?.Invoke();
            ApplyPendingSettings();
        }
    }

    /// <summary>
    /// Deletes a session and its agents' sessions. An isolated agent's worktree is removed only when it is clean and its
    /// branch is merged; otherwise it is kept and the returned notes say where (empty when there is nothing to report).
    /// </summary>
    public async Task<IReadOnlyList<string>> DeleteSessionAsync(string sessionId, CancellationToken ct = default)
    {
        // Reject a foreign owner before touching any child, shell, checkpoint, draft or store.
        var ownership = new FileTaskOwnership(Paths);
        var existing = TryGetRunner(sessionId);
        using var deletion = existing is null ? ownership.Acquire(sessionId) : null;
        using var authority = existing?.BeginTaskMaintenance() ?? ownership.Bind(deletion!);
        var notes = new List<string>();
        if ((await Sessions.GetAsync(sessionId, ct).ConfigureAwait(false))?.TaskWorktree is { } taskWorktree
            && Directory.Exists(taskWorktree.Worktree.Path))
            notes.Add($"Kept the worktree at {taskWorktree.Worktree.Path}. It is available when starting a new worktree task.");
        // A session's agents go with it: stop them, then delete their sessions first.
        foreach (var child in (await Sessions.ListAsync(ct: ct).ConfigureAwait(false)).Where(s => s.ParentSessionId == sessionId).ToList())
            notes.AddRange(await DeleteSessionAsync(child.Id, ct).ConfigureAwait(false));
        ConversationRunner? runner;
        if (Agents.Get(sessionId) is { } agent)
        {
            if (!agent.IsTerminal) { try { await Agents.CancelAsync(null, sessionId, ct).ConfigureAwait(false); } catch (InvalidOperationException) { } }
            // The agent's runner stops before its worktree is checked, so no tool is still writing there.
            lock (_gate) _runners.Remove(sessionId, out runner);
            if (runner is not null) await runner.DisposeAsync().ConfigureAwait(false);
            var forgotten = await Agents.ForgetWithCleanupAsync(sessionId, ct, force: true).ConfigureAwait(false);
            if (forgotten.Worktree is { Removed: false } kept) notes.Add(kept.Message);
        }
        if (ScheduledRuns.TryGetRunner(sessionId) is { } scheduled)
            await scheduled.DisposeAsync().ConfigureAwait(false);
        await EditorOwners.CloseAsync(sessionId).ConfigureAwait(false);
        lock (_gate) _runners.Remove(sessionId, out runner);
        if (runner is not null) await runner.DisposeAsync().ConfigureAwait(false);
        // The actual task owner drains its runs on disposal. Cover legacy foreground agent shells when no runner owned the task.
        if (existing is null && Workspace?.Services.GetService(typeof(SwarmCore.Coding.Tools.BackgroundShell.BackgroundShellManager)) is SwarmCore.Coding.Tools.BackgroundShell.BackgroundShellManager shells)
            await Task.Run(() => shells.StopAll(sessionId), ct).ConfigureAwait(false);
        (Workspace?.Services.GetService(typeof(SwarmCore.Agent.Runtime.IPermissionBroker)) as UiPermissionBroker)?.ClearConversation(sessionId);
        // The session's undo checkpoints (private git refs in its repository) go with it; best effort.
        if (await Sessions.GetAsync(sessionId, ct).ConfigureAwait(false) is { } info
            && Workspace?.Services.GetService(typeof(SwarmCore.Coding.Checkpoints.TurnCheckpointService)) is SwarmCore.Coding.Checkpoints.TurnCheckpointService checkpoints)
        {
            try { await Task.Run(() => checkpoints.DeleteConversationAsync(info.RepositoryRoot, sessionId, ct), ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { DesktopHost.LogToFile($"Could not delete undo checkpoints of {sessionId}: {ex.Message}"); }
        }
        ComposerDrafts.Store.RemoveConversation(sessionId);
        ClearWebChatDrafts(sessionId);
        await Sessions.DeleteAsync(sessionId, ct).ConfigureAwait(false);
        await Task.Run(() => Sessions.FinishDeletedTaskCleanupAsync(sessionId, Workspace?.Services, ct), ct).ConfigureAwait(false);
        // A kept worktree is the person's work: say where it is (the toast is dismissible).
        if (notes.Count > 0) LastError = string.Join(" ", notes);
        Changed?.Invoke();
        return notes;
    }

    private async Task CloseRunnersAsync(Action<ConversationRunner>? retire = null)
    {
        List<ConversationRunner> runners;
        lock (_gate) { runners = _runners.Values.ToList(); _runners.Clear(); }
        foreach (var r in runners)
            if (retire is null) r.Dispose(); else retire(r);
        foreach (var r in runners) await r.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate) _disposing = true;
        EditorOwners.OwnerPublished -= OnEditorOwnerPublished;
        _goalHostLifetime?.BeginShutdown();
        if (_ollamaDownloads is not null)
        {
            _ollamaDownloads.AdmissionChanged -= NotifySetupChanged;
            await _ollamaDownloads.DisposeAsync().ConfigureAwait(false);
        }
        await SupervisorRuntime.ExitAsync(SwarmCore.Coding.Supervision.SupervisorExit.UserQuit).ConfigureAwait(false);
        await SupervisorRuntime.DisposeAsync().ConfigureAwait(false);
        _runtimeWork.ActivityChanged -= OnRuntimeWorkChanged;
        _learningLifetime.Cancel();
        await _scheduledRecovery.ConfigureAwait(false);
        await _emailWatchTask.ConfigureAwait(false);
        await _settingsReloadTask.ConfigureAwait(false);
        await _goalMailboxStart.ConfigureAwait(false);
        await _goalMailboxServer.DisposeAsync().ConfigureAwait(false);
        Workspaces.Changed -= OnWorkspaceActivityChanged;
        Preferences.Changed -= OnPreferencesChanged;
        DisposeCrystals();
        if (_activityShells is not null) _activityShells.Changed -= OnShellActivityChanged;
        _learningLifetime.Cancel();
        await _learningWorkspaceTask.ConfigureAwait(false);
        _learningLifetime.Dispose();
        Instance = null;
        _settingsActivation.ReloadRequested -= RequestSettingsReload;
        if (SelfImprovement is not null) await SelfImprovement.DisposeAsync().ConfigureAwait(false);
        await Schedules.DisposeAsync().ConfigureAwait(false);
        await DisposeSupervisedRunnersAsync().ConfigureAwait(false);
        await EditorOwners.DisposeAsync().ConfigureAwait(false);
        await ScheduledRuns.DisposeAsync().ConfigureAwait(false);
        await CloseRunnersAsync().ConfigureAwait(false);
        await Workspaces.DisposeAsync().ConfigureAwait(false);
        await ComposerDrafts.DisposeAsync().ConfigureAwait(false);
        await Agents.DisposeAsync().ConfigureAwait(false);
        if (_vaultBroker is not null) await _vaultBroker.DisposeAsync().ConfigureAwait(false);
        await _secretServices.DisposeAsync().ConfigureAwait(false);
        _desktopReads.Dispose(); // Requests retirement; never synchronously waits for a COM/AX call.
    }

    private static string ResolveInstalledVersion() =>
#if MACOS
        Foundation.NSBundle.MainBundle.ObjectForInfoDictionary("CFBundleShortVersionString")?.ToString() ?? "1.0.0";
#else
        // Both Windows hosts carry the release version in their assembly metadata.
        typeof(AppState).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
#endif
}
