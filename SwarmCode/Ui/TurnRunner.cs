using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Extensions;
using SwarmCode.Hosting.Secrets;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding;
using SwarmCore.Coding.Agents;
using SwarmCore.Coding.Checkpoints;
using SwarmCore.Coding.Routing;

namespace SwarmCode.Ui;

/// <summary>Runs one user request through the orchestrator and feeds the renderer.</summary>
public sealed class TurnRunner : IDisposable
{
    private CodingTaskOwner? _taskOwner;
    private SelectedTask? _selectedTask;

    private sealed record SessionIdentity(DateTime CreatedUtc, string ProjectRoot, string? WorkingRoot, TaskWorktreeBinding? Binding)
    {
        public static SessionIdentity? From(WorkspaceSessionInfo? session) => session is null
            ? null : new(session.CreatedUtc, session.RepositoryRoot, session.WorkingRoot, session.TaskWorktree);
    }

    private sealed record SelectedTask(string Id, SessionIdentity? Identity, CodingWorkspace? Workspace);

    public async Task SelectTaskAsync(string id, CancellationToken ct = default, Func<Task>? finishPrevious = null,
        bool requireSaved = false, WorkspaceSessionInfo? expectedSession = null, string? freshWorkspaceRoot = null)
    {
        if (_selectedTask?.Id == id)
        {
            if ((requireSaved && _selectedTask.Identity is null)
                || (expectedSession is not null && SessionIdentity.From(expectedSession) != _selectedTask.Identity))
                throw new TaskRecoveryRequiredException("The saved task changed or was deleted. Select it again.");
            return;
        }
        var owners = Services?.GetService<FileTaskOwnership>();
        CodingTaskOwner? next = null;
        SelectedTask candidate;
        try
        {
            next = owners?.Open(id, Services!);
            using (next is null ? null : owners!.Bind(next))
            {
                var session = Sessions is null ? null : await Sessions.GetAsync(id, ct).ConfigureAwait(false);
                var identity = SessionIdentity.From(session);
                if (session is null && requireSaved || expectedSession is not null && identity != SessionIdentity.From(expectedSession))
                    throw new TaskWorktreeUnavailableException("The saved task changed or was deleted. Select it again.");
                if (next is not null) await TaskOwnerRecovery.CheckAsync(Services!, id, ct).ConfigureAwait(false);
                var workspace = await ResolveWorkspaceAsync(id, identity, freshWorkspaceRoot, ct).ConfigureAwait(false);
                candidate = new(id, identity, workspace);
            }
            if (finishPrevious is not null) await finishPrevious().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TaskWorktreeUnavailableException or DirectoryNotFoundException
            || next is null && ex is InvalidOperationException and not (TaskOwnedElsewhereException or TaskRecoveryRequiredException))
        { next?.Dispose(); throw new TaskRecoveryRequiredException(ex.Message); }
        catch { next?.Dispose(); throw; }
        var old = _taskOwner;
        _taskOwner = next;
        _selectedTask = candidate;
        Release(old);
    }

    /// <summary>Revalidates the selected task and returns the same workspace captured during admission.</summary>
    public async Task<CodingWorkspace?> ReadSelectedWorkspaceAsync(string id, CancellationToken ct = default)
    {
        var selected = _selectedTask;
        if (selected is null || selected.Id != id)
            throw new TaskWorktreeUnavailableException("Open this task before using its workspace.");
        var current = await ResolveWorkspaceAsync(id, selected.Identity, selected.Workspace?.FullRoot, ct).ConfigureAwait(false);
        if (!ReferenceEquals(selected, _selectedTask) || !SameWorkspace(current, selected.Workspace))
            throw new TaskWorktreeUnavailableException("The task's recorded checkout changed. Reopen the task before continuing.");
        return selected.Workspace;
    }

