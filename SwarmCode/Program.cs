using System.Reflection;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SwarmCode;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Secrets;
using SwarmCode.Ui;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding;
using SwarmCore.Coding.Routing;
using SwarmCore.LlmRouting;
using SwarmCore.LlmRouting.Configuration;

try { Console.OutputEncoding = new UTF8Encoding(false); } catch (IOException) { }

// Deterministic watchdog mode must not compose credentials, providers, repositories or a model.
if (args is ["--supervisor-watchdog", var watchdogProfile])
    return await SwarmCode.Hosting.Supervision.SupervisorWatchdog.RunSafeAsync(watchdogProfile);
if (args.Any(a => a.StartsWith("--supervisor-", StringComparison.Ordinal))) return 2;
var cli = CliOptions.Parse(args);
if (cli.Error is not null)
{
    Console.Error.WriteLine(cli.Error);
    return 2;
}
// This private callback must not resolve a repository, profile, credentials or providers.
if (cli.GoalMessageHook is { } goalHook)
    return await SwarmCore.Coding.Native.ClaudeGoalAttentionHooks.RunHelperAsync(goalHook, Console.In, Console.Out);
if (cli.Help)
{
    Console.WriteLine(CliOptions.HelpText);
    return 0;
}
if (cli.Version)
{
    var version = typeof(CliOptions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                  ?? typeof(CliOptions).Assembly.GetName().Version?.ToString() ?? "0.0.0";
    Console.WriteLine($"Talavine Code {version.Split('+')[0]}");
    return 0;
}

if (cli.CreateTask || cli.PreviewTask)
    return await TaskCreationCommand.RunAsync(cli, new SwarmCodeDataPaths(), Console.Out, Console.Error);

string repoRoot;
try
{
    repoRoot = Path.GetFullPath(cli.Repo ?? Directory.GetCurrentDirectory());
    if (!Directory.Exists(repoRoot))
    {
        Console.Error.WriteLine($"Repository path does not exist: {repoRoot}");
        return 2;
    }
}
catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
{
    Console.Error.WriteLine($"Invalid --repo path: {ex.Message}");
    return 2;
}

if (cli.ServeTask is { } serveTask)
{
    using var stopHost = new CancellationTokenSource();
    ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; stopHost.Cancel(); };
    Console.CancelKeyPress += stop;
    try
    {
        var existing = SwarmCodeDataPaths.OpenExisting(Path.GetFullPath(SwarmCodeDataPaths.ResolveDefaultRoot()));
        var configuration = SwarmCodeHostComposer.BuildConfiguration(existing, BuildOverrides(repoRoot, existing));
        _ = Task.Run(async () =>
        {
            try
            {
                while (await Console.In.ReadLineAsync(stopHost.Token) is { } line)
                    if (line == "shutdown") { stopHost.Cancel(); return; }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        });
        await HeadlessTaskHost.RunAsync(existing, repoRoot, serveTask, configuration,
            record => Console.WriteLine("Task control ready. Discovery file: " + record), stopHost.Token);
        return 0;
    }
    catch (OperationCanceledException) when (stopHost.IsCancellationRequested) { return 0; }
    catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
    { Console.Error.WriteLine(ex.Message); return 1; }
    finally { Console.CancelKeyPress -= stop; }
}

var dataPaths = new SwarmCodeDataPaths();
if (cli.McpHttpServer is { } httpServer)
    return await SwarmCode.Hosting.Mcp.SwarmCodeHttpMcpRelay.RunAsync(dataPaths, httpServer);
if (cli.BenchOpen is { } benchConversation)
{
    // Diagnostics: open one session from its files the way a fresh app start does and print the phase timings.
    var profileId = Guid.TryParse(cli.Profile, out var parsed) ? parsed : Guid.Empty;
    var report = await SessionOpenBenchmark.RunAsync(dataPaths, benchConversation, profileId);
    Console.WriteLine(report.ToJson());
    return 0;
}
if (cli.McpServer)
{
    // Vault bridge for a native coding agent: JSON-RPC over stdio, so nothing else may print to the console.
    return await SwarmCode.Hosting.Mcp.SwarmCodeMcpServer.RunAsync(dataPaths, repoRoot);
}

var nonInteractive = cli.PromptMode;
var autoApprove = cli.Yes || nonInteractive;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    DisableDefaults = true,
    ContentRootPath = AppContext.BaseDirectory,
});

