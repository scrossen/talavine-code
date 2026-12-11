using System.Text;
using SwarmCode.Hosting.Secrets;
using SwarmCode.Hosting.Web;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.Abstractions.LlmRouting.Decisions;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Extensions;
using SwarmCore.Coding.Goals;
using SwarmCore.LlmRouting.Configuration;
using SwarmCore.Secrets;

namespace SwarmCode.Ui;

/// <summary>Interactive read-eval-print loop with slash commands.</summary>
public sealed class Repl
{
    private static readonly string[] KeyProviders = ["OpenAI", "Claude", "Gemini", "OpenRouter", "DeepSeek", "Grok", "HuggingFace", "Venice"];

    private readonly ICodingTurnOrchestrator _orchestrator;
    private readonly TurnRunner _runner;
    private readonly ILlmApiKeyProvider _keys;
    private readonly ILlmProviderRegistry _registry;
    private readonly SecretIntake? _secrets;
    private readonly PasswordCsvImporter? _passwordImporter;
    private readonly string _projectRoot;
    private string _conversationId = NewConversationId();
    private string? _lane;
    private bool _explicitLane;
    private readonly bool _initialLaneExplicit;
    private bool _sessionKnown;
    private CancellationTokenSource? _turnCts;
    private volatile bool _exitRequested;
    private DateTime _lastIdleInterrupt = DateTime.MinValue;

    /// <summary>Built-in command names; a custom command with one of these names is ignored.</summary>
    private static readonly string[] BuiltInCommands =
        ["quit", "exit", "q", "help", "?", GreetingCommand.Name, "lanes", "lane", "install", "login", "models", "keys", "key", "import-passwords", "new", "clear", "auto", "secret", "secrets", "forget", "hooks",
         "undo", "rewind", "review", "sessions", "resume", "fork", "plan", "approve", CodingGoalCommand.Name, "compact", "cost", "status", "agents", "mcp", "export", "model", "mode", "init", "permissions"];

    /// <summary>The session to start in (<c>--continue</c>, <c>--resume</c>); a new one when null.</summary>
    public string? InitialConversationId { get; init; }

    /// <summary>The workspace's services (hook approvals, configured hooks). Null: no hooks support.</summary>
    public IServiceProvider? Services { get; init; }

    /// <summary>SwarmCode's data directory: the person's own commands/ and skills/ folders.</summary>
    public SwarmCode.Hosting.SwarmCodeDataPaths? DataPaths { get; init; }

    public Repl(
        ICodingTurnOrchestrator orchestrator,
        TurnRunner runner,
        ILlmApiKeyProvider keys,
        ILlmProviderRegistry registry,
        string repoRoot,
        string? initialLane,
        string? defaultLane,
        SecretIntake? secrets = null,
        PasswordCsvImporter? passwordImporter = null)
    {
        _orchestrator = orchestrator;
        _runner = runner;
        _keys = keys;
        _registry = registry;
        _projectRoot = repoRoot;
        _secrets = secrets;
        _passwordImporter = passwordImporter;
        _lane = initialLane ?? defaultLane ?? orchestrator.Lanes.FirstOrDefault()?.Name;
        _explicitLane = initialLane is not null || !string.IsNullOrWhiteSpace(runner.ModelOverride);
        _initialLaneExplicit = initialLane is not null;
    }

    public async Task<bool> RunAsync()
    {
        if (InitialConversationId is not null) _conversationId = InitialConversationId;
        try
        {
            await _runner.SelectTaskAsync(_conversationId, requireSaved: InitialConversationId is not null, freshWorkspaceRoot: _projectRoot).ConfigureAwait(false);
            Console.WriteLine($"Talavine Code - repo: {await CurrentRootAsync().ConfigureAwait(false)}");
            if (InitialConversationId is not null)
            {
                using var owner = _runner.BindSelectedTask();
                var info = _runner.Decisions is { } decisions
                    ? await decisions.RestoreSelectionAsync(_conversationId).ConfigureAwait(false)
                    : _runner.Sessions is { } catalog ? await catalog.GetAsync(_conversationId).ConfigureAwait(false) : null;
                _sessionKnown = true;
                if (info is null && _runner.Sessions is not null)
                { Console.Error.WriteLine("This session is unavailable. Start a new session instead."); return false; }
                if (!_initialLaneExplicit && (info?.Selection?.Route ?? info?.LaneName) is { } savedLane)
                    _lane = savedLane;
                Console.WriteLine($"Resumed session {_conversationId[..Math.Min(8, _conversationId.Length)]}{(info is null ? "" : $" \"{info.Title}\"")} (last activity {info?.LastActivityUtc.ToLocalTime():g}).");
            }
            // A saved session continued with --continue/--resume starts as "resume", like one-shot and /resume.
            await RunSessionStartAsync(InitialConversationId is null ? "startup" : "resume").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SwarmCode.Hosting.TaskRecoveryRequiredException or TaskWorktreeUnavailableException)
        {
            Console.Error.WriteLine($"This session is unavailable. {ex.Message}");
            return false;
        }

        Console.WriteLine("Type a request, or /help. Ctrl+C cancels a running turn.");
        if (_orchestrator.Lanes.Count == 0)
            Console.WriteLine("No lanes configured. Install Claude Code, Codex, Gemini CLI, or Grok Build CLI, or set an API key with /key.");