    private async Task<CodingWorkspace?> ResolveWorkspaceAsync(string id, SessionIdentity? expected, string? freshWorkspaceRoot, CancellationToken ct)
    {
        using var scope = Services?.CreateScope();
        var resolver = scope?.ServiceProvider.GetService<ICodingWorkspaceResolver>();
        var root = expected?.Binding?.Worktree.WorkingRoot ?? expected?.WorkingRoot ?? expected?.ProjectRoot ?? freshWorkspaceRoot ?? RepositoryRoot;
        CodingWorkspace? workspace;
        if (resolver is null)
        {
            if (expected?.Binding is { } binding) await TaskWorktrees.ValidateBindingAsync(binding, ct).ConfigureAwait(false);
            workspace = root is null ? null : new() { RepositoryRoot = root, TaskWorktree = expected?.Binding };
        }
        else
        {
            workspace = await resolver.ResolveAsync(id, ct).ConfigureAwait(false)
                ?? throw new TaskWorktreeUnavailableException("The task's working folder is unavailable.");
        }
        if (Sessions is not null && SessionIdentity.From(await Sessions.GetAsync(id, ct).ConfigureAwait(false)) != expected
            || workspace?.TaskWorktree != expected?.Binding
            || (root is not null && (workspace is null || !SamePath(workspace.FullRoot, root))))
            throw new TaskWorktreeUnavailableException("The task's recorded checkout changed or the task was deleted. Reopen it before continuing.");
        if (workspace is not null && !Directory.Exists(workspace.FullRoot))
            throw new TaskWorktreeUnavailableException("The task's working folder is unavailable.");
        return workspace;
    }

    private static bool SameWorkspace(CodingWorkspace? left, CodingWorkspace? right) => left is null || right is null
        ? left is null && right is null : left.TaskWorktree == right.TaskWorktree && SamePath(left.FullRoot, right.FullRoot);

    private static bool SamePath(string left, string right) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public async Task EnsureSelectedTaskAsync(string id, CancellationToken ct = default)
    {
        var workspace = await ReadSelectedWorkspaceAsync(id, ct).ConfigureAwait(false);
        if (Sessions is null || _selectedTask is not { Identity: null } selected || workspace is null) return;
        await Sessions.EnsureAsync(id, workspace.FullRoot, ct).ConfigureAwait(false);
        var session = await Sessions.GetAsync(id, ct).ConfigureAwait(false);
        if (!ReferenceEquals(selected, _selectedTask) || session is null || session.TaskWorktree is not null
            || session.WorkingRoot is not null || !SamePath(session.RepositoryRoot, workspace.FullRoot))
            throw new TaskWorktreeUnavailableException("The task changed while it was created. Reopen it before continuing.");
        _selectedTask = selected with { Identity = SessionIdentity.From(session) };
    }