builder.Configuration
    .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true, reloadOnChange: false)
    .AddJsonFile(dataPaths.UserConfigPath, optional: true, reloadOnChange: false)
    .AddEnvironmentVariables("SWARMCODE_")
    .AddInMemoryCollection(BuildOverrides(repoRoot, dataPaths, cli.ContextEngine));

// Framework and SwarmCore logs go to <data>/logs/swarmcode.log so they never interleave with the chat stream.
builder.Logging.ClearProviders();
builder.Logging.AddConfiguration(builder.Configuration.GetSection("Logging"));
builder.Logging.AddProvider(new FileLoggerProvider(dataPaths.LogPath));

var services = builder.Services;
using var desktopReads = SwarmCore.RemoteControl.Platform.DesktopAutomationFactory.CreateReadOwner();
services.AddSingleton(desktopReads); // One outer owner; container disposal does not own this instance.
services.AddSingleton<IHostLifetime, NoopHostLifetime>(); // Ctrl+C belongs to the REPL, not the host.
if (!string.IsNullOrWhiteSpace(cli.AppendSystemPrompt))
{
    // --append-system-prompt: this run's extra instructions follow the configured ones (and the harness guidance appended later).
    var extra = cli.AppendSystemPrompt.Trim();
    services.PostConfigure<CodingOptions>(coding => coding.AdditionalInstructions = string.IsNullOrWhiteSpace(coding.AdditionalInstructions)
        ? extra : coding.AdditionalInstructions.Trim() + Environment.NewLine + extra);
}
services.AddSwarmCodeHost(new SwarmCodeHostOptions
{
    RepositoryRoot = repoRoot,
    DataPaths = dataPaths,
    Configuration = builder.Configuration,
    PermissionBroker = _ => new ConsolePermissionBroker(autoApprove),
    // user.ask reads one line from the terminal; -p mode has no one to answer, and --json keeps stdout for the stream.
    UserQuestionBroker = _ => new ConsoleUserQuestionBroker(nonInteractive, promptToStderr: cli.Json),
    // Self-improvement reporting is a developer feature: Debug builds only, and inert without a source checkout.
#if DEBUG
    SelfImprovement = true,
#endif
});

using var host = builder.Build();

// List the owning source's current inventory, including installed local models; never run a model.
if (cli.ListLanes)
{
    var lanes = await DiscoverLanesAsync(host.Services);
    if (lanes is null) return 1;
    if (lanes.Lanes.Count == 0)
    {
        Console.WriteLine("No lanes configured.");
        return 0;
    }
    var defaultLane = lanes.Resolve(null)?.Name;
    foreach (var lane in lanes.Lanes.OrderBy(l => l.Priority))
    {
        var marker = string.Equals(lane.Name, defaultLane, StringComparison.OrdinalIgnoreCase) ? "*" : " ";
        var description = string.IsNullOrWhiteSpace(lane.Description) ? "" : $"  {lane.Description}";
        Console.WriteLine($"{marker} {lane.Name,-12} {lane.Provider}/{lane.Model}  (priority {lane.Priority}){description}");
    }
    Console.WriteLine("(* = default lane)");
    return 0;
}

using var runCts = new CancellationTokenSource();
if (cli.InstallCli is { } installTarget)
{
    if (!CodingLaneDiscovery.TryResolveSubscriptionCli(installTarget, out var descriptor))
    {
        Console.Error.WriteLine($"Unknown subscription CLI '{installTarget}'. Available: claude, codex, gemini-cli, grok-build.");
        return 2;
    }
    var installer = host.Services.GetRequiredService<SubscriptionCliInstaller>();
    ConsoleCancelEventHandler cancelInstall = (_, e) => { e.Cancel = true; runCts.Cancel(); };
    Console.CancelKeyPress += cancelInstall;
    try
    {
        var progress = new Progress<string>(line =>
        {
            if (!string.IsNullOrWhiteSpace(line)) Console.WriteLine(line);
        });
        var outcome = await installer.EnsureInstalledAsync(installTarget, progress, runCts.Token);
        if (!outcome.Succeeded)
        {
            Console.Error.WriteLine(outcome.ErrorSummary ?? $"Could not install {descriptor.DisplayName}.");
            return 1;
        }
        var version = string.IsNullOrWhiteSpace(outcome.Status.Version) ? "" : $" ({outcome.Status.Version})";
        var verb = outcome.AlreadyInstalled ? "already installed" : "installed";
        Console.WriteLine($"{descriptor.DisplayName} is {verb}{version} at {outcome.Status.ExecutablePath}.");
        Console.WriteLine($"Lanes: {descriptor.NativeLaneName} (native), {descriptor.ToolLoopLaneName} (fallback).");
        if (outcome.NeedsLogin)
            Console.WriteLine($"Sign in before running: `{descriptor.LoginCommandHint}` (or `/login {descriptor.NativeLaneName}` in interactive mode).");
        else if (outcome.IsReady)
            Console.WriteLine("Ready to use.");
        return 0;
    }
    catch (OperationCanceledException) when (runCts.IsCancellationRequested)
    {
        Console.Error.WriteLine("Install cancelled.");
        return 130;
    }
    finally { Console.CancelKeyPress -= cancelInstall; }
}