        Console.CancelKeyPress += OnCancelKeyPress;
        try
        {
            while (!_exitRequested)
            {
                Console.Write($"swarmcode ({_lane ?? "none"})> ");
                var line = await ReadPromptLineAsync().ConfigureAwait(false);
                if (line is null) break;
                line = line.Trim();
                if (line.Length == 0) continue;
                using var owner = _runner.BindSelectedTask();

                if (line.StartsWith('/'))
                {
                    try { if (!await HandleCommandAsync(line).ConfigureAwait(false)) break; }
                    catch (Exception ex) when (ex is SwarmCode.Hosting.TaskOwnedElsewhereException or SwarmCode.Hosting.TaskRecoveryRequiredException or TaskWorktreeUnavailableException)
                    { Console.WriteLine(ex.Message); }
                    continue;
                }

                await RunMessageAsync(line).ConfigureAwait(false);
            }
        }
        finally
        {
            Console.CancelKeyPress -= OnCancelKeyPress;
            await RunSessionEndAsync("exit").ConfigureAwait(false);
            // A console conversation ends with the process, and so does its undo.
            await _runner.ForgetConversationAsync(_conversationId).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>
    /// The next prompt line, or null at end of input or once a second idle Ctrl+C asked to exit. The read runs off the
    /// loop so that exit request can end the wait; the loop then leaves normally and the SessionEnd hooks and
    /// checkpoint cleanup in <see cref="RunAsync"/> still run (the runtime's own Ctrl+C exit would skip them).
    /// </summary>
    private async Task<string?> ReadPromptLineAsync()
    {
        _pendingRead ??= Task.Run(Console.ReadLine);
        var done = await Task.WhenAny(_pendingRead, _exitSignal.Task).ConfigureAwait(false);
        if (!ReferenceEquals(done, _pendingRead)) return null; // exit requested; the abandoned read ends with the process
        var line = await _pendingRead.ConfigureAwait(false);
        _pendingRead = null;
        return line;
    }

    private Task<string?>? _pendingRead;
    private readonly TaskCompletionSource _exitSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task<string> CurrentRootAsync()
        => (await _runner.ReadSelectedWorkspaceAsync(_conversationId).ConfigureAwait(false))?.FullRoot
            ?? throw new TaskWorktreeUnavailableException("The task's working folder is unavailable.");

    /// <summary>SessionStart hooks for the current conversation; their context rides on the next message.</summary>
    private async Task RunSessionStartAsync(string source)
    {
        if (Services is null) return;
        using var owner = _runner.BindSelectedTask();
        await OfferRepositoryHooksAsync(onlyWhenPending: true).ConfigureAwait(false);
        await OfferRepositoryPermissionsAsync(onlyWhenPending: true).ConfigureAwait(false);
        var result = await _runner.RunSessionStartHooksAsync(_conversationId, source).ConfigureAwait(false);
        foreach (var warning in result.Warnings) Console.Error.WriteLine($"[hooks] {warning}");
        if (result.Context is not null)
            _runner.PendingContext = _runner.PendingContext is null ? result.Context : _runner.PendingContext + "\n\n" + result.Context;
    }

    /// <summary>SessionEnd hooks for the current conversation (reason: exit or new). Informational.</summary>
    private async Task RunSessionEndAsync(string reason)
    {
        foreach (var warning in await _runner.RunSessionEndHooksAsync(_conversationId, reason).ConfigureAwait(false))
            Console.Error.WriteLine($"[hooks] {warning}");
    }

    /// <summary>
    /// /compare (alias /review): the picked models answer the prompt. With --judge they review each other and may concede,
    /// and the judge decides only a disagreement; without one every model ranks every answer blind. The report is printed.
    /// </summary>
    private async Task RunPanelReviewAsync(string arguments)
    {
        var paths = DataPaths ?? Services?.GetService(typeof(SwarmCode.Hosting.SwarmCodeDataPaths)) as SwarmCode.Hosting.SwarmCodeDataPaths;
        if (SwarmCode.Hosting.ComparisonReplay.TryGetKey(arguments, out var key))
        {
            if (paths is null || key.Length == 0) { Console.Error.WriteLine("Usage: /compare --replay <replay-id>"); return; }
            try { Console.WriteLine(await SwarmCode.Hosting.ComparisonReplay.ReadAsync(paths, key).ConfigureAwait(false)); }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            { Console.Error.WriteLine($"Could not open comparison replay: {ex.Message}"); }
            return;
        }
        var (question, models, judge) = ParseCompare(arguments);
        if (question.Length == 0)
        {
            Console.WriteLine("Usage: /compare [--models lane[:model],lane[:model],...] [--judge lane[:model]] <prompt>");
            Console.WriteLine("  /compare --replay <replay-id> prints the saved JSON with full model answers.");
            Console.WriteLine("  Without --models the first configured API lanes answer. With --judge the models review each other's answers and may concede;");
            Console.WriteLine("  the judge decides only if they still disagree. Without --judge every model ranks every answer blind.");
            return;
        }
        if (Services?.GetService(typeof(SwarmCore.Coding.Review.ModelPanelReviewService)) is not SwarmCore.Coding.Review.ModelPanelReviewService service)
        {
            Console.WriteLine("Comparing models is unavailable in this host.");
            return;
        }
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            if (!_sessionKnown && _runner.Sessions is not null)
            {
                await _runner.EnsureSelectedTaskAsync(_conversationId, cts.Token).ConfigureAwait(false);
                _sessionKnown = true;
            }
            await _runner.ReadSelectedWorkspaceAsync(_conversationId, cts.Token).ConfigureAwait(false);
            Console.Error.WriteLine(judge is null
                ? "[compare] Asking the models, then having them rank the answers blind. Ctrl+C cancels."
                : $"[compare] Asking the models; they review each other's answers and may concede, and {judge} judges a disagreement. Ctrl+C cancels.");
            using var owner = _runner.BindSelectedTask();
            var request = new SwarmCore.Coding.Review.ModelPanelReviewRequest(question, ConversationId: _conversationId, Models: models, Judge: judge);
            var saved = paths is null
                ? new SwarmCode.Hosting.SavedComparison(await service.ReviewAsync(request, cts.Token).ConfigureAwait(false), null, null, "No profile is available.")
                : await SwarmCode.Hosting.ComparisonReplay.RunAsync(service, paths, request, cts.Token).ConfigureAwait(false);
            Console.WriteLine(saved.Result.Headline);
            Console.WriteLine(saved.Details);
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("[compare] Cancelled."); }
        catch (InvalidOperationException ex) { Console.Error.WriteLine("[compare] " + ex.Message); }
        finally { Console.CancelKeyPress -= cancel; }
    }

    /// <summary>Reads leading --models a,b and --judge c options; the rest is the prompt.</summary>
    public static (string Question, IReadOnlyList<SwarmCore.Coding.Review.ModelPanelPick>? Models, SwarmCore.Coding.Review.ModelPanelPick? Judge) ParseCompare(string arguments)
    {
        var rest = arguments.Trim();
        List<SwarmCore.Coding.Review.ModelPanelPick>? models = null;
        SwarmCore.Coding.Review.ModelPanelPick? judge = null;
        while (rest.StartsWith("--", StringComparison.Ordinal))
        {
            var space = rest.IndexOfAny([' ', '\t']);
            var option = space < 0 ? rest : rest[..space];
            if (option is not ("--models" or "--judge")) break; // anything else starts the prompt
            var after = space < 0 ? "" : rest[space..].TrimStart();
            var valueEnd = after.IndexOfAny([' ', '\t']);
            var value = valueEnd < 0 ? after : after[..valueEnd];
            rest = valueEnd < 0 ? "" : after[valueEnd..].TrimStart();
            if (option == "--judge") judge = SwarmCore.Coding.Review.ModelPanelPick.Parse(value);
            else models = value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(SwarmCore.Coding.Review.ModelPanelPick.Parse).OfType<SwarmCore.Coding.Review.ModelPanelPick>().ToList();
        }
        return (rest, models is { Count: > 0 } ? models : null, judge);
    }

    /// <summary>/undo: shows the last turn's changed files and any that changed since, asks, then restores them.</summary>
    private async Task UndoLastTurnAsync()
    {
        if (_runner.Checkpoints is null || _runner.LastUndoable(_conversationId) is not { } record)
        {
            Console.WriteLine("No turn in this conversation has file changes to undo.");
            return;
        }
        var preview = await _runner.PreviewUndoAsync(_conversationId, record).ConfigureAwait(false);
        if (preview.Status is not (SwarmCore.Coding.Checkpoints.TurnUndoStatus.Undone or SwarmCore.Coding.Checkpoints.TurnUndoStatus.ConflictsNeedDecision))
        {
            Console.WriteLine(preview.Summary);
            if (preview.Status == SwarmCore.Coding.Checkpoints.TurnUndoStatus.NothingToUndo) _runner.MarkUndone(record.CheckpointId);
            return;
        }
        Console.WriteLine(preview.Summary);
        foreach (var file in preview.Changes.Where(f => !preview.AlreadyRestored.Contains(f.Path)))
        {
            var verb = file.Kind switch { SwarmCore.Coding.Checkpoints.TurnFileChangeKind.Added => "delete ", SwarmCore.Coding.Checkpoints.TurnFileChangeKind.Deleted => "restore", _ => "revert " };
            Console.WriteLine($"  {verb} {file.Path}{(preview.Conflicts.Contains(file.Path) ? "   (changed since this turn)" : "")}");
        }
        SwarmCore.Coding.Checkpoints.TurnUndoConflictMode mode;
        if (preview.Conflicts.Count == 0)
        {
            Console.Write("Undo these changes? [y/N] ");
            if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("Nothing changed."); return; }
            mode = SwarmCore.Coding.Checkpoints.TurnUndoConflictMode.Refuse;
        }
        else
        {
            Console.Write("[a] undo anyway (overwrite changed files)  [s] skip changed files  [c] cancel: ");
            var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (answer is "a") mode = SwarmCore.Coding.Checkpoints.TurnUndoConflictMode.Force;
            else if (answer is "s") mode = SwarmCore.Coding.Checkpoints.TurnUndoConflictMode.Skip;
            else { Console.WriteLine("Nothing changed."); return; }
        }
        var outcome = await _runner.UndoAsync(_conversationId, record, mode).ConfigureAwait(false);
        Console.WriteLine(outcome.Summary);
        foreach (var kept in outcome.Kept) Console.WriteLine($"  kept {kept}");
        if (outcome.BackupRef is { } backup && outcome.Status == SwarmCore.Coding.Checkpoints.TurnUndoStatus.Undone)
            Console.WriteLine($"  (replaced content saved as {backup})");
        if (outcome.Status is SwarmCore.Coding.Checkpoints.TurnUndoStatus.Undone or SwarmCore.Coding.Checkpoints.TurnUndoStatus.NothingToUndo && outcome.Kept.Count == 0)
            _runner.MarkUndone(record.CheckpointId);
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        var cts = _turnCts;
        if (cts is not null)
        {
            e.Cancel = true;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            return;
        }