    public async Task<SessionStartHookResult> RunSessionStartHooksAsync(string id, string source, CancellationToken ct = default)
    {
        if (Services is null) return SessionStartHookResult.None;
        using var owner = BindSelectedTask();
        var workspace = await ReadSelectedWorkspaceAsync(id, ct).ConfigureAwait(false);
        return await SwarmCodeTurnHooks.SessionStartAsync(Services, id, source, ct, workspace).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> RunSessionEndHooksAsync(string id, string reason, CancellationToken ct = default)
    {
        if (Services is null) return [];
        using var owner = BindSelectedTask();
        try
        {
            var workspace = await ReadSelectedWorkspaceAsync(id, ct).ConfigureAwait(false);
            return await SwarmCodeTurnHooks.SessionEndAsync(Services, id, reason, ct, workspace).ConfigureAwait(false);
        }
        catch (TaskWorktreeUnavailableException ex) { return [ex.Message]; }
    }

    public IDisposable? BindSelectedTask() => _taskOwner is { } owner ? Services!.GetRequiredService<SwarmCode.Hosting.FileTaskOwnership>().Bind(owner) : null;
    public void Dispose() => Release(Interlocked.Exchange(ref _taskOwner, null));
    private void Release(CodingTaskOwner? owner)
    {
        if (owner is null) return;
        try { Services?.GetService<SwarmCore.Coding.Tools.BackgroundShell.BackgroundShellManager>()?.StopAll(owner.TaskId); }
        finally { owner.Dispose(); }
    }
    private readonly ICodingTurnOrchestrator _orchestrator;
    private readonly ConsoleRenderer _renderer;
    private readonly bool? _allowHandOff;
    private readonly SecretIntake? _secrets;

    /// <summary>Personal-memory turn contexts (null: memory not composed).</summary>
    public SwarmCode.Hosting.Memory.SwarmCodeMemoryTurns? MemoryTurns { get; init; }

    /// <summary>Post-turn capture; null skips learning (non-interactive runs).</summary>
    public SwarmCode.Hosting.Memory.SwarmCodeMemoryCapture? MemoryCapture { get; init; }

    /// <summary>
    /// Temporary by command line (<c>--temporary</c>): memory is neither read nor written for any conversation of this run.
    /// A saved session marked temporary (desktop app, scheduled run) is temporary too; see <see cref="IsTemporaryAsync"/>.
    /// </summary>
    public bool Temporary { get; init; }

    /// <summary>
    /// Whether a conversation's turns run with memory off: the command line says so, or the saved session is marked
    /// temporary (so resuming it with <c>--continue</c>, <c>--resume</c> or <c>/resume</c> keeps that promise).
    /// An unreadable session index fails closed.
    /// </summary>
    public async Task<bool> IsTemporaryAsync(string conversationId, CancellationToken ct = default)
    {
        if (Temporary) return true;
        if (Sessions is null) return false;
        try { return (await Sessions.GetAsync(conversationId, ct).ConfigureAwait(false))?.Temporary == true; }
        catch (Exception) when (!ct.IsCancellationRequested) { return true; }
    }
    public SwarmCode.Hosting.DecisionSessionCoordinator? Decisions { get; init; }
    public SwarmCode.Hosting.WorkspaceSessionCatalog? Sessions { get; init; }
    public string? RepositoryRoot { get; init; }

    /// <summary>Agents: marks the console turn as running so its lanes may start agents, and settles them afterwards.</summary>
    public SwarmCode.Hosting.Agents.SwarmCodeAgentHost? Agents { get; init; }

    /// <summary>The allow/deny rules from settings.json (<c>Coding:Permissions</c>). The console runs in Auto mode; deny rules still hold.</summary>
    public SwarmCore.Coding.Permissions.CodingPermissionRules? PermissionRules { get; init; }
    /// <summary>The workspace's services, for UserPromptSubmit and Stop hooks and repository permission rules (null: neither).</summary>
    public IServiceProvider? Services { get; init; }

    /// <summary>
    /// Context from SessionStart hooks, placed in front of the next lane message once (the console shows what the
    /// person typed). The REPL and the -p path set it; <see cref="RunAsync"/> consumes it.
    /// </summary>
    public string? PendingContext { get; set; }
    /// <summary>Working-tree checkpoints for <c>/undo</c>; null takes none (non-interactive runs).</summary>
    public SwarmCore.Coding.Checkpoints.TurnCheckpointService? Checkpoints { get; init; }

    /// <summary>Permission mode for the turns (<c>--permission-mode</c>, <c>/mode</c>); the console defaults to Auto. Deny rules always hold.</summary>
    public SwarmCore.Coding.Permissions.CodingPermissionMode PermissionMode { get; set; } = SwarmCore.Coding.Permissions.CodingPermissionMode.Auto;

    /// <summary>Plan mode (<c>--plan</c>, <c>/plan</c>): turns investigate read-only and end with a plan to approve.</summary>
    public bool PlanMode { get; set; }

    /// <summary>True after a plan-mode turn delivered a plan: <c>/approve</c> implements it.</summary>
    public bool PlanAwaitingApproval { get; private set; }
    public void ClearPlanApproval() => PlanAwaitingApproval = false;

    /// <summary>Exact model id for the lane (<c>--model</c>, <c>/model</c>); null uses the lane's configured model.</summary>
    public string? ModelOverride { get; set; }
    /// <summary>The last attempt saved its explicit selection or prepared a request; early aborts retain pending input.</summary>
    public bool LastSelectionConsumed { get; private set; }

    /// <summary>Set by <c>/compact</c>: the next turn compacts the working context before its first model call.</summary>
    public bool CompactNextTurn { get; set; }

    /// <summary>Model iterations per lane attempt (<c>--max-turns</c>); 0 keeps the configured limit.</summary>
    public int MaxIterations { get; init; }

    /// <summary>Tokens and cost the providers reported for this process, by turn and in total (null: nothing reported).</summary>
    public long? SessionTokens => _renderer.SessionTokens;
    public decimal? SessionCostUsd => _renderer.SessionCostUsd;

    private readonly List<(string Conversation, SwarmCore.Coding.Checkpoints.TurnCheckpointRecord Record)> _turnChanges = [];
    private string? _checkpointNotice;

    /// <summary>The newest turn of <paramref name="conversationId"/> whose file changes have not been undone.</summary>
    public SwarmCore.Coding.Checkpoints.TurnCheckpointRecord? LastUndoable(string conversationId)
        => _turnChanges.LastOrDefault(t => t.Conversation == conversationId).Record;

    /// <summary>Forgets an undone turn so the next <c>/undo</c> reaches the one before it.</summary>
    public void MarkUndone(string checkpointId) => _turnChanges.RemoveAll(t => t.Record.CheckpointId == checkpointId);

    /// <summary>Deletes a finished console conversation's checkpoints (its refs serve only this process).</summary>
    public async Task ForgetConversationAsync(string conversationId)
    {
        var checkpoint = LastUndoable(conversationId);
        _turnChanges.RemoveAll(t => t.Conversation == conversationId);
        if (Checkpoints is null || checkpoint is null) return;
        try
        {
            await ReadSelectedWorkspaceAsync(conversationId).ConfigureAwait(false);
            await Checkpoints.DeleteConversationAsync(checkpoint.RepositoryRoot, conversationId).ConfigureAwait(false);
        }
        catch (TaskWorktreeUnavailableException ex) { Console.Error.WriteLine($"[undo] {ex.Message}"); }
        catch (Exception) { /* best effort: retention bounds what is left */ }
    }

    public async Task<TurnUndoResult> PreviewUndoAsync(string id, TurnCheckpointRecord record, CancellationToken ct = default)
    {
        await ReadSelectedWorkspaceAsync(id, ct).ConfigureAwait(false);
        return await Checkpoints!.PreviewUndoAsync(record.RepositoryRoot, id, record.CheckpointId, ct).ConfigureAwait(false);
    }

    public async Task<TurnUndoResult> UndoAsync(string id, TurnCheckpointRecord record, TurnUndoConflictMode mode, CancellationToken ct = default)
    {
        await ReadSelectedWorkspaceAsync(id, ct).ConfigureAwait(false);
        return await Checkpoints!.UndoAsync(record.RepositoryRoot, id, record.CheckpointId, mode, ct).ConfigureAwait(false);
    }

    public TurnRunner(ICodingTurnOrchestrator orchestrator, ConsoleRenderer renderer, bool? allowHandOff, SecretIntake? secrets = null)
    {
        _orchestrator = orchestrator;
        _renderer = renderer;
        _allowHandOff = allowHandOff;
        _secrets = secrets;
    }

    public async Task<TurnOutcome> RunAsync(string conversationId, string message, string? lane, CancellationToken ct, bool explicitLane = true)
        => await RunCoreAsync(conversationId, message, lane, ct, explicitLane).ConfigureAwait(false);

    /// <summary>The provider for an explicit --model choice: named lane, saved session, then configured default.</summary>
    public async Task<CodingLane?> ResolveModelLaneAsync(string? explicitLane, string? conversationId, CancellationToken ct = default)
    {
        if (explicitLane is not null) return _orchestrator.ResolveLane(explicitLane);
        var saved = conversationId is null ? null : Decisions is { } decisions
            ? await decisions.RestoreSelectionAsync(conversationId, ct).ConfigureAwait(false)
            : Sessions is { } sessions ? await sessions.GetAsync(conversationId, ct).ConfigureAwait(false) : null;
        if (conversationId is not null && saved is null) return null;
        return _orchestrator.ResolveLane(saved?.Selection?.Route ?? saved?.LaneName);
    }

    public async Task<bool> RunGoalAsync(CodingGoalCommand command, string conversationId, string? lane,
        CodingPermissionMode mode, bool? allowHandOff, string? model, CancellationToken ct = default, bool explicitLane = false)
    {
        await SelectTaskAsync(conversationId, ct).ConfigureAwait(false);
        using var owner = BindSelectedTask();
        if (Services?.GetService<CodingGoalOrchestrator>() is not { } goals)
        {
            Console.WriteLine("Goals are unavailable in this host.");
            return false;
        }
        if (command.Kind == CodingGoalCommandKind.Invalid) { Console.WriteLine(command.Error); return false; }
        if (command.Kind is CodingGoalCommandKind.Pause or CodingGoalCommandKind.Cancel)
        {
            var controlled = await goals.ControlAsync(conversationId, command.Kind == CodingGoalCommandKind.Pause
                ? CodingGoalControl.Pause : CodingGoalControl.Cancel, ct).ConfigureAwait(false);
            Console.WriteLine(SwarmCode.Hosting.ConversationRunner.FormatGoal(controlled));
            return false;
        }
        var saved = await goals.GetAsync(conversationId, ct).ConfigureAwait(false);
        if (command.Kind == CodingGoalCommandKind.Status)
        {
            Console.WriteLine(SwarmCode.Hosting.ConversationRunner.FormatGoal(saved));
            return false;
        }
        if (PlanMode) { Console.WriteLine("Turn off plan mode with /plan before starting or resuming a goal."); return false; }
        if (command.Kind == CodingGoalCommandKind.Resume && (saved is null || saved.Status is ContinualObjectiveStatus.Completed or ContinualObjectiveStatus.Cancelled or ContinualObjectiveStatus.Idle))
        {
            Console.WriteLine(SwarmCode.Hosting.ConversationRunner.FormatGoal(saved));
            return false;
        }
        PermissionMode = mode;
        ModelOverride = model;
        await RunCoreAsync(conversationId, command.Objective ?? saved!.ObjectiveText, lane, ct,
            explicitLane, goalStart: command.Kind == CodingGoalCommandKind.Start,
            goalId: command.Kind == CodingGoalCommandKind.Resume ? saved!.Id : null, goalHandOff: allowHandOff).ConfigureAwait(false);
        return LastSelectionConsumed;
    }

    private async Task<TurnOutcome> RunCoreAsync(string conversationId, string message, string? lane, CancellationToken ct,
        bool explicitLane, bool goalStart = false, Guid? goalId = null, bool? goalHandOff = null)
    {
        await SelectTaskAsync(conversationId, ct).ConfigureAwait(false);
        using var owner = BindSelectedTask();
        // An explicit lane is the starting preference; --no-handoff separately controls retries.
        explicitLane &= !string.IsNullOrWhiteSpace(lane);
        LastSelectionConsumed = false;
        _renderer.Reset();
        CodingWorkspace? workspace;
        try
        {
            await EnsureSelectedTaskAsync(conversationId, ct).ConfigureAwait(false);
            workspace = await ReadSelectedWorkspaceAsync(conversationId, ct).ConfigureAwait(false);
        }
        catch (TaskWorktreeUnavailableException ex) { Console.Error.WriteLine(ex.Message); return TurnOutcome.Errored; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return TurnOutcome.Abandoned; }
        bool localInferenceOnly;
        try
        {
            localInferenceOnly = Sessions is not null && await Sessions.RequiresLocalInferenceAsync(conversationId, ct).ConfigureAwait(false);
            if (goalId is { } id && Services?.GetService<ICodingGoalStore>() is { } goals
                && await goals.GetAsync(id, ct).ConfigureAwait(false) is { } goal)
                localInferenceOnly |= CodingGoalPayload.Read(goal).LocalInferenceOnly;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return TurnOutcome.Abandoned; }
        catch (Exception) { Console.Error.WriteLine("The task's inference destination could not be loaded. Reopen the task before retrying."); return TurnOutcome.Errored; }
        using var taskBudget = SwarmCore.Abstractions.Budgets.TaskModelBudgetScope.Enter(Services?.GetService<SwarmCore.Abstractions.Budgets.ITaskModelBudgetStore>(), conversationId);
        using var inferenceScope = SwarmCore.Abstractions.LlmRouting.LocalInferenceTaskScope.Enter(localInferenceOnly);

        // Credential values typed into the prompt go to the vault, never to a lane or the transcript.
        if (_secrets is not null)
        {
            try
            {
                var intake = await _secrets.ScrubAsync(message, ct, overwriteExisting: goalId is null).ConfigureAwait(false);
                if (intake.StoredNames.Count > 0)
                {
                    message = intake.Text;
                    Console.Error.WriteLine($"[vault] {intake.Message}");
                }
            }
            catch (OperationCanceledException) { Console.Error.WriteLine("(cancelled)"); return TurnOutcome.Abandoned; }
            catch (Exception)
            {
                Console.Error.WriteLine("[vault] Could not protect credentials. The message was not sent. Retry or save credentials in the vault first.");
                return TurnOutcome.Errored;
            }
        }

        bool temporary;
        try { temporary = await IsTemporaryAsync(conversationId, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { Console.Error.WriteLine("(cancelled)"); return TurnOutcome.Abandoned; }

        var laneMessage = message;
        if (Services is not null && goalId is null)
        {
            SwarmCode.Hosting.Extensions.PromptHookResult prompt;
            try { prompt = await SwarmCodeTurnHooks.BeforePromptAsync(Services, conversationId, message, ct, workspace).ConfigureAwait(false); }
            catch (OperationCanceledException) { Console.Error.WriteLine("(cancelled)"); return TurnOutcome.Abandoned; }
            foreach (var warning in prompt.Warnings) Console.Error.WriteLine($"[hooks] {warning}");
            if (prompt.Blocked)
            {
                Console.Error.WriteLine($"[hooks] A UserPromptSubmit hook blocked this message: {prompt.Reason}");
                return TurnOutcome.Errored;
            }
            laneMessage = prompt.LaneMessage;
        }

        // @path mentions attach the named files to the lane message; the typed text is what memory and titles see.
        try { await ReadSelectedWorkspaceAsync(conversationId, ct).ConfigureAwait(false); }
        catch (TaskWorktreeUnavailableException ex) { Console.Error.WriteLine(ex.Message); return TurnOutcome.Errored; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return TurnOutcome.Abandoned; }
        var root = workspace?.FullRoot;
        if (root is not null && laneMessage.Contains('@'))
        {
            var mentions = SwarmCore.Coding.Prompting.FileMentions.Expand(laneMessage, root);
            laneMessage = mentions.LaneMessage;
            foreach (var m in mentions.Mentions) Console.Error.WriteLine($"[@] attached {m.RelativePath}{(m.IsDirectory ? "/" : "")}");
            foreach (var note in mentions.Notes) Console.Error.WriteLine($"[@] {note}");
        }

        // SessionStart hook context goes in front of the first lane message of the session, once.
        var sessionContext = PendingContext;
        PendingContext = null;
        laneMessage = SwarmCore.Coding.Extensions.CodingHooks.WithSessionContext(laneMessage, sessionContext);

        // The settings rules plus the repository's own (deny always; allow once approved), under the chosen mode.
        var policy = Services is null
            ? SwarmCore.Coding.Permissions.CodingPermissionPolicy.From(PermissionMode, PermissionRules)
            : await SwarmCodePermissions.PolicyAsync(PermissionMode, Services, PermissionRules, root).ConfigureAwait(false);

        var planTurn = PlanMode;
        var compactFirst = CompactNextTurn;
        CompactNextTurn = false;
        PlanAwaitingApproval = false;
        var request = SwarmCode.Hosting.SwarmCodeTurnPolicy.Apply(new CodingTurnRequest
        {
            LocalInferenceOnly = localInferenceOnly,
            ConversationId = conversationId,
            Workspace = workspace,
            UserMessage = laneMessage,
            // Hook context and @file contents travel with the lane message; the person's authenticated words stay the typed text.
            AuthenticatedOriginalUserMessage = goalId is not null || laneMessage != message ? message : null,
            LaneName = lane,
            ModelOverride = ModelOverride,
            AllowHandOff = goalHandOff ?? _allowHandOff,
            IsContinuation = goalId is not null,
            RememberModelResponses = !temporary,
            PlanMode = planTurn,
            CompactWorkingContextFirst = compactFirst,
            // A per-job limits record replaces configuration in the harness, so start with the configured
            // snapshot before overriding the one CLI flag. No flag leaves configuration resolved by the harness.
            ExecutionLimits = MaxIterations > 0
                ? (Services?.GetService<IOptions<CodingOptions>>()?.Value.ExecutionLimits ?? new CodingExecutionLimits())
                    .WithMaxIterations(MaxIterations)
                : null,
        }, policy, "swarmcode-cli");

        var memoryTurn = MemoryTurns?.Create(conversationId, temporary || localInferenceOnly, goalId is null ? message : null, Guid.NewGuid().ToString("N"));
        TurnCheckpoint? checkpoint = null;
        long? revision = null;
        var reassessModel = true;
        var agentTurn = Agents?.BeginExternalTurn(conversationId);
        ContinualObjectiveSnapshot? finalGoal = null;
        bool CompletedSuccessfully() => finalGoal is not null
            ? finalGoal.Status == ContinualObjectiveStatus.Completed : _renderer.Outcome == TurnOutcome.Completed;
        try
        {
            await ReadSelectedWorkspaceAsync(conversationId, ct).ConfigureAwait(false);
            checkpoint = await BeginCheckpointAsync(conversationId, root, ct).ConfigureAwait(false);
            if (Decisions is not null && Sessions is not null && root is not null)
            {
                if (explicitLane && lane is not null && _orchestrator.ResolveLane(lane) is { } selected)
                {
                    await Sessions.SetUserLaneAsync(conversationId, selected.Name, ModelOverride ?? selected.Model, ct).ConfigureAwait(false);
                    LastSelectionConsumed = true;
                }
                await ReadSelectedWorkspaceAsync(conversationId, ct).ConfigureAwait(false);
                var selection = await Decisions.PrepareAsync(conversationId, message, lane, ModelOverride, _orchestrator.Lanes, goalId is not null, ct).ConfigureAwait(false);
                request = request with { LaneName = selection.Lane, ModelOverride = selection.Model };
                revision = selection.Revision;
                if (selection.Notice is { } notice) Console.Error.WriteLine(notice);
            }
            await ReadSelectedWorkspaceAsync(conversationId, ct).ConfigureAwait(false);
            LastSelectionConsumed = true;
            var stream = _orchestrator.RunAsync(request, ct);
            if (goalStart || goalId is not null)
            {
                var goals = Services!.GetRequiredService<CodingGoalOrchestrator>();
                finalGoal = goalStart ? await goals.StartAsync(request, ct).ConfigureAwait(false)
                    : await goals.ControlAsync(conversationId, CodingGoalControl.Resume, ct).ConfigureAwait(false);
                if (finalGoal is null || goalId is not null && finalGoal.Id != goalId)
                    throw new InvalidOperationException("The saved goal changed. Check /goal status before resuming.");
                stream = goals.RunAsync(request, finalGoal.Id, ct);
            }
            using (memoryTurn is null ? null : MemoryTurns!.Begin(memoryTurn))
                await foreach (var evt in stream.ConfigureAwait(false))
                {
                    if (evt is CodingGoalChanged changed)
                    {
                        finalGoal = changed.Goal;
                        if (finalGoal.Status == ContinualObjectiveStatus.Completed) _renderer.FinishVerifiedGoal();
                        Console.Error.WriteLine(SwarmCode.Hosting.ConversationRunner.FormatGoal(finalGoal));
                    }
                    _renderer.Render(evt);
                    if (evt is CodingLanesExhausted { ReassessModel: false }) reassessModel = false;
                    if (Decisions is not null && evt is CodingLaneSelected selected)
                        revision = await Decisions.ObserveAsync(conversationId, revision, selected.Lane, selected.Attempt > 1, ct).ConfigureAwait(false);
                }
            // A plan turn ends with the plan and no acceptance event; the delivered plan is the completed result.
            if (planTurn) _renderer.FinishWithoutAcceptance();
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("(cancelled)");
            return TurnOutcome.Abandoned;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine($"error: {ex.Message}");
            return TurnOutcome.Errored;
        }
        finally
        {
            if (Services is not null)
                foreach (var warning in await RunStopHooksAsync(conversationId, workspace,
                             CompletedSuccessfully(), ct.IsCancellationRequested, _renderer.Outcome == TurnOutcome.Errored ? "turn failed" : null).ConfigureAwait(false))
                    Console.Error.WriteLine($"[hooks] {warning}");
            if (checkpoint is not null) await CompleteCheckpointAsync(conversationId, checkpoint).ConfigureAwait(false);
            agentTurn?.Dispose();
            if (Agents is not null)
                await Agents.Team.ReportTurnFinishedAsync(conversationId, new SwarmCore.Coding.Agents.AgentTurnOutcome(
                    CompletedSuccessfully(), ct.IsCancellationRequested, null, null, 0), CancellationToken.None).ConfigureAwait(false);
        }

        if (planTurn && _renderer.Outcome == TurnOutcome.Completed)
        {
            PlanAwaitingApproval = true;
            Console.Error.WriteLine("[plan] Plan delivered. Type /approve to implement it, or keep discussing (plan mode stays on; /plan turns it off).");
        }
        if (memoryTurn is not null && CompletedSuccessfully()) MemoryCapture?.Schedule(memoryTurn);
        if (Decisions is not null && reassessModel && !CompletedSuccessfully()
            && finalGoal?.Status is not (ContinualObjectiveStatus.WaitingForInput or ContinualObjectiveStatus.Paused or ContinualObjectiveStatus.Cancelled))
            await Decisions.MarkFailedAsync(conversationId, revision, ct).ConfigureAwait(false);
        if (finalGoal is not null)
            return finalGoal.Status == ContinualObjectiveStatus.Completed ? TurnOutcome.Completed : TurnOutcome.Exhausted;
        return _renderer.Outcome == TurnOutcome.None ? TurnOutcome.Errored : _renderer.Outcome;
    }

    private async Task<IReadOnlyList<string>> RunStopHooksAsync(string id, CodingWorkspace? workspace, bool completed, bool cancelled, string? error)
    {
        try
        {
            await ReadSelectedWorkspaceAsync(id).ConfigureAwait(false);
            return await SwarmCodeTurnHooks.AfterTurnAsync(Services!, id, completed, cancelled, error, workspace).ConfigureAwait(false);
        }
        catch (TaskWorktreeUnavailableException ex) { return [ex.Message]; }
    }

    private async Task<TurnCheckpoint?> BeginCheckpointAsync(string conversationId, string? root, CancellationToken ct)
    {
        if (Checkpoints is null || root is null) return null;
        try
        {
            var start = await Checkpoints.BeginAsync(root, conversationId, ct).ConfigureAwait(false);
            if (start.Checkpoint is null && !start.NotARepository && start.UnavailableReason is { } reason && reason != _checkpointNotice)
            {
                _checkpointNotice = reason;
                Console.Error.WriteLine($"[undo] This turn cannot be undone: {reason}");
            }
            return start.Checkpoint;
        }
        catch (Exception) { return null; } // never blocks the turn
    }

    private async Task CompleteCheckpointAsync(string conversationId, TurnCheckpoint checkpoint)
    {
        try
        {
            await ReadSelectedWorkspaceAsync(conversationId).ConfigureAwait(false);
            var record = await Checkpoints!.CompleteAsync(checkpoint, CancellationToken.None).ConfigureAwait(false);
            if (record.UnavailableReason is { } reason) { Console.Error.WriteLine($"[undo] This turn cannot be undone: {reason}"); return; }
            if (record.Changes.Count == 0) return;
            _turnChanges.Add((conversationId, record));
            Console.Error.WriteLine($"[{(record.Changes.Count == 1 ? "1 file" : $"{record.Changes.Count} files")} changed · /undo reverts them]");
        }
        catch (TaskWorktreeUnavailableException ex) { Console.Error.WriteLine($"[undo] {ex.Message}"); }
        catch (Exception) { /* the turn's outcome stands; it just has no undo */ }
    }
}