if (cli.ListModels)
{
    ConsoleCancelEventHandler cancelProbe = (_, e) => { e.Cancel = true; runCts.Cancel(); };
    Console.CancelKeyPress += cancelProbe;
    await ModelLister.PrintAsync(host.Services.GetRequiredService<ILlmProviderRegistry>(), runCts.Token);
    Console.CancelKeyPress -= cancelProbe;
    return 0;
}

await host.StartAsync();
int exitCode;
try
{
    var orchestrator = host.Services.GetRequiredService<ICodingTurnOrchestrator>();
    var laneOpts = host.Services.GetRequiredService<IOptions<CodingLaneOptions>>().Value;

    if (cli.Lane is not null && orchestrator.ResolveLane(cli.Lane) is null)
    {
        // A fresh process has no discovered snapshot yet. Keep configured lanes' fast path,
        // but consult the owning source before rejecting a current installed model's lane.
        var lanes = await DiscoverLanesAsync(host.Services);
        if (lanes is null) return 1;
        if (lanes.Resolve(cli.Lane) is null)
        {
            if (CodingLaneDiscovery.TryResolveSubscriptionCli(cli.Lane, out var missingCli)
                && !CodingLaneDiscovery.IsCliInstalled(missingCli.ProviderName))
            {
                var shouldInstall = autoApprove;
                if (!shouldInstall && !Console.IsInputRedirected)
                {
                    Console.Error.Write($"{missingCli.DisplayName} ({missingCli.NpmPackage}) is not installed yet. Install it now? [Y/n] ");
                    var reply = Console.ReadLine()?.Trim();
                    shouldInstall = string.IsNullOrEmpty(reply)
                        || reply.Equals("y", StringComparison.OrdinalIgnoreCase)
                        || reply.Equals("yes", StringComparison.OrdinalIgnoreCase);
                }
                if (!shouldInstall)
                {
                    Console.Error.WriteLine($"{missingCli.DisplayName} is not installed. Run `swarmcode --install-cli {missingCli.NativeLaneName}` to install it.");
                    return 2;
                }

                Console.Error.WriteLine($"[setup] Installing {missingCli.DisplayName} ({missingCli.NpmPackage})...");
                var installer = host.Services.GetRequiredService<SubscriptionCliInstaller>();
                var progress = new Progress<string>(line =>
                {
                    if (!string.IsNullOrWhiteSpace(line)) Console.Error.WriteLine($"[setup] {line}");
                });
                var installed = await installer.EnsureInstalledAsync(missingCli.ProviderName, progress);
                if (!installed.Succeeded)
                {
                    Console.Error.WriteLine($"[setup] Could not install {missingCli.DisplayName}: {installed.ErrorSummary}");
                    return 1;
                }
                lanes = await DiscoverLanesAsync(host.Services);
                if (lanes is null || lanes.Resolve(cli.Lane) is null)
                {
                    Console.Error.WriteLine($"[setup] Installed {missingCli.DisplayName}, but lane '{cli.Lane}' is still unavailable in the current lane configuration.");
                    return 1;
                }
                if (installed.NeedsLogin)
                {
                    Console.Error.WriteLine($"[setup] Installed {missingCli.DisplayName}. Sign in with `{missingCli.LoginCommandHint}` before running turns on {cli.Lane}.");
                    if (nonInteractive) return 1;
                }
            }
            else
            {
                Console.Error.WriteLine($"Unknown lane '{cli.Lane}'. Available: {string.Join(", ", lanes.Lanes.Select(l => l.Name))}");
                return 2;
            }
        }
    }

    var renderer = new ConsoleRenderer(new RendererOptions
    {
        Json = cli.Json,
        ShowThinking = cli.ShowThinking,
        Quiet = nonInteractive && !cli.Json,
    });
    var secretIntake = host.Services.GetService<SecretIntake>();
    // Personal memory: the turn context makes recall and the memory tools work; interactive turns also learn afterwards.
    using var runner = new TurnRunner(orchestrator, renderer, cli.NoHandOff ? false : null, secretIntake)
    {
        MemoryTurns = host.Services.GetService<SwarmCode.Hosting.Memory.SwarmCodeMemoryTurns>(),
        MemoryCapture = nonInteractive ? null : host.Services.GetService<SwarmCode.Hosting.Memory.SwarmCodeMemoryCapture>(),
        Temporary = cli.Temporary,
        Decisions = host.Services.GetService<SwarmCode.Hosting.DecisionSessionCoordinator>(),
        Sessions = host.Services.GetService<SwarmCode.Hosting.WorkspaceSessionCatalog>(),
        RepositoryRoot = repoRoot,
        Agents = host.Services.GetService<SwarmCode.Hosting.Agents.SwarmCodeAgentHost>(),
        PermissionRules = host.Services.GetService<Microsoft.Extensions.Options.IOptions<SwarmCore.Coding.CodingOptions>>()?.Value.Permissions,
        Services = host.Services,
        // Interactive sessions can /undo a turn; a one-shot -p run keeps no checkpoints.
        Checkpoints = nonInteractive ? null : host.Services.GetService<SwarmCore.Coding.Checkpoints.TurnCheckpointService>(),
        PlanMode = cli.Plan,
        ModelOverride = string.IsNullOrWhiteSpace(cli.Model) ? null : cli.Model.Trim(),
        MaxIterations = cli.MaxTurns,
    };
    if (cli.PermissionMode is not null && SwarmCore.Coding.Permissions.CodingPermissionPolicy.TryParse(cli.PermissionMode, out var permissionMode))
    {
        if (permissionMode != SwarmCore.Coding.Permissions.CodingPermissionMode.Auto && autoApprove)
            Console.Error.WriteLine("[permissions] --permission-mode asks for approval, but this run auto-approves (-p or --yes): prompts are answered yes.");
        runner.PermissionMode = permissionMode;
    }

    // --continue / --resume: reuse a saved session of this repository so the earlier transcript is restored.
    string? resumedConversationId = null;
    if (cli.Continue || cli.Resume is not null)
    {
        var catalog = host.Services.GetService<SwarmCode.Hosting.WorkspaceSessionCatalog>();
        var saved = catalog is null ? [] : (await catalog.ObserveListAsync(repoRoot)).Where(s => s.ParentSessionId is null).ToList();
        if (cli.Continue)
        {
            resumedConversationId = saved.FirstOrDefault()?.Id;
            if (resumedConversationId is null) Console.Error.WriteLine("No saved session for this repository; starting a new one.");
        }
        else
        {
            var matches = saved.Where(s => s.Id.StartsWith(cli.Resume!, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 1) resumedConversationId = matches[0].Id;
            else
            {
                Console.Error.WriteLine(matches.Count == 0
                    ? $"No saved session of this repository matches '{cli.Resume}'. Run swarmcode and type /sessions to list them."
                    : $"'{cli.Resume}' matches {matches.Count} sessions; give more of the id.");
                return 2;
            }
        }
    }

    if (nonInteractive)
    {
        var prompt = cli.Prompt;
        if (prompt is null && Console.IsInputRedirected)
        {
            // Prompt pipes carry UTF-8 independently of the interactive console's OEM code page.
            using var stdin = new StreamReader(Console.OpenStandardInput(), System.Text.Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true);
            prompt = await stdin.ReadToEndAsync();
        }
        if (string.IsNullOrWhiteSpace(prompt))
        {
            Console.Error.WriteLine("-p requires prompt text (argument or stdin).");
            return 2;
        }

        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; runCts.Cancel(); };
        Console.CancelKeyPress += cancel;
        // A one-shot run is a session of one turn: SessionStart ("startup", or "resume" for a continued session) before it, SessionEnd ("exit") after it.
        var oneShotConversation = resumedConversationId ?? Guid.NewGuid().ToString("N");
        await runner.SelectTaskAsync(oneShotConversation, runCts.Token, requireSaved: resumedConversationId is not null);
        using var owner = runner.BindSelectedTask();
        var sessionStart = await runner.RunSessionStartHooksAsync(oneShotConversation, resumedConversationId is null ? "startup" : "resume", runCts.Token);
        foreach (var warning in sessionStart.Warnings) Console.Error.WriteLine($"[hooks] {warning}");
        runner.PendingContext = sessionStart.Context;
        // --lane chooses where to start; --no-handoff separately disables retries.
        // --model is an explicit choice even when the lane is the configured default.
        var startingLane = cli.Lane;
        if (startingLane is null && !string.IsNullOrWhiteSpace(cli.Model))
        {
            if (await runner.ResolveModelLaneAsync(null, resumedConversationId, runCts.Token) is not { } selected)
            {
                Console.Error.WriteLine("The session's lane or configured default is unavailable. Use --list-lanes, then --lane <name>.");
                return 2;
            }
            startingLane = selected.Name;
        }
        var outcome = await runner.RunAsync(oneShotConversation, prompt, startingLane, runCts.Token, explicitLane: startingLane is not null);
        foreach (var warning in await runner.RunSessionEndHooksAsync(oneShotConversation, "exit"))
            Console.Error.WriteLine($"[hooks] {warning}");
        Console.CancelKeyPress -= cancel;
        exitCode = outcome == TurnOutcome.Completed ? 0 : 1;
    }
    else
    {
        var repl = new Repl(
            orchestrator,
            runner,
            host.Services.GetRequiredService<ILlmApiKeyProvider>(),
            host.Services.GetRequiredService<ILlmProviderRegistry>(),
            repoRoot,
            cli.Lane,
            laneOpts.DefaultLane,
            secretIntake,
            host.Services.GetService<PasswordCsvImporter>())
        {
            Services = host.Services,
            DataPaths = dataPaths,
            InitialConversationId = resumedConversationId,
        };
        exitCode = await repl.RunAsync() ? 0 : 1;
    }
}
catch (Exception ex) when (ex is SwarmCode.Hosting.TaskOwnedElsewhereException or SwarmCode.Hosting.TaskRecoveryRequiredException
    or SwarmCore.Coding.Agents.TaskWorktreeUnavailableException)
{
    Console.Error.WriteLine(ex.Message);
    exitCode = 1;
}
finally
{
    try { await host.StopAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
}

return exitCode;

/// <summary>Read-only, bounded metadata discovery; normal turn orchestration still revalidates its lanes.</summary>
static async Task<CodingLaneSet?> DiscoverLanesAsync(IServiceProvider services)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; timeout.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICodingLaneSource>()
            .GetLanesAsync("cli-inventory", timeout.Token);
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Lane discovery was cancelled or timed out.");
        return null;
    }
    catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
    {
        Console.Error.WriteLine("Lane inventory could not be read. Check the model sources in your profile.");
        return null;
    }
    finally { Console.CancelKeyPress -= cancel; }
}

/// <summary>Repository root plus the MCP bridge launch: this executable in --mcp-server mode, so native lanes get the vault.</summary>
static Dictionary<string, string?> BuildOverrides(string repoRoot, SwarmCodeDataPaths dataPaths, bool? contextEngineOverride = null)
{
    var overrides = new Dictionary<string, string?> { ["Coding:RepositoryRoot"] = repoRoot };
    if (contextEngineOverride is { } enabled)
    {
        overrides["Coding:ContextEngine:Enabled"] = enabled ? "true" : "false";
        overrides[SwarmCode.Hosting.Context.SwarmCodeContextEngineAvailability.OverrideKey] = enabled ? "true" : "false";
    }
    SwarmCode.Hosting.Mcp.McpBridgeLocator.AddOverrides(overrides, dataPaths);
    return overrides;
}

/// <summary>Host lifetime that does not hook Ctrl+C, so the REPL can cancel a turn without stopping the host.</summary>
internal sealed class NoopHostLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