        // Idle at the prompt: first Ctrl+C warns, second (within 5 s) exits through the same path as /quit.
        if (DateTime.UtcNow - _lastIdleInterrupt < TimeSpan.FromSeconds(5))
        {
            _exitRequested = true;
            e.Cancel = true;
            Console.WriteLine();
            _exitSignal.TrySetResult();
            return;
        }
        _lastIdleInterrupt = DateTime.UtcNow;
        e.Cancel = true;
        Console.WriteLine();
        Console.WriteLine("(press Ctrl+C again or type /quit to exit)");
        Console.Write($"swarmcode ({_lane ?? "none"})> ");
    }

    private async Task RunMessageAsync(string line)
    {
        var lane = _lane;
        var explicitLane = _explicitLane;
        var message = line;
        if (line.StartsWith('@'))
        {
            var space = line.IndexOfAny([' ', '\t']);
            var name = space < 0 ? line[1..] : line[1..space];
            message = space < 0 ? "" : line[(space + 1)..].Trim();
            if (_orchestrator.ResolveLane(name) is null)
            {
                if (!await TryInstallMissingCliLaneAsync(name).ConfigureAwait(false)
                    || _orchestrator.ResolveLane(name) is null)
                {
                    return;
                }
            }
            if (message.Length == 0)
            {
                Console.WriteLine($"Usage: @{name} <message>");
                return;
            }
            lane = name;
            if (!string.Equals(lane, _lane, StringComparison.OrdinalIgnoreCase)) _runner.ModelOverride = null;
            explicitLane = true;
        }

        using var cts = new CancellationTokenSource();
        _turnCts = cts;
        try
        {
            await _runner.RunAsync(_conversationId, message, lane, cts.Token, explicitLane).ConfigureAwait(false);
            _sessionKnown |= _runner.Sessions is { } catalog
                && await catalog.GetAsync(_conversationId).ConfigureAwait(false) is not null;
            if (_runner.LastSelectionConsumed)
                _explicitLane = false; // persisted selection now owns the preference, including later handoffs
        }
        finally
        {
            _turnCts = null;
        }
        _lastIdleInterrupt = DateTime.MinValue;
    }

    /// <returns>false to quit.</returns>
    private async Task<bool> HandleCommandAsync(string line)
    {
        if (_secrets is not null && SecretIntake.IsCommand(line))
        {
            await HandleSecretCommandAsync(line).ConfigureAwait(false);
            return true;
        }

        var parts = line.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        var command = parts[0].ToLowerInvariant();
        switch (command)
        {
            case "/quit":
            case "/exit":
            case "/q":
                return false;

            case "/help":
            case "/?":
                await PrintHelpAsync().ConfigureAwait(false);
                break;

            case "/lanes":
                PrintLanes();
                break;

            case "/" + GreetingCommand.Name:
                Console.WriteLine(GreetingCommand.Message);
                break;

            case "/lane":
                if (parts.Length < 2)
                {
                    Console.WriteLine($"Current lane: {_lane ?? "none"}");
                }
                else if (_orchestrator.ResolveLane(parts[1]) is { } lane)
                {
                    _lane = lane.Name;
                    _runner.ModelOverride = null;
                    _explicitLane = true;
                    Console.WriteLine($"Lane set to {lane.Name} ({lane.Provider}/{lane.Model}).");
                }
                else if (await TryInstallMissingCliLaneAsync(parts[1]).ConfigureAwait(false)
                    && _orchestrator.ResolveLane(parts[1]) is { } installedLane)
                {
                    _lane = installedLane.Name;
                    _runner.ModelOverride = null;
                    _explicitLane = true;
                    Console.WriteLine($"Lane set to {installedLane.Name} ({installedLane.Provider}/{installedLane.Model}).");
                }
                break;

            case "/install":
                await HandleInstallCommandAsync(parts.Length >= 2 ? parts[1] : null).ConfigureAwait(false);
                break;

            case "/login":
                await HandleLoginCommandAsync(parts.Length >= 2 ? parts[1] : null).ConfigureAwait(false);
                break;

            case "/models":
                using (var cts = new CancellationTokenSource())
                {
                    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
                    Console.CancelKeyPress += cancel;
                    try { await ModelLister.PrintAsync(_registry, cts.Token).ConfigureAwait(false); }
                    finally { Console.CancelKeyPress -= cancel; }
                }
                break;

            case "/keys":
                foreach (var provider in KeyProviders)
                {
                    var has = await _keys.HasApiKeyAsync(provider).ConfigureAwait(false);
                    Console.WriteLine($"{provider,-12} {(has ? "set" : "missing")}");
                }
                if (_secrets is not null)
                {
                    var hasBrave = await SwarmCodeWebSearch.IsConfiguredAsync(_secrets.Vault).ConfigureAwait(false);
                    Console.WriteLine($"{"Brave",-12} {(hasBrave ? "set" : "missing")} (web search)");
                }
                break;

            case "/key":
                if (parts.Length < 2)
                {
                    Console.WriteLine("Usage: /key <provider> [value]   (providers: openai, anthropic, gemini, openrouter, deepseek, grok, huggingface, venice, brave (web search); omit the value to type it hidden)");
                    break;
                }
                if (parts[1].ToLowerInvariant() is "brave" or "brave-search")
                {
                    if (_secrets is null) { Console.WriteLine("The vault is unavailable in this host."); break; }
                    var braveKey = parts.Length >= 3 ? parts[2].Trim() : ReadHidden("Brave Search API key: ");
                    if (braveKey.Length == 0) { Console.WriteLine("No key entered."); break; }
                    await SwarmCodeWebSearch.SaveKeyAsync(_secrets.Vault, braveKey).ConfigureAwait(false);
                    Console.WriteLine("Brave Search key saved in the protected vault. web.search is available now.");
                    break;
                }
                var providerName = ResolveKeyProvider(parts[1]);
                if (providerName is null)
                {
                    Console.WriteLine($"Unknown provider '{parts[1]}'.");
                    break;
                }
                var keyValue = parts.Length >= 3 ? parts[2].Trim() : ReadHidden($"{providerName} API key: ");
                if (keyValue.Length == 0) { Console.WriteLine("No key entered."); break; }
                await _keys.SetApiKeyAsync(providerName, keyValue).ConfigureAwait(false);
                Console.WriteLine($"Key saved for {providerName} in the protected vault. Restart Talavine Code (or add a lane in settings.json) to use it as a lane.");
                break;

            case "/import-passwords":
                if (_passwordImporter is null) { Console.WriteLine("Password import is unavailable in this host."); break; }
                if (parts.Length < 2) { Console.WriteLine("Usage: /import-passwords <path-to-export.csv>   (Chrome, Edge, Firefox, Bitwarden, 1Password, LastPass exports)"); break; }
                var csvPath = line[parts[0].Length..].Trim().Trim('"');
                var importPath = Path.IsPathFullyQualified(csvPath) ? csvPath : Path.GetFullPath(csvPath, await CurrentRootAsync().ConfigureAwait(false));
                var summary = await _passwordImporter.ImportFileAsync(importPath).ConfigureAwait(false);
                Console.WriteLine(summary.Describe());
                if (summary.Success && summary.Names.Count > 0)
                    Console.WriteLine("Logins: " + string.Join(", ", summary.Names.Take(20)) + (summary.Names.Count > 20 ? $" (+{summary.Names.Count - 20} more)" : ""));
                break;

            case "/undo":
            case "/rewind":
                await UndoLastTurnAsync().ConfigureAwait(false);
                break;

            case "/compare":
            case "/review":
                await RunPanelReviewAsync(line[parts[0].Length..].Trim()).ConfigureAwait(false);
                break;

            case "/new":
            case "/clear":
                var freshId = NewConversationId();
                await _runner.SelectTaskAsync(freshId, finishPrevious: async () =>
                {
                    await RunSessionEndAsync("new").ConfigureAwait(false);
                    await _runner.ForgetConversationAsync(_conversationId).ConfigureAwait(false);
                }, freshWorkspaceRoot: _projectRoot).ConfigureAwait(false);
                _conversationId = freshId;
                _explicitLane = false;
                _sessionKnown = false;
                _runner.ModelOverride = null;
                _runner.PendingContext = null;
                _runner.ClearPlanApproval();
                Console.WriteLine("Started a new conversation.");
                await RunSessionStartAsync("new").ConfigureAwait(false);
                break;

            case "/sessions":
                await PrintSessionsAsync().ConfigureAwait(false);
                break;

            case "/fork":
                if (Services?.GetService(typeof(SwarmCode.Hosting.ConversationForkService)) is not SwarmCode.Hosting.ConversationForkService forks)
                { Console.WriteLine("Conversation forking is unavailable in this host."); break; }
                try
                {
                    await _runner.ReadSelectedWorkspaceAsync(_conversationId).ConfigureAwait(false);
                    var fork = await Task.Run(() => forks.ForkAsync(_conversationId)).ConfigureAwait(false);
                    await _runner.SelectTaskAsync(fork.Id, finishPrevious: () => RunSessionEndAsync("fork"), expectedSession: fork).ConfigureAwait(false);
                    _conversationId = fork.Id;
                    _explicitLane = false;
                    _sessionKnown = true;
                    _runner.ModelOverride = null;
                    _runner.PendingContext = null;
                    _runner.ClearPlanApproval();
                    Console.WriteLine($"Forked into session {fork.Id}. Working files are shared with the original chat.");
                    await RunSessionStartAsync("resume").ConfigureAwait(false);
                }
                catch (Exception ex) { Console.WriteLine("Could not fork: " + ex.Message); }
                break;

            case "/resume":
                if (parts.Length < 2) await PrintSessionsAsync().ConfigureAwait(false);
                else await ResumeAsync(parts[1]).ConfigureAwait(false);
                break;

            case "/plan":
                _runner.PlanMode = !_runner.PlanMode;
                Console.WriteLine(_runner.PlanMode
                    ? "Plan mode is on: the next turns investigate read-only and end with a plan. /approve implements it."
                    : "Plan mode is off.");
                break;

            case "/" + CodingGoalCommand.Name:
                await RunGoalCommandAsync(line[parts[0].Length..].Trim()).ConfigureAwait(false);
                break;

            case "/approve":
                if (!_runner.PlanMode) { Console.WriteLine("Plan mode is off; there is no plan waiting for approval."); break; }
                if (!_runner.PlanAwaitingApproval) { Console.WriteLine("No plan has been delivered yet. Ask for one first (plan mode is on)."); break; }
                _runner.PlanMode = false;
                await RunMessageAsync(SwarmCore.Coding.Planning.CodingPlanMode.ApprovalMessage).ConfigureAwait(false);
                break;

            case "/compact":
                _runner.CompactNextTurn = true;
                Console.WriteLine("The next message will compact the conversation's working context first (API lanes; native CLIs manage their own context).");
                break;

            case "/budget":
                if (_runner.Sessions is not { } budgets) { Console.WriteLine("Task budget storage is unavailable."); return true; }
                try
                {
                    if (!_sessionKnown) await _runner.EnsureSelectedTaskAsync(_conversationId).ConfigureAwait(false);
                    var view = await budgets.ReadBudgetAsync(_conversationId).ConfigureAwait(false);
                    if (parts.Length == 3 && parts[1].Equals("account", StringComparison.OrdinalIgnoreCase))
                    {
                        var identity = parts[2].Split(':');
                        if (identity.Length != 2 || !long.TryParse(identity[0], out var revision) || !Guid.TryParseExact(identity[1], "N", out var attempt))
                        { Console.WriteLine("Use the exact /budget account command shown for the outstanding charge."); return true; }
                        view = await budgets.AccountUncertainAsync(_conversationId, view.RootTaskId, revision, attempt).ConfigureAwait(false);
                    }
                    else if (parts.Length > 1)
                    {
                        if (parts.Length != 2) { Console.WriteLine("Usage: /budget <USD amount|off>"); return true; }
                        decimal? cap = null;
                        if (!parts[1].Equals("off", StringComparison.OrdinalIgnoreCase))
                        {
                            if (parts.Length != 2 || !decimal.TryParse(parts[1], System.Globalization.NumberStyles.AllowDecimalPoint,
                                    System.Globalization.CultureInfo.InvariantCulture, out var value) || value < 0)
                            { Console.WriteLine("Usage: /budget <USD amount|off>"); return true; }
                            cap = value;
                        }
                        view = await budgets.SetBudgetAsync(_conversationId, view.RootTaskId, view.Revision, cap).ConfigureAwait(false);
                    }
                    Console.WriteLine($"Provider USD cap {view.LimitUsd?.ToString() ?? "off"}; committed {view.CommittedUsd}; held {view.HeldUsd}; remaining {view.RemainingUsd?.ToString() ?? "unlimited"}.");
                    Console.WriteLine("Scope: model requests from this computer, including local children and reviews. Existing remote peer jobs can continue with separate costs. A capped task cannot assign new remote work.");
                    if (view.TaskId != view.RootTaskId) Console.WriteLine($"Inherited from root task {view.RootTaskId}.");
                    if (view.LimitUsd is null) Console.WriteLine("Charges outside capped periods are unknown.");
                    if (view.ConservativelyAccountedUsd > 0) Console.WriteLine($"Committed includes {view.ConservativelyAccountedUsd} USD accounted at the full ceiling.");
                    if (view.HoldReason is not null) Console.WriteLine(view.HoldReason);
                    foreach (var pending in view.UncertainCharges)
                        Console.WriteLine($"{pending.Provider}/{pending.Model} · {pending.CeilingUsd} USD held · To account the full amount on the root task: /budget account {view.Revision}:{pending.Attempt:N}");
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or System.Text.Json.JsonException)
                { Console.WriteLine($"Task budget unavailable: {ex.Message}"); }
                return true;

            case "/cost":
                await PrintCostAsync().ConfigureAwait(false);
                break;

            case "/status":
                await PrintStatusAsync().ConfigureAwait(false);
                break;

            case "/agents":
                PrintAgents();
                break;

            case "/mcp":
                PrintMcpServers();
                break;

            case "/export":
                await ExportAsync(parts.Length < 2 ? null : line[parts[0].Length..].Trim().Trim('"')).ConfigureAwait(false);
                break;

            case "/local-only":
                if (_runner.Sessions is not { } destinations) { Console.WriteLine("Saved task settings are unavailable."); break; }
                if (parts.Length > 2 || parts.Length == 2 && parts[1] is not ("on" or "off"))
                { Console.WriteLine("Usage: /local-only [on|off]"); break; }
                try
                {
                    if (!_sessionKnown) await _runner.EnsureSelectedTaskAsync(_conversationId).ConfigureAwait(false);
                    var session = await destinations.GetAsync(_conversationId).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("This task was deleted. Start a new task.");
                    _sessionKnown = true;
                    var required = session.LocalInferenceOnly;
                    if (parts.Length == 2)
                    {
                        required = parts[1] == "on";
                        await destinations.SetLocalInferenceOnlyAsync(_conversationId, required, session.DestinationRevision).ConfigureAwait(false);
                    }
                    Console.WriteLine(required ? "Local inference only is on." : "Local inference only is off.");
                }
                catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); }
                break;

            case "/model":
                if (parts.Length < 2) { await PrintModelAsync().ConfigureAwait(false); break; }
                if (string.Equals(parts[1], "auto", StringComparison.OrdinalIgnoreCase) || string.Equals(parts[1], "none", StringComparison.OrdinalIgnoreCase))
                { if (await SelectModelAsync(null).ConfigureAwait(false)) Console.WriteLine("Model override cleared."); break; }
                if (!await SelectModelAsync(parts[1].Trim()).ConfigureAwait(false)) break;
                Console.WriteLine($"Model set to {_runner.ModelOverride} for lane {_lane ?? "none"} (the lane's provider stays).");
                break;

            case "/mode":
                if (parts.Length < 2) { Console.WriteLine($"Permission mode: {SwarmCore.Coding.Permissions.CodingPermissionPolicy.Name(_runner.PermissionMode)}. Usage: /mode auto|ask-risky|ask"); break; }
                if (!SwarmCore.Coding.Permissions.CodingPermissionPolicy.TryParse(parts[1], out var mode)) { Console.WriteLine($"Unknown mode '{parts[1]}'. Use auto, ask-risky or ask."); break; }
                _runner.PermissionMode = mode;
                Console.WriteLine($"Permission mode set to {SwarmCore.Coding.Permissions.CodingPermissionPolicy.Name(mode)}." + (mode != SwarmCore.Coding.Permissions.CodingPermissionMode.Auto ? " Native CLI lanes are skipped while a mode asks." : ""));
                break;

            case "/init":
                await RunMessageAsync(SwarmCore.Coding.Prompting.CodingInitPrompt.Text).ConfigureAwait(false);
                break;
            case "/auto":
                if (_runner.Sessions is { } sessions)
                {
                    await _runner.EnsureSelectedTaskAsync(_conversationId).ConfigureAwait(false);
                    await sessions.RequestReassessmentAsync(_conversationId);
                    _explicitLane = false;
                    Console.WriteLine("Automatic selection will reassess the next prompt when enabled in Settings.");
                }
                break;

            case "/hooks":
                await OfferRepositoryHooksAsync(onlyWhenPending: false).ConfigureAwait(false);
                break;

            case "/permissions":
                await OfferRepositoryPermissionsAsync(onlyWhenPending: false).ConfigureAwait(false);
                break;

            default:
                if (CustomCommandCatalog.Find(await CustomCommandsAsync().ConfigureAwait(false), command[1..]) is { } custom)
                {
                    var arguments = line.Length > parts[0].Length ? line[parts[0].Length..].Trim() : "";
                    await RunMessageAsync(SwarmCore.Coding.Extensions.CustomCommandExpander.Expand(custom, arguments)).ConfigureAwait(false);
                    break;
                }
                Console.WriteLine($"Unknown command '{parts[0]}'. Type /help.");
                // A command that does not exist (and is not a typo of one) is something the person wanted SwarmCode to have.
                SwarmCode.Hosting.Improvement.SelfImprovementCapture.UnknownCommand(
                    Services?.GetService(typeof(SwarmCore.Coding.SelfImprovement.SelfImprovementReporter)) as SwarmCore.Coding.SelfImprovement.SelfImprovementReporter,
                    line, BuiltInCommands.Select(c => c.TrimStart('/')), _conversationId);
                break;
        }
        return true;
    }

    private async Task RunGoalCommandAsync(string arguments)
    {
        var command = CodingGoalCommand.Parse(arguments);
        if (command.Kind == CodingGoalCommandKind.Invalid)
        {
            Console.WriteLine(command.Error);
            Console.WriteLine(CodingGoalCommand.Usage);
            return;
        }
        if (_runner.PlanMode && command.Kind is CodingGoalCommandKind.Start or CodingGoalCommandKind.Resume)
        {
            Console.WriteLine("Turn off plan mode with /plan before starting or resuming a goal.");
            return;
        }
        using var cts = new CancellationTokenSource();
        _turnCts = cts;
        try
        {
            var started = await _runner.RunGoalAsync(command, _conversationId, _lane, _runner.PermissionMode, null, _runner.ModelOverride,
                cts.Token, explicitLane: _explicitLane).ConfigureAwait(false);
            if (started)
            {
                _explicitLane = false;
                _sessionKnown |= _runner.Sessions is { } catalog
                    && await catalog.GetAsync(_conversationId).ConfigureAwait(false) is not null;
            }
        }
        finally { _turnCts = null; }
        _lastIdleInterrupt = DateTime.MinValue;
    }

    /// <summary>Recent sessions of this repository, newest first, numbered for <c>/resume n</c>.</summary>
    private async Task<IReadOnlyList<SwarmCode.Hosting.WorkspaceSessionInfo>> RecentSessionsAsync()
    {
        if (_runner.Sessions is not { } catalog) return [];
        var sessions = await catalog.ListAsync(_projectRoot).ConfigureAwait(false);
        return sessions.Where(s => s.ParentSessionId is null).OrderByDescending(s => s.LastActivityUtc).Take(15).ToList();
    }

    private async Task PrintSessionsAsync()
    {
        var sessions = await RecentSessionsAsync().ConfigureAwait(false);
        if (sessions.Count == 0) { Console.WriteLine("No saved sessions for this repository yet. Sessions are saved as you work."); return; }
        Console.WriteLine("Recent sessions (newest first); /resume <n> or /resume <id>:");
        for (var i = 0; i < sessions.Count; i++)
        {
            var s = sessions[i];
            var marker = s.Id == _conversationId ? "*" : " ";
            Console.WriteLine($"{marker}{i + 1,3}. {s.Id[..Math.Min(8, s.Id.Length)]}  {s.LastActivityUtc.ToLocalTime():yyyy-MM-dd HH:mm}  {Truncate(s.Title, 60)}{(s.Temporary ? "  (temporary)" : "")}");
        }
    }

    private async Task ResumeAsync(string selector)
    {
        var sessions = await RecentSessionsAsync().ConfigureAwait(false);
        SwarmCode.Hosting.WorkspaceSessionInfo? target = null;
        if (int.TryParse(selector, out var index) && index >= 1 && index <= sessions.Count) target = sessions[index - 1];
        else
        {
            var all = _runner.Sessions is { } catalog ? await catalog.ListAsync(_projectRoot).ConfigureAwait(false) : [];
            var matches = all.Where(s => s.Id.StartsWith(selector, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 1) target = matches[0];
            else if (matches.Count > 1) { Console.WriteLine($"'{selector}' matches {matches.Count} sessions; give more of the id."); return; }
        }
        if (target is null) { Console.WriteLine($"No session '{selector}'. /sessions lists them."); return; }
        if (target.Id == _conversationId) { Console.WriteLine("That is the current session."); return; }
        // Same lifecycle as /new and --resume: the old conversation ends, and context gathered for it never rides
        // on the resumed conversation's first message.
        // Claim the destination before changing the current task or running destination hooks.
        await _runner.SelectTaskAsync(target.Id, finishPrevious: async () =>
        {
            await RunSessionEndAsync("resume").ConfigureAwait(false);
            await _runner.ForgetConversationAsync(_conversationId).ConfigureAwait(false);
        }, expectedSession: target).ConfigureAwait(false);
        _runner.PendingContext = null;
        _conversationId = target.Id;
        _explicitLane = false;
        _sessionKnown = true;
        _runner.ModelOverride = null;
        _runner.ClearPlanApproval();
        if (target.LaneName is { } lane && _orchestrator.ResolveLane(lane) is not null) _lane = lane;
        Console.WriteLine($"Resumed session {target.Id[..Math.Min(8, target.Id.Length)]} \"{target.Title}\" (last activity {target.LastActivityUtc.ToLocalTime():g}). The earlier transcript is restored for the next message.");
        if (target.Temporary) Console.WriteLine("This session is temporary: memory is off for it.");
        await RunSessionStartAsync("resume").ConfigureAwait(false);
    }

    private async Task PrintCostAsync()
    {
        Console.WriteLine(_runner.SessionTokens is { } tokens
            ? $"This process: {tokens:N0} reported tokens{(_runner.SessionCostUsd is { } cost ? $", ${cost:0.0000} reported cost" : ", no cost reported")}."
            : "This process: no provider usage reported yet (subscription CLIs do not always report).");
        if (Services?.GetService(typeof(SwarmCore.Abstractions.LlmRouting.ILlmUsageTracker)) is not SwarmCore.Abstractions.LlmRouting.ILlmUsageTracker tracker) return;
        try
        {
            var today = await tracker.GetCostSummaryAsync(null, DateTime.UtcNow.Date, null).ConfigureAwait(false);
            var all = await tracker.GetCostSummaryAsync().ConfigureAwait(false);
            // SwarmCode ships no price table, so a zero total means "not priced", not "free": say so rather than print $0.
            static string Cost(decimal cost) => cost > 0 ? $"${cost:0.0000}" : "cost not tracked";
            Console.WriteLine($"Tracked API usage today: {today.TotalRequests:N0} requests, {today.TotalTokens:N0} tokens, {Cost(today.TotalCost)}.");
            Console.WriteLine($"Tracked API usage overall: {all.TotalRequests:N0} requests, {all.TotalTokens:N0} tokens, {Cost(all.TotalCost)}.");
            foreach (var (model, modelTokens) in all.TokensByModel.Where(kv => kv.Key.Length > 0).OrderByDescending(kv => kv.Value).Take(5))
            {
                var modelCost = all.CostByModel.GetValueOrDefault(model);
                Console.WriteLine($"  {model,-40} {modelTokens,12:N0} tokens{(modelCost > 0 ? $"  ${modelCost:0.0000}" : "")}");
            }
        }
        catch (Exception ex) { Console.WriteLine($"Usage history is unavailable: {ex.Message}"); }
    }

    private async Task PrintStatusAsync()
    {
        var info = _runner.Sessions is { } catalog ? await catalog.GetAsync(_conversationId).ConfigureAwait(false) : null;
        Console.WriteLine($"Repository:  {await CurrentRootAsync().ConfigureAwait(false)}");
        Console.WriteLine($"Session:     {_conversationId}{(info is null ? " (not saved yet)" : $"  \"{info.Title}\"")}");
        Console.WriteLine($"Lane:        {_lane ?? "none"}{(_runner.ModelOverride is { } m ? $"  model {m}" : "")}");
        Console.WriteLine($"Permissions: {SwarmCore.Coding.Permissions.CodingPermissionPolicy.Name(_runner.PermissionMode)}");
        Console.WriteLine($"Plan mode:   {(_runner.PlanMode ? (_runner.PlanAwaitingApproval ? "on (plan delivered; /approve)" : "on") : "off")}");
        Console.WriteLine($"Memory:      {(await _runner.IsTemporaryAsync(_conversationId).ConfigureAwait(false) ? "off (temporary)" : "on")}");
        Console.WriteLine($"Usage:       {(_runner.SessionTokens is { } t ? $"{t:N0} reported tokens" : "no usage reported")}{(_runner.SessionCostUsd is { } c ? $", ${c:0.0000}" : "")}");
        if (_runner.CompactNextTurn) Console.WriteLine("Next turn:   compacts the working context first");
        var agents = _runner.Agents?.Team.Children(_conversationId) ?? [];
        if (agents.Count > 0) Console.WriteLine($"Agents:      {agents.Count(a => !a.IsTerminal)} working, {agents.Count(a => a.IsTerminal)} finished (/agents)");
    }

    private void PrintAgents()
    {
        if (_runner.Agents is not { } host) { Console.WriteLine("Agents are unavailable in this host."); return; }
        var children = host.Team.Children(_conversationId);
        if (children.Count == 0) { Console.WriteLine("This session has started no agents."); return; }
        Print(children, 0);

        void Print(IReadOnlyList<SwarmCore.Coding.Agents.AgentRecord> agents, int indent)
        {
            foreach (var agent in agents)
            {
                var elapsed = agent.StartedUtc is { } s ? (agent.FinishedUtc ?? DateTime.UtcNow) - s : TimeSpan.Zero;
                Console.WriteLine($"{new string(' ', indent * 2)}{agent.Id[..Math.Min(8, agent.Id.Length)]}  {agent.State.ToString().ToLowerInvariant(),-11} {Truncate(agent.Title, 50)}"
                    + $"{(agent.Agent is { } role ? $"  [{role}]" : "")}{(agent.Lane is { } lane ? $"  {lane}" : "")}  {elapsed.TotalSeconds:0}s, {agent.ToolCalls} tools"
                    + $"{(agent.Activity is { } activity && !agent.IsTerminal ? $"  {activity}" : "")}{(agent.Worktree is { } wt ? $"  worktree {wt.Branch}" : "")}");
                Print(host.Team.Children(agent.Id), indent + 1);
            }
        }
    }

    private void PrintMcpServers()
    {
        if (DataPaths is null) { Console.WriteLine("MCP servers are unavailable in this host."); return; }
        var file = new SwarmCode.Hosting.Mcp.ExternalMcpServersFile(DataPaths);
        var snapshot = file.Read();
        Console.WriteLine($"External MCP servers ({file.Path}):");
        if (snapshot.Servers.Count == 0) Console.WriteLine("  none configured (Settings > Connected data in the desktop app, or edit the file)");
        foreach (var server in snapshot.Servers)
        {
            var transport = server.Url is { } url ? $"http {url}" : $"stdio {server.Launch?.Command} {string.Join(' ', server.Launch?.Arguments ?? [])}".TrimEnd();
            Console.WriteLine($"  {server.Name,-20} {transport}{(server.Trusted ? "  trusted" : "")}{(server.Required ? "  required" : "")}{(server.BearerTokenReference is null ? "" : "  (bearer from vault)")}");
        }
        foreach (var problem in snapshot.Problems) Console.WriteLine($"  skipped: {problem}");
        var bridge = (Services?.GetService(typeof(Microsoft.Extensions.Options.IOptions<SwarmCore.Coding.CodingOptions>)) as Microsoft.Extensions.Options.IOptions<SwarmCore.Coding.CodingOptions>)?.Value.NativeAgents;
        if (bridge is not null)
            Console.WriteLine(bridge.McpServer is { IsConfigured: true }
                ? "Host tool bridge for native CLIs: available (swarmcode --mcp-server)."
                : $"Host tool bridge for native CLIs: unavailable{(bridge.McpServerUnavailableReason is { } why ? $" ({why})" : "")}.");
    }

    private async Task ExportAsync(string? path)
    {
        if (_runner.Sessions is not { } catalog
            || Services?.GetService(typeof(SwarmCore.Agent.ToolUseEngine.IAgentSessionStore)) is not SwarmCore.Agent.ToolUseEngine.IAgentSessionStore store)
        { Console.WriteLine("Export is unavailable in this host."); return; }
        try
        {
            if (!_sessionKnown && await catalog.GetAsync(_conversationId).ConfigureAwait(false) is null)
            { Console.WriteLine("Nothing to export yet."); return; }
            var folder = DataPaths is { } paths ? Path.Combine(paths.RootDirectory, "exports")
                : string.IsNullOrWhiteSpace(path) ? await CurrentRootAsync().ConfigureAwait(false) : null;
            var export = await SwarmCode.Hosting.SessionTranscriptExport.WriteAsync(catalog, store, _conversationId, path, folder,
                ct => _runner.ReadSelectedWorkspaceAsync(_conversationId, ct)).ConfigureAwait(false);
            Console.WriteLine(export is null ? "Nothing to export yet." : $"Exported {export.MessageCount} messages to {export.Path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        { Console.WriteLine($"Could not write the export: {ex.Message}"); }
    }

    private static string Truncate(string text, int max)
    {
        text = text.Replace('\n', ' ').Trim();
        return text.Length <= max ? text : text[..(max - 1)] + "…";
    }

    private async Task HandleSecretCommandAsync(string line)
    {
        var outcome = await _secrets!.HandleCommandAsync(line).ConfigureAwait(false);
        if (outcome.PromptForValueName is { } name)
        {
            var value = ReadHidden($"Value for {name}: ");
            if (value.Length == 0) { Console.WriteLine("Nothing saved."); return; }
            await _secrets.StoreAsync(name, value, site: outcome.PromptForValueSite).ConfigureAwait(false);
            Console.WriteLine(SecretIntake.SavedMessage(name, outcome.PromptForValueSite));
            return;
        }
        if (outcome.Message is not null) Console.WriteLine(outcome.Message);
    }

    /// <summary>Reads a line without echoing it so secrets stay out of the terminal scrollback.</summary>
    private static string ReadHidden(string prompt)
    {
        Console.Write(prompt);
        if (Console.IsInputRedirected) return Console.ReadLine()?.Trim() ?? "";
        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
            if (key.KeyChar != '\0') sb.Append(key.KeyChar);
        }
        Console.WriteLine();
        return sb.ToString().Trim();
    }

    private static string? ResolveKeyProvider(string input) => input.ToLowerInvariant() switch
    {
        "openai" => "OpenAI",
        "anthropic" or "claude" => "Claude",
        "gemini" or "google" => "Gemini",
        "openrouter" => "OpenRouter",
        "deepseek" => "DeepSeek",
        "grok" or "xai" => "Grok",
        "huggingface" or "hf" => "HuggingFace",
        "venice" => "Venice",
        _ => null,
    };

    private void PrintLanes()
    {
        if (_orchestrator.Lanes.Count == 0)
        {
            Console.WriteLine("No lanes configured.");
            return;
        }
        foreach (var lane in _orchestrator.Lanes.OrderBy(l => l.Priority))
        {
            var marker = string.Equals(lane.Name, _lane, StringComparison.OrdinalIgnoreCase) ? "*" : " ";
            Console.WriteLine($"{marker} {lane.Name,-12} {lane.Provider}/{lane.Model}  (priority {lane.Priority})");
        }
    }

    private async Task<IReadOnlyList<CustomCommand>> CustomCommandsAsync()
        => CustomCommandCatalog.Discover(await CurrentRootAsync().ConfigureAwait(false), DataPaths?.RootDirectory, BuiltInCommands);

    /// <summary>Shows the repository's hooks.json and asks once per content hash before any of it may run.</summary>
    private async Task OfferRepositoryHooksAsync(bool onlyWhenPending)
    {
        if (Services?.GetService(typeof(SwarmCore.Coding.Extensions.ICodingHookSource)) is not SwarmCore.Coding.Extensions.ICodingHookSource source
            || Services.GetService(typeof(SwarmCore.Coding.Extensions.ICodingHookApprovalStore)) is not SwarmCore.Coding.Extensions.ICodingHookApprovalStore approvals)
        {
            if (!onlyWhenPending) Console.WriteLine("Hooks are unavailable in this host.");
            return;
        }
        var root = await CurrentRootAsync().ConfigureAwait(false);
        var inspection = await source.InspectRepositoryAsync(root).ConfigureAwait(false);
        if (inspection is null || !inspection.Exists)
        {
            if (!onlyWhenPending) Console.WriteLine("This repository has no .swarmcode/hooks.json. User hooks live in settings.json under Coding:Hooks.");
            return;
        }
        if (inspection.Problem is not null) { Console.WriteLine($"Repository hooks are off: {inspection.Problem}"); return; }
        if (inspection.Approved)
        {
            if (!onlyWhenPending) Console.WriteLine($"Repository hooks are allowed ({inspection.Hooks.Count}). Edit the file and they need approval again.");
            return;
        }
        if (inspection.Hooks.Count == 0) return;
        Console.WriteLine(SwarmCode.Hosting.Extensions.SwarmCodeExtensions.DescribeApprovalRequest(inspection) + " [y/N] ");
        if (Console.IsInputRedirected) { Console.WriteLine("(not allowed: no interactive answer)"); return; }
        var answer = Console.ReadLine()?.Trim();
        if (string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
        {
            await CurrentRootAsync().ConfigureAwait(false);
            await approvals.ApproveAsync(root, inspection.Sha256!).ConfigureAwait(false);
            Console.WriteLine("Repository hooks allowed for this content. Any change to the file asks again.");
        }
        else Console.WriteLine("Repository hooks stay off. Type /hooks to decide later.");
    }

    /// <summary>
    /// Shows the repository's permission rules (.swarmcode/settings.json, .claude/settings.json). Deny rules always apply;
    /// allow rules apply only after the person approves the current content, asked once per content digest.
    /// </summary>
    private async Task OfferRepositoryPermissionsAsync(bool onlyWhenPending)
    {
        if (Services is null)
        {
            if (!onlyWhenPending) Console.WriteLine("Repository permission rules are unavailable in this host.");
            return;
        }
        var root = await CurrentRootAsync().ConfigureAwait(false);
        var inspection = await SwarmCode.Hosting.SwarmCodePermissions.InspectRepositoryAsync(Services, root).ConfigureAwait(false);
        if (!inspection.Exists)
        {
            if (!onlyWhenPending) Console.WriteLine("This repository has no .swarmcode/settings.json or .claude/settings.json with permission rules. Your own rules live in settings.json under Coding:Permissions.");
            return;
        }
        foreach (var problem in inspection.Problems) Console.WriteLine($"Repository permission rules skipped: {problem}");
        if (!onlyWhenPending)
        {
            Console.WriteLine("Repository deny rules (always applied): " + (inspection.Deny.Count == 0 ? "none" : string.Join(", ", inspection.Deny)));
            Console.WriteLine("Repository allow rules: " + (inspection.Allow.Count == 0 ? "none" : string.Join(", ", inspection.Allow))
                + (inspection.Allow.Count == 0 ? "" : inspection.Approved ? " (allowed; edit the files and they need approval again)" : " (not allowed)"));
        }
        if (!inspection.NeedsApproval) return;
        Console.WriteLine(SwarmCode.Hosting.SwarmCodePermissions.DescribeApprovalRequest(inspection) + " [y/N] ");
        if (Console.IsInputRedirected) { Console.WriteLine("(not allowed: no interactive answer)"); return; }
        var answer = Console.ReadLine()?.Trim();
        if (Services.GetService(typeof(SwarmCore.Coding.Permissions.ICodingRepositorySettingsApprovalStore)) is not SwarmCore.Coding.Permissions.ICodingRepositorySettingsApprovalStore approvals)
        {
            Console.WriteLine("This host does not store repository permission approvals, so the allow rules stay off.");
            return;
        }
        if (string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
        {
            await CurrentRootAsync().ConfigureAwait(false);
            await approvals.ApproveAsync(root, inspection.Sha256!).ConfigureAwait(false);
            Console.WriteLine("Repository allow rules apply from the next message. Any change to the files asks again.");
        }
        else Console.WriteLine("Repository allow rules stay off (deny rules still apply). Type /permissions to decide later.");
    }

    private async Task PrintModelAsync()
    {
        SwarmCode.Hosting.WorkspaceSessionInfo? current;
        try
        {
            current = _runner.Decisions is { } decisions
                ? await decisions.RestoreSelectionAsync(_conversationId).ConfigureAwait(false)
                : _runner.Sessions is { } sessions ? await sessions.GetAsync(_conversationId).ConfigureAwait(false) : null;
        }
        catch (InvalidOperationException)
        {
            Console.WriteLine("This session changed or is unavailable. Use /resume to reopen it or /new to start again.");
            return;
        }
        if (current is null && _sessionKnown)
        { Console.WriteLine("This session is unavailable. Use /new before choosing a model."); return; }
        var target = _explicitLane ? _lane : current?.Selection?.Route ?? current?.LaneName ?? _lane;
        if (_orchestrator.ResolveLane(target) is not { } selected)
        { Console.WriteLine($"Lane '{target}' is unavailable. Use /lanes, then /lane <name>."); return; }
        // Match the next request without caching this observation as a new user choice.
        var model = _explicitLane ? _runner.ModelOverride ?? selected.Model
            : current?.Selection?.Model ?? current?.ModelChoices.GetValueOrDefault(selected.Name) ?? selected.Model;
        Console.WriteLine($"Current model: {model} for lane {selected.Name} ({selected.Provider}). Usage: /model <id> or /model auto");
    }

    private async Task<bool> SelectModelAsync(string? model)
    {
        if (_runner.Sessions is { } sessions)
        {
            var current = await sessions.GetAsync(_conversationId).ConfigureAwait(false);
            if (current is null && !_sessionKnown)
            {
                await _runner.EnsureSelectedTaskAsync(_conversationId).ConfigureAwait(false);
                current = await sessions.GetAsync(_conversationId).ConfigureAwait(false);
            }
            if (current is null)
            { Console.WriteLine("This session is unavailable. Use /new before choosing a model."); return false; }
            _sessionKnown = true;
            current = _runner.Decisions is { } decisions
                ? await decisions.RestoreSelectionAsync(_conversationId).ConfigureAwait(false)
                : await sessions.RestoreLegacySelectionAsync(_conversationId, null, null).ConfigureAwait(false);
            if (current?.Selection is not { } state)
            { Console.WriteLine("This session changed. Choose the model again."); return false; }
            // A pending /lane wins; otherwise target the saved route the next request would use.
            var target = _explicitLane ? _lane : state.Route ?? current.LaneName ?? _lane;
            if (_orchestrator.ResolveLane(target) is not { } selected)
            { Console.WriteLine($"Lane '{target}' is unavailable. Use /lanes, then /lane <name>."); return false; }
            if (!await sessions.TrySetSelectionAsync(_conversationId, state.Revision,
                ModelSelectionPolicy.UserChoice(state, selected.Name, model ?? selected.Model)).ConfigureAwait(false))
            { Console.WriteLine("This session changed. Choose the model again."); return false; }
            _lane = selected.Name;
            _explicitLane = false; // Already saved: later requests must not replay this choice.
        }
        else _explicitLane = true;
        _runner.ModelOverride = model;
        return true;
    }

    private async Task PrintHelpAsync()
    {
        Console.WriteLine("""
            Commands:
              /help                    show this help
              /greeting                show a welcome message
              /lanes                   list lanes (* = current)
              /lane <name>             switch the current lane (offers to install missing CLIs)
              /install [cli]           list or install subscription CLIs (claude, codex, gemini-cli, grok-build)
              /login <cli>             start sign-in for an installed subscription CLI
              /models                  probe providers and list available models
              /keys                    show which provider keys are set (names only)
              /key <provider> [value]  save an API key to the vault (omit the value to type it hidden; brave = web search)
              /secret [--site <host>] <name> [value]   save a password/token/key to the vault (omit the value to type it hidden;
                                       --site limits where it may be sent, else the first host it is sent to is kept)
              /secrets                 list stored secret names (never values)
              /forget <name>           delete a stored secret
              /import-passwords <csv>  import a browser or password-manager CSV export into the vault
              /undo, /rewind           undo the file changes of the last turn (asks first)
              /compare [--models a,b] [--judge c] <prompt>
                                       send one prompt to several models (lane or lane:model); with a judge they review
                                       each other and may concede, and the judge settles a disagreement (/review = same)
              /model [id|auto]         run the lane with an exact model id (auto = the lane's configured model)
              /local-only [on|off]     require verified local inference for this task
              /mode [auto|ask-risky|ask] permission mode: ask before risky or every side effect
              /plan                    toggle plan mode (investigate read-only, propose a plan); /approve implements it
              /goal <objective>        keep working toward a verified goal across turns
              /goal status|pause|resume|cancel
                                       inspect or control the current goal; Ctrl+C pauses a running goal
              /goal start <objective>  start a goal whose wording begins with status, pause, resume, cancel or start
              /compact                 compact the working context at the start of the next message
              /cost                    tokens and cost reported in this process, plus tracked API usage
              /status                  repository, session, lane, modes and usage at a glance
              /agents                  the agents this session started
              /mcp                     configured external MCP servers and the native tool bridge
              /export [path]           save this session's transcript as Markdown
              /init                    write or improve the repository's AGENTS.md
              /sessions, /resume [n|id] list saved sessions of this repository, or switch to one
              /new, /clear             start a new conversation
              /fork                    branch this conversation with its saved history
              /hooks                   show the repository's hooks and allow or keep them off
              /permissions             show the repository's permission rules (deny always applies) and allow or keep off its allow rules
              /quit                    exit
            Prefix a message with @<lane> to run just that message on that lane; @path/to/file attaches that file.
            Agents use stored secrets as {{secret:name}} in shell commands, environment values, and HTTP headers;
            the value is injected when the tool runs and never shown to a model.
            Add your own /commands as markdown in .swarmcode/commands/ (also .claude/commands) or commands/ in the Talavine Code data folder.
            """);
        var custom = await CustomCommandsAsync().ConfigureAwait(false);
        if (custom.Count > 0)
        {
            Console.WriteLine("Custom commands:");
            foreach (var command in custom)
                Console.WriteLine($"  /{command.Name,-23} {command.Description} ({SwarmCore.Coding.Extensions.ExtensionFiles.Label(command.Source)})");
        }
    }

    private async Task<bool> TryInstallMissingCliLaneAsync(string laneName)
    {
        if (!CodingLaneDiscovery.TryResolveSubscriptionCli(laneName, out var descriptor))
        {
            Console.WriteLine($"Unknown lane '{laneName}'. Use /lanes to list lanes.");
            return false;
        }
        var installer = Services?.GetService(typeof(SwarmCode.Hosting.SubscriptionCliInstaller)) as SwarmCode.Hosting.SubscriptionCliInstaller;
        if (installer is null)
        {
            Console.WriteLine($"{descriptor.DisplayName} is not installed. Run `npm install -g {descriptor.NpmPackage}` or `swarmcode --install-cli {descriptor.NativeLaneName}`.");
            return false;
        }
        if (CodingLaneDiscovery.IsCliInstalled(descriptor.ProviderName))
        {
            Console.WriteLine($"Lane '{laneName}' is not in the current lane configuration. Use /lanes to list lanes.");
            return false;
        }
        if (Console.IsInputRedirected)
        {
            Console.WriteLine($"{descriptor.DisplayName} ({descriptor.NpmPackage}) is not installed. Run `/install {descriptor.NativeLaneName}` or `swarmcode --install-cli {descriptor.NativeLaneName}`.");
            return false;
        }
        Console.Write($"{descriptor.DisplayName} ({descriptor.NpmPackage}) is not installed yet. Install it now? [Y/n] ");
        var answer = Console.ReadLine()?.Trim();
        if (!string.IsNullOrEmpty(answer)
            && !answer.Equals("y", StringComparison.OrdinalIgnoreCase)
            && !answer.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("Skipped install.");
            return false;
        }
        return await RunCliInstallAsync(installer, descriptor.ProviderName).ConfigureAwait(false);
    }

    private async Task HandleInstallCommandAsync(string? target)
    {
        var installer = Services?.GetService(typeof(SwarmCode.Hosting.SubscriptionCliInstaller)) as SwarmCode.Hosting.SubscriptionCliInstaller;
        if (installer is null)
        {
            Console.WriteLine("CLI installation is unavailable in this host.");
            return;
        }
        if (string.IsNullOrWhiteSpace(target))
        {
            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
            Console.CancelKeyPress += cancel;
            try
            {
                var entries = await installer.GetStatusesAsync(cts.Token).ConfigureAwait(false);
                foreach (var entry in entries)
                {
                    var state = entry.Status.Stage switch
                    {
                        SwarmCore.LlmRouting.Services.SubscriptionCliStage.Ready => "ready",
                        SwarmCore.LlmRouting.Services.SubscriptionCliStage.NotAuthenticated => $"installed (sign in: /login {entry.Descriptor.NativeLaneName})",
                        SwarmCore.LlmRouting.Services.SubscriptionCliStage.WrongArchitecture => "wrong architecture (reinstall)",
                        SwarmCore.LlmRouting.Services.SubscriptionCliStage.DesktopAppDetected => "desktop app detected (install CLI)",
                        SwarmCore.LlmRouting.Services.SubscriptionCliStage.ProbeUnavailable => "installed (probe busy)",
                        _ => $"not installed (/install {entry.Descriptor.NativeLaneName})",
                    };
                    var ver = string.IsNullOrWhiteSpace(entry.Status.Version) ? "" : $"  {entry.Status.Version}";
                    Console.WriteLine($"  {entry.Descriptor.NativeLaneName,-12} {entry.Descriptor.DisplayName,-16} {state}{ver}");
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { Console.WriteLine("Cancelled."); }
            finally { Console.CancelKeyPress -= cancel; }
            return;
        }
        if (!CodingLaneDiscovery.TryResolveSubscriptionCli(target, out var descriptor))
        {
            Console.WriteLine($"Unknown subscription CLI '{target}'. Use: claude, codex, gemini-cli, or grok-build.");
            return;
        }
        await RunCliInstallAsync(installer, descriptor.ProviderName).ConfigureAwait(false);
    }

    private async Task HandleLoginCommandAsync(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            Console.WriteLine("Usage: /login <claude|codex|gemini-cli|grok-build>");
            return;
        }
        if (!CodingLaneDiscovery.TryResolveSubscriptionCli(target, out var descriptor))
        {
            Console.WriteLine($"Unknown subscription CLI '{target}'. Use: claude, codex, gemini-cli, or grok-build.");
            return;
        }
        var installer = Services?.GetService(typeof(SwarmCode.Hosting.SubscriptionCliInstaller)) as SwarmCode.Hosting.SubscriptionCliInstaller;
        if (installer is null)
        {
            Console.WriteLine($"Run `{descriptor.LoginCommandHint}` in a terminal to sign in.");
            return;
        }
        if (!CodingLaneDiscovery.IsCliInstalled(descriptor.ProviderName))
        {
            Console.WriteLine($"{descriptor.DisplayName} is not installed yet. Run `/install {descriptor.NativeLaneName}` first.");
            return;
        }
        var started = await installer.StartLoginAsync(descriptor.ProviderName).ConfigureAwait(false);
        Console.WriteLine(started
            ? $"Started sign-in for {descriptor.DisplayName}. Complete sign-in in your browser/terminal (or run `{descriptor.LoginCommandHint}` directly), then check with `/install`."
            : $"Could not start sign-in automatically. Run `{descriptor.LoginCommandHint}` in a terminal.");
    }

    private static async Task<bool> RunCliInstallAsync(SwarmCode.Hosting.SubscriptionCliInstaller installer, string target)
    {
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            var progress = new Progress<string>(line =>
            {
                if (!string.IsNullOrWhiteSpace(line)) Console.WriteLine($"  {line}");
            });
            var outcome = await installer.EnsureInstalledAsync(target, progress, cts.Token).ConfigureAwait(false);
            if (!outcome.Succeeded)
            {
                Console.WriteLine($"Could not install {outcome.Descriptor.DisplayName}: {outcome.ErrorSummary}");
                return false;
            }
            var ver = string.IsNullOrWhiteSpace(outcome.Status.Version) ? "" : $" ({outcome.Status.Version})";
            Console.WriteLine(outcome.AlreadyInstalled
                ? $"{outcome.Descriptor.DisplayName} is already installed{ver}."
                : $"Installed {outcome.Descriptor.DisplayName}{ver}.");
            if (outcome.NeedsLogin)
                Console.WriteLine($"Sign in with `/login {outcome.Descriptor.NativeLaneName}` or `{outcome.Descriptor.LoginCommandHint}` before sending prompts on {outcome.Descriptor.NativeLaneName}.");
            return true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Console.WriteLine("Install cancelled.");
            return false;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static string NewConversationId() => Guid.NewGuid().ToString("N");
}
