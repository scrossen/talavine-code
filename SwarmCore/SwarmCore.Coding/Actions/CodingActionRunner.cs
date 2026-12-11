using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Tools;
using SwarmCore.Scripting;
using SwarmCore.Services.Abstractions;

namespace SwarmCore.Coding.Actions;

/// <summary>
/// Optional extension of <see cref="ICodingActionBackgroundStarter"/> that launches an executable + argument list
/// directly via <c>ProcessStartInfo.ArgumentList</c> without shell interpolation and restricts vault secret expansion
/// to declared <c>secretRefs</c>.
/// </summary>
public interface ICodingActionProcessBackgroundStarter : ICodingActionBackgroundStarter
{
    Task<CodingActionBackgroundStartResult> StartProcessAsync(
        string ownerId,
        string name,
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        bool replaceExisting,
        IReadOnlySet<string>? allowedSecrets = null,
        CancellationToken ct = default);
}

/// <summary>
/// Host-neutral execution engine for Talavine Code Actions (Command pipelines, C# scripts, Agent Crystals, and Built-in handlers).
/// Tracks active runs, streams live progress, supports Stop/cancellation with process-tree cleanup,
/// redacts vault secrets, and keeps bounded recent run history.
/// </summary>
public sealed partial class CodingActionRunner
{
    private const int MaxRunHistory = 40;
    private const int MaxOutputChars = 64 * 1024;
    private const int MaxAgentSpawnsPerRun = 12;

    private readonly ICodingActionStore _store;
    private readonly CodingActionScriptHost _scriptHost;
    private readonly Func<ICredentialStore?> _credentials;
    private readonly Func<ICodingActionLlmCallback?> _llm;
    private readonly Func<ICodingActionBackgroundStarter?> _background;
    private readonly Func<ICodingActionBuiltInHandler?> _builtIn;
    private readonly Func<ICodingActionCrystalExecutor?> _crystalExecutor;
    private readonly Func<ICodingActionAgentCallback?> _agentRunner;

    private readonly ConcurrentDictionary<string, ActiveRun> _active = new(StringComparer.Ordinal);
    private readonly object _historyGate = new();
    private readonly LinkedList<CodingActionRunProgress> _history = new();

    public CodingActionRunner(
        ICodingActionStore store,
        CodingActionScriptHost? scriptHost = null,
        Func<ICredentialStore?>? credentials = null,
        Func<ICodingActionLlmCallback?>? llm = null,
        Func<ICodingActionBackgroundStarter?>? background = null,
        Func<ICodingActionBuiltInHandler?>? builtIn = null,
        Func<ICodingActionCrystalExecutor?>? crystalExecutor = null,
        Func<ICodingActionAgentCallback?>? agentRunner = null)
    {
        _store = store;
        _scriptHost = scriptHost ?? new CodingActionScriptHost();
        _credentials = credentials ?? (() => null);
        _llm = llm ?? (() => null);
        _background = background ?? (() => null);
        _builtIn = builtIn ?? (() => null);
        _crystalExecutor = crystalExecutor ?? (() => null);
        _agentRunner = agentRunner ?? (() => null);
    }

    /// <summary>Raised whenever any action run starts, logs output, changes step, finishes, or stops.</summary>
    public event Action<CodingActionRunProgress>? RunChanged;

    public IReadOnlyList<CodingActionRunProgress> RecentRuns
    {
        get
        {
            lock (_historyGate) return _history.ToArray();
        }
    }

    public IReadOnlyList<CodingActionRunProgress> ActiveRuns
        => _active.Values.Select(a => a.Latest).ToArray();

    public CodingActionRunProgress? LatestForAction(string actionId, CodingActionScope? scope = null, bool includeDismissed = false)
    {
        lock (_historyGate)
        {
            return _history.FirstOrDefault(r =>
                string.Equals(r.ActionId, actionId, StringComparison.OrdinalIgnoreCase)
                && (scope is null || r.Scope == scope.Value)
                && (includeDismissed || !r.Dismissed));
        }
    }

    public CodingActionRunProgress? LatestForSession(string sessionId, bool includeDismissed = false)
    {
        lock (_historyGate)
        {
            return _history.FirstOrDefault(r =>
                string.Equals(r.SessionId, sessionId, StringComparison.Ordinal)
                && (includeDismissed || !r.Dismissed));
        }
    }

    /// <summary>Dismisses a finished action run so banners and failure badges clear across UI surfaces while keeping audit history.</summary>
    public bool DismissRun(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId)) return false;
        CodingActionRunProgress? updated = null;
        lock (_historyGate)
        {
            var node = _history.First;
            while (node is not null)
            {
                if (string.Equals(node.Value.RunId, runId, StringComparison.Ordinal))
                {
                    if (node.Value.IsActive || node.Value.Dismissed) return false;
                    updated = node.Value with { Dismissed = true };
                    node.Value = updated;
                    break;
                }
                node = node.Next;
            }
        }
        if (updated is null) return false;
        RunChanged?.Invoke(updated);
        return true;
    }

    /// <summary>Marks a finished failed run as handed off to an agent (and optionally dismissed from live error banners).</summary>
    public bool MarkHandedOffToAgent(string runId, string? targetSessionId = null, bool dismiss = true)
    {
        if (string.IsNullOrWhiteSpace(runId)) return false;
        CodingActionRunProgress? updated = null;
        lock (_historyGate)
        {
            var node = _history.First;
            while (node is not null)
            {
                if (string.Equals(node.Value.RunId, runId, StringComparison.Ordinal))
                {
                    if (node.Value.IsActive) return false;
                    var nextDismissed = dismiss || node.Value.Dismissed;
                    var nextSession = !string.IsNullOrWhiteSpace(targetSessionId)
                        ? targetSessionId
                        : node.Value.HandedOffSessionId ?? node.Value.SessionId;
                    if (node.Value.HandedOffToAgent && node.Value.Dismissed == nextDismissed
                        && string.Equals(node.Value.HandedOffSessionId, nextSession, StringComparison.Ordinal))
                        return false;
                    updated = node.Value with
                    {
                        HandedOffToAgent = true,
                        HandedOffSessionId = nextSession,
                        Dismissed = nextDismissed,
                    };
                    node.Value = updated;
                    break;
                }
                node = node.Next;
            }
        }
        if (updated is null) return false;
        RunChanged?.Invoke(updated);
        return true;
    }

    /// <summary>Dismisses any handed-off failed runs associated with <paramref name="sessionId"/> after an agent turn finishes.</summary>
    public int ResolveAgentHandoffsForSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return 0;
        List<CodingActionRunProgress>? changed = null;
        lock (_historyGate)
        {
            var node = _history.First;
            while (node is not null)
            {
                var cur = node.Value;
                if (!cur.IsActive && !cur.Dismissed && cur.HandedOffToAgent
                    && (string.Equals(cur.HandedOffSessionId, sessionId, StringComparison.Ordinal)
                        || string.Equals(cur.SessionId, sessionId, StringComparison.Ordinal)))
                {
                    var next = cur with { Dismissed = true };
                    node.Value = next;
                    (changed ??= []).Add(next);
                }
                node = node.Next;
            }
        }
        if (changed is null) return 0;
        foreach (var item in changed) RunChanged?.Invoke(item);
        return changed.Count;
    }

    public bool IsActionRunning(string actionId, CodingActionScope? scope = null)
        => _active.Values.Any(a =>
            string.Equals(a.Latest.ActionId, actionId, StringComparison.OrdinalIgnoreCase)
            && (scope is null || a.Latest.Scope == scope.Value)
            && a.Latest.IsActive);

    public async Task<bool> StopAsync(string runId, CancellationToken ct = default)
    {
        if (!_active.TryRemove(runId, out var run)) return false;
        run.Cancel();
        if (!string.IsNullOrEmpty(run.Latest.BackgroundShellId) && _background() is { } bg)
        {
            var owner = run.Latest.SessionId ?? "global-actions";
            await bg.StopAsync(owner, run.Latest.BackgroundShellId, ct).ConfigureAwait(false);
        }
        if (run.Latest.IsActive)
        {
            UpdateActive(run, p => p with
            {
                Status = CodingActionRunStatus.Canceled,
                StepLabel = "Stopped",
                Summary = $"{p.ActionName} was stopped.",
                Error = "Stopped by user.",
                EndedUtc = DateTimeOffset.UtcNow,
            });
        }
        return true;
    }

    public async Task<bool> StopByActionAsync(string actionId, CodingActionScope? scope = null, CancellationToken ct = default)
    {
        var matching = _active.Values.Where(a =>
            string.Equals(a.Latest.ActionId, actionId, StringComparison.OrdinalIgnoreCase)
            && (scope is null || a.Latest.Scope == scope.Value)
            && a.Latest.IsActive).ToArray();
        if (matching.Length == 0) return false;
        foreach (var run in matching)
            await StopAsync(run.RunId, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<CodingActionRunResult> RunAsync(CodingActionRunRequest request, CancellationToken ct = default, Guid? requestedRunId = null)
    {
        var runId = requestedRunId?.ToString("N") ?? Guid.NewGuid().ToString("N")[..12];
        var started = DateTimeOffset.UtcNow;

        var resolved = await _store.GetAsync(request.ActionId, request.Scope, request.RepositoryRoot, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            return new CodingActionRunResult(runId, request.ActionId, request.ActionId,
                request.Scope ?? CodingActionScope.Global, CodingActionRunStatus.Failed,
                "", null, $"Crystal '{request.ActionId}' was not found.", null, 0, TimeSpan.Zero);
        }

        var def = resolved.Definition;

        if (!request.IsUserInitiated && !def.AgentCallable)
        {
            var blocked = new CodingActionRunProgress
            {
                RunId = runId,
                ActionId = def.Id,
                ActionName = def.Name,
                Scope = def.Scope,
                Kind = def.Kind,
                SessionId = request.SessionId,
                RepositoryRoot = request.RepositoryRoot,
                Status = CodingActionRunStatus.Failed,
                Error = $"Crystal '{def.Name}' is not marked agent-callable and cannot be run autonomously.",
                StartedUtc = started,
                EndedUtc = DateTimeOffset.UtcNow,
            };
            RecordProgress(blocked);
            return ToResult(blocked);
        }

        // Project/agent-saved Crystals require one-time approval for their exact content SHA-256
        // even for DryRun so unapproved definitions cannot probe preconditions/env/files before approval.
        if (resolved.NeedsRepoApproval && !request.BypassRepoApproval)
        {
            var scopeLabel = def.Scope == CodingActionScope.Project ? "Project" : "Global";
            var approvalSummary = CodingActionCrystalBridge.BuildApprovalSummary(
                def,
                ResolveWorkingRoot(request),
                protectedPaths: null);
            var pending = new CodingActionRunProgress
            {
                RunId = runId,
                ActionId = def.Id,
                ActionName = def.Name,
                Scope = def.Scope,
                Kind = def.Kind,
                SessionId = request.SessionId,
                RepositoryRoot = request.RepositoryRoot,
                Status = CodingActionRunStatus.NeedsApproval,
                Error = $"{scopeLabel} Crystal '{def.Name}' needs one-time approval before running.",
                StartedUtc = started,
                EndedUtc = DateTimeOffset.UtcNow,
                ApprovalSha256 = resolved.ContentSha256,
                PendingArguments = ScrubPendingArguments(request.Arguments, redactor: null),
                ApprovalSummary = approvalSummary,
            };
            RecordProgress(pending);
            return ToResult(pending);
        }

        // Resolve parameters and check required inputs.
        var boundArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<CodingActionParameter>();
        foreach (var param in def.Parameters)
        {
            if (request.Arguments is not null && request.Arguments.TryGetValue(param.Name, out var supplied) && !string.IsNullOrWhiteSpace(supplied))
                boundArgs[param.Name] = supplied;
            else if (param.DefaultValue is not null)
                boundArgs[param.Name] = param.DefaultValue;
            else if (param.Required)
                missing.Add(param);
        }
        if (request.Arguments is not null)
        {
            foreach (var (k, v) in request.Arguments)
                boundArgs.TryAdd(k, v);
        }
        if (missing.Count > 0)
        {
            var needsInput = new CodingActionRunProgress
            {
                RunId = runId,
                ActionId = def.Id,
                ActionName = def.Name,
                Scope = def.Scope,
                Kind = def.Kind,
                SessionId = request.SessionId,
                RepositoryRoot = request.RepositoryRoot,
                Status = CodingActionRunStatus.NeedsInput,
                Summary = "Input required: " + string.Join(", ", missing.Select(m => m.Name)),
                StartedUtc = started,
                EndedUtc = DateTimeOffset.UtcNow,
                MissingParameters = missing,
            };
            RecordProgress(needsInput);
            return ToResult(needsInput);
        }

        // Built-in host actions (e.g., default-installed Build / Run / Test).
        if (def.Kind == CodingActionKind.BuiltIn)
        {
            if (_builtIn() is { } handler)
            {
                var builtInResult = await handler.TryExecuteAsync(def, request, ct).ConfigureAwait(false);
                if (builtInResult is not null)
                {
                    var done = new CodingActionRunProgress
                    {
                        RunId = runId,
                        ActionId = def.Id,
                        ActionName = def.Name,
                        Scope = def.Scope,
                        Kind = def.Kind,
                        SessionId = request.SessionId,
                        RepositoryRoot = request.RepositoryRoot,
                        Status = builtInResult.Succeeded ? CodingActionRunStatus.Succeeded : CodingActionRunStatus.Failed,
                        Output = builtInResult.Output ?? "",
                        Summary = builtInResult.Summary,
                        Error = builtInResult.Error,
                        StartedUtc = started,
                        EndedUtc = DateTimeOffset.UtcNow,
                    };
                    RecordProgress(done);
                    return ToResult(done);
                }
            }
            var unavailable = new CodingActionRunProgress
            {
                RunId = runId,
                ActionId = def.Id,
                ActionName = def.Name,
                Scope = def.Scope,
                Kind = def.Kind,
                SessionId = request.SessionId,
                RepositoryRoot = request.RepositoryRoot,
                Status = CodingActionRunStatus.Failed,
                Error = $"Built-in handler '{def.BuiltInHandler ?? def.Id}' is not available in this host.",
                StartedUtc = started,
                EndedUtc = DateTimeOffset.UtcNow,
            };
            RecordProgress(unavailable);
            return ToResult(unavailable);
        }

        var workingRoot = ResolveWorkingRoot(request);
        if (string.IsNullOrWhiteSpace(workingRoot) || !Directory.Exists(workingRoot))
        {
            var noDir = new CodingActionRunProgress
            {
                RunId = runId,
                ActionId = def.Id,
                ActionName = def.Name,
                Scope = def.Scope,
                Kind = def.Kind,
                SessionId = request.SessionId,
                RepositoryRoot = request.RepositoryRoot,
                Status = CodingActionRunStatus.Failed,
                Error = "Open a repository or working folder before running this action.",
                StartedUtc = started,
                EndedUtc = DateTimeOffset.UtcNow,
            };
            RecordProgress(noDir);
            return ToResult(noDir);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var executionToken = linkedCts.Token;
        var secrets = new ScriptSecretRegistry();
        var outputBuilder = new StringBuilder();
        var outputGate = new object();
        var llmCalls = 0;
        var agentSpawns = 0;
        string? customSummary = null;
        string? backgroundShellId = null;
        CrystalMode? crystalMode = null;
        CrystalEvidenceEnvelope? crystalEvidence = null;
        CrystalSynthesisGuidance? crystalSynthesisGuidance = null;
        IReadOnlyDictionary<string, string>? crystalPendingArgs = null;

        var initial = new CodingActionRunProgress
        {
            RunId = runId,
            ActionId = def.Id,
            ActionName = def.Name,
            Scope = def.Scope,
            Kind = def.Kind,
            SessionId = request.SessionId,
            RepositoryRoot = request.RepositoryRoot ?? workingRoot,
            Status = CodingActionRunStatus.Running,
            StepLabel = request.DryRun ? "Dry run…" : "Starting…",
            StartedUtc = started,
            LastActivityUtc = started,
        };

        var active = new ActiveRun(runId, linkedCts, initial);
        _active[runId] = active;
        RecordProgress(initial);

        var outputNotificationPending = 0;

        void AppendOutput(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var safe = CredentialPatterns.Scrub(secrets.Redact(text), "[redacted]");
            lock (outputGate)
            {
                outputBuilder.Append(safe);
                if (outputBuilder.Length > MaxOutputChars)
                    outputBuilder.Remove(0, outputBuilder.Length - MaxOutputChars);
                var snapshot = outputBuilder.ToString();
                active.Update(p => p with
                {
                    Output = snapshot,
                    LastActivityUtc = DateTimeOffset.UtcNow,
                    LlmCalls = Volatile.Read(ref llmCalls),
                });
            }
            if (Interlocked.Exchange(ref outputNotificationPending, 1) == 0)
                _ = PublishOutputAsync();
        }

        async Task PublishOutputAsync()
        {
            // Coalesce bursts, while still publishing the last chunk when the process goes quiet.
            await Task.Delay(TimeSpan.FromMilliseconds(150)).ConfigureAwait(false);
            Interlocked.Exchange(ref outputNotificationPending, 0);
            if (active.Latest.IsActive)
                UpdateActive(active, p => p);
        }

        void SetStep(string label)
            => UpdateActive(active, p => p with
            {
                StepLabel = secrets.Redact(label),
                LastActivityUtc = DateTimeOffset.UtcNow,
                LlmCalls = Volatile.Read(ref llmCalls),
            });

        async Task<string?> ReadSecretAsync(string secretName)
        {
            executionToken.ThrowIfCancellationRequested();
            if (!def.SecretRefs.Contains(secretName, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Secret '{secretName}' is not declared in this action's secretRefs.");
            if (request.DryRun)
                return "[dry-run-redacted]";
            var store = _credentials();
            if (store is null) return null;
            var value = await store.GetAsync(secretName, executionToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(value)) secrets.Register(value);
            return value;
        }

        async Task<ActionProcessResult> ExecuteProcessAsync(
            string executable,
            IReadOnlyList<string> args,
            string? workingDir,
            IReadOnlyDictionary<string, string>? env,
            bool continueOnError,
            bool expandSecrets)
        {
            executionToken.ThrowIfCancellationRequested();
            var resolvedDir = string.IsNullOrWhiteSpace(workingDir)
                ? workingRoot
                : Path.IsPathRooted(workingDir) ? workingDir : Path.GetFullPath(Path.Combine(workingRoot, workingDir));

            if (request.DryRun)
            {
                var line = $"[dry-run] {CodingActionShell.QuoteCommandLine(executable, args)} (in {resolvedDir})\n";
                AppendOutput(line);
                return new ActionProcessResult(0, line, "");
            }

            // Expand any {{secret:name}} references in arguments or environment values only when requested
            // (command pipelines already expand secrets in the single-pass template scanner so caller arguments
            // cannot inject second-order {{secret:...}} tokens).
            var expandedArgs = new string[args.Count];
            for (var i = 0; i < args.Count; i++)
                expandedArgs[i] = expandSecrets
                    ? await ExpandSecretsAsync(args[i], ReadSecretAsync).ConfigureAwait(false)
                    : args[i];

            Dictionary<string, string>? expandedEnv = null;
            if (env is not null && env.Count > 0)
            {
                expandedEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (k, v) in env)
                    expandedEnv[k] = expandSecrets
                        ? await ExpandSecretsAsync(v, ReadSecretAsync).ConfigureAwait(false)
                        : v;
            }

            AppendOutput($"> {secrets.Redact(CodingActionShell.QuoteCommandLine(executable, expandedArgs))}\n");

            var result = await RunChildProcessAsync(executable, expandedArgs, resolvedDir, expandedEnv, AppendOutput, executionToken).ConfigureAwait(false);
            var safeResult = new ActionProcessResult(
                result.ExitCode,
                CredentialPatterns.Scrub(secrets.Redact(result.Stdout), "[redacted]"),
                CredentialPatterns.Scrub(secrets.Redact(result.Stderr), "[redacted]"));
            if (!safeResult.Succeeded && !continueOnError)
            {
                var reason = string.IsNullOrWhiteSpace(safeResult.Stderr) ? safeResult.Stdout : safeResult.Stderr;
                var detail = string.IsNullOrWhiteSpace(reason) ? "" : ": " + FirstLine(reason);
                throw new ActionStepFailedException($"Command '{executable}' failed with exit code {safeResult.ExitCode}{detail}", safeResult);
            }
            return safeResult;
        }

        async Task<CodingActionBackgroundStartResult> StartBackgroundAsync(
            string executable,
            IReadOnlyList<string> args,
            string? name,
            string? workingDir,
            bool replaceExisting)
        {
            executionToken.ThrowIfCancellationRequested();
            RejectSecretTokensInCallerArgs(request.Arguments);
            ValidateDeclaredSecretReferences(executable, def.SecretRefs);
            foreach (var arg in args)
                ValidateDeclaredSecretReferences(arg, def.SecretRefs);

            var resolvedDir = string.IsNullOrWhiteSpace(workingDir)
                ? workingRoot
                : Path.IsPathRooted(workingDir) ? workingDir : Path.GetFullPath(Path.Combine(workingRoot, workingDir));
            var commandLine = CodingActionShell.QuoteCommandLine(executable, args);
            var label = string.IsNullOrWhiteSpace(name) ? def.Name : name;

            if (request.DryRun)
            {
                AppendOutput($"[dry-run background] {commandLine} (in {resolvedDir})\n");
                return new CodingActionBackgroundStartResult("dry-run", label, resolvedDir);
            }

            var starter = _background()
                ?? throw new InvalidOperationException("Background process execution is not available in this host.");
            var owner = request.SessionId ?? "global-actions";
            CodingActionBackgroundStartResult startedBg;
            if (starter is ICodingActionProcessBackgroundStarter processStarter)
            {
                var allowedSecrets = new HashSet<string>(def.SecretRefs, StringComparer.OrdinalIgnoreCase);
                startedBg = await processStarter.StartProcessAsync(
                    owner, label, executable, args, resolvedDir, replaceExisting, allowedSecrets, executionToken).ConfigureAwait(false);
            }
            else
            {
                startedBg = await starter.StartAsync(owner, label, commandLine, resolvedDir, replaceExisting, executionToken).ConfigureAwait(false);
            }
            backgroundShellId = startedBg.ShellId;
            AppendOutput($"Started background process '{startedBg.Name}' ({startedBg.ShellId}) in {startedBg.WorkingDirectory}.\n");
            UpdateActive(active, p => p with { BackgroundShellId = backgroundShellId });
            return startedBg;
        }

        async Task<string> AskAiAsync(string prompt, string? input, int? maxTokens)
        {
            executionToken.ThrowIfCancellationRequested();
            if (request.DryRun)
            {
                AppendOutput($"[dry-run ai] {FirstLine(prompt)}\n");
                return "[dry-run AI response]";
            }
            var llm = _llm()
                ?? throw new InvalidOperationException("No AI model is configured for micro-LLM calls in this action.");
            Interlocked.Increment(ref llmCalls);
            SetStep("Calling AI helper…");
            var safePrompt = secrets.Redact(prompt);
            var safeInput = secrets.Redact(input);
            var effectiveMax = Math.Clamp(maxTokens ?? def.Llm?.MaxTokens ?? 1024, 32, 8192);
            var text = await llm.CompleteAsync(
                new CodingActionLlmRequest(safePrompt, safeInput, request.SessionLane, request.SessionModel, def.Llm, effectiveMax),
                executionToken).ConfigureAwait(false);
            return secrets.Redact(text ?? "").Trim();
        }

        async Task<CodingActionAgentResult> RunAgentAsync(CodingActionAgentRequest agentReq, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var count = Interlocked.Increment(ref agentSpawns);
            if (count > MaxAgentSpawnsPerRun)
                throw new InvalidOperationException($"Action exceeded the limit of {MaxAgentSpawnsPerRun} sub-agent spawns per run.");

            var runner = _agentRunner()
                ?? throw new InvalidOperationException("Sub-agent execution is not available in this host.");

            SetStep($"Running sub-agent ({agentReq.AgentRole ?? "default"})…");
            var safeTask = CredentialPatterns.Scrub(secrets.Redact(agentReq.Task), "[redacted]");
            var safeTitle = agentReq.Title is null ? null : CredentialPatterns.Scrub(secrets.Redact(agentReq.Title), "[redacted]");
            var result = await runner.RunAgentAsync(
                agentReq with { Task = safeTask, Title = safeTitle },
                token).ConfigureAwait(false);

            var safeOutput = CredentialPatterns.Scrub(secrets.Redact(result.Output ?? ""), "[redacted]");
            var safeError = result.Error is null ? null : CredentialPatterns.Scrub(secrets.Redact(result.Error), "[redacted]");
            AppendOutput($"[agent:{result.AgentId}] state={result.State} ok={result.Succeeded}\n");
            return result with { Output = safeOutput, Error = safeError };
        }

        try
        {
            if (def.Kind == CodingActionKind.Commands)
            {
                await ExecuteCommandPipelineAsync(
                    def,
                    workingRoot,
                    request.RepositoryRoot ?? workingRoot,
                    boundArgs,
                    expandSecrets: !request.DryRun,
                    ReadSecretAsync,
                    SetStep,
                    (exe, stepArgs, wd, _, env, cont) => ExecuteProcessAsync(exe, stepArgs, wd, env, cont, expandSecrets: false),
                    StartBackgroundAsync,
                    linkedCts.Token).ConfigureAwait(false);
            }
            else if (def.Kind == CodingActionKind.CSharp)
            {
                SetStep("Running C# action…");
                var context = new CodingActionContext(
                    request.RepositoryRoot ?? workingRoot,
                    workingRoot,
                    request.SessionId,
                    boundArgs,
                    request.DryRun,
                    executionToken,
                    (exe, stepArgs, wd, _, env, cont) => ExecuteProcessAsync(exe, stepArgs, wd, env, cont, expandSecrets: true),
                    StartBackgroundAsync,
                    AskAiAsync,
                    ReadSecretAsync,
                    msg => AppendOutput(msg + "\n"),
                    SetStep,
                    summary => customSummary = secrets.Redact(summary),
                    RunAgentAsync);

                var scriptResult = await _scriptHost.ExecuteAsync(def.Script ?? "", context, Timeout.InfiniteTimeSpan, executionToken).ConfigureAwait(false);
                executionToken.ThrowIfCancellationRequested();
                if (!scriptResult.Ok)
                {
                    throw new InvalidOperationException(secrets.Redact(scriptResult.Error ?? "C# action failed."));
                }
                if (scriptResult.Value is string returnedText && !string.IsNullOrWhiteSpace(returnedText) && string.IsNullOrWhiteSpace(customSummary))
                {
                    customSummary = secrets.Redact(returnedText.Trim());
                }
            }
            else if (def.Kind == CodingActionKind.Crystal)
            {
                if (string.IsNullOrWhiteSpace(def.CrystalJson))
                {
                    throw new ActionCrystalFailedException(
                        $"Crystal '{def.Name}' has no crystal/0.1 definition.",
                        "schema_invalid",
                        null);
                }
                if (!CrystalCodec.TryParse(def.CrystalJson, out var parsedCrystalDoc, out var validation) || parsedCrystalDoc is null)
                {
                    var errMsg = $"Invalid crystal/0.1 definition ({validation.FirstFailureCode ?? "schema_invalid"}): {string.Join("; ", validation.Errors)}";
                    throw new ActionCrystalFailedException(errMsg, validation.FirstFailureCode ?? "schema_invalid", null);
                }
                crystalMode = parsedCrystalDoc.Mode;

                var executor = _crystalExecutor()
                    ?? throw new ActionCrystalFailedException(
                        $"Crystal executor is not available in this host to run '{def.Name}'.",
                        "executor_unavailable",
                        null);

                // Omit empty/whitespace optional parameter values before forwarding into Crystal typed inputs.
                var crystalArgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (k, v) in boundArgs)
                {
                    if (!string.IsNullOrWhiteSpace(v))
                        crystalArgs[k] = v;
                }

                SetStep(request.DryRun ? "Running Crystal pre-flight…" : "Running Crystal (0 tokens)…");
                var crystalResult = await executor.ExecuteAsync(
                    def,
                    request with { WorkingRoot = workingRoot, Arguments = crystalArgs },
                    AppendOutput,
                    SetStep,
                    executionToken).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(crystalResult.Output))
                    AppendOutput(crystalResult.Output);

                if (!crystalResult.Succeeded && string.Equals(crystalResult.FailureCode, "confirmation_required", StringComparison.Ordinal))
                {
                    var confirmSummary = CodingActionCrystalBridge.BuildApprovalSummary(def, workingRoot, protectedPaths: null);
                    var confirmNeeded = UpdateActive(active, p => p with
                    {
                        Status = CodingActionRunStatus.NeedsApproval,
                        StepLabel = "Confirmation required",
                        Summary = $"Confirmation required to run {def.Name}.",
                        Error = CredentialPatterns.Scrub(secrets.Redact(crystalResult.Error ?? $"Crystal '{def.Name}' requires explicit confirmation before running."), "[redacted]"),
                        NeedsConfirmation = true,
                        PendingArguments = ScrubPendingArguments(crystalArgs, secrets),
                        ApprovalSummary = confirmSummary,
                        CrystalMode = crystalMode,
                        FailureCode = "confirmation_required",
                        LlmCalls = 0,
                        EndedUtc = DateTimeOffset.UtcNow,
                    });
                    _active.TryRemove(runId, out _);
                    return ToResult(confirmNeeded);
                }

                if (!crystalResult.Succeeded)
                {
                    throw new ActionCrystalFailedException(
                        crystalResult.Error ?? $"Crystal '{def.Name}' failed ({crystalResult.FailureCode ?? "failed"}).",
                        crystalResult.FailureCode,
                        crystalResult.RepairPacket);
                }

                if (crystalResult.CrystalMode is { } resolvedMode)
                    crystalMode = resolvedMode;
                crystalEvidence = crystalResult.Evidence;
                crystalSynthesisGuidance = ScrubSynthesisGuidance(crystalResult.SynthesisGuidance, secrets);
                crystalPendingArgs = ScrubPendingArguments(crystalArgs, secrets);

                if (!string.IsNullOrWhiteSpace(crystalResult.Summary))
                    customSummary = CredentialPatterns.Scrub(secrets.Redact(crystalResult.Summary), "[redacted]");
            }

            var finalStatus = backgroundShellId is not null && !request.DryRun
                ? CodingActionRunStatus.BackgroundRunning
                : CodingActionRunStatus.Succeeded;
            var summary = customSummary
                ?? (request.DryRun ? $"Dry run completed for {def.Name}."
                    : finalStatus == CodingActionRunStatus.BackgroundRunning ? $"{def.Name} is running in the background."
                    : $"{def.Name} completed.");

            var finalProgress = UpdateActive(active, p => p with
            {
                Status = finalStatus,
                StepLabel = finalStatus == CodingActionRunStatus.BackgroundRunning ? "Running in background" : "Done",
                Summary = summary,
                BackgroundShellId = backgroundShellId,
                CrystalMode = crystalMode,
                Evidence = crystalEvidence,
                SynthesisGuidance = crystalSynthesisGuidance,
                PendingArguments = crystalPendingArgs ?? p.PendingArguments,
                LlmCalls = Volatile.Read(ref llmCalls),
                EndedUtc = finalStatus == CodingActionRunStatus.BackgroundRunning ? null : DateTimeOffset.UtcNow,
            });
            if (finalStatus != CodingActionRunStatus.BackgroundRunning)
                _active.TryRemove(runId, out _);
            return ToResult(finalProgress);
        }
        catch (OperationCanceledException)
        {
            var canceled = UpdateActive(active, p => p with
            {
                Status = CodingActionRunStatus.Canceled,
                StepLabel = "Stopped",
                Summary = $"{def.Name} was stopped.",
                Error = "Stopped by user.",
                LlmCalls = Volatile.Read(ref llmCalls),
                EndedUtc = DateTimeOffset.UtcNow,
            });
            _active.TryRemove(runId, out _);
            return ToResult(canceled);
        }
        catch (ActionCrystalFailedException ex)
        {
            var safeError = CredentialPatterns.Scrub(secrets.Redact(ex.Message), "[redacted]");
            var failed = UpdateActive(active, p => p with
            {
                Status = CodingActionRunStatus.Failed,
                StepLabel = ex.FailureCode is not null ? $"Failed ({ex.FailureCode})" : "Failed",
                Summary = $"{def.Name} failed.",
                Error = safeError,
                FailureCode = ex.FailureCode,
                RepairPacket = ex.RepairPacket,
                CrystalMode = crystalMode,
                LlmCalls = 0,
                EndedUtc = DateTimeOffset.UtcNow,
            });
            _active.TryRemove(runId, out _);
            return ToResult(failed);
        }
        catch (Exception ex)
        {
            var safeError = CredentialPatterns.Scrub(secrets.Redact(ex.Message), "[redacted]");
            var failed = UpdateActive(active, p => p with
            {
                Status = CodingActionRunStatus.Failed,
                StepLabel = "Failed",
                Summary = $"{def.Name} failed.",
                Error = safeError,
                LlmCalls = Volatile.Read(ref llmCalls),
                EndedUtc = DateTimeOffset.UtcNow,
            });
            _active.TryRemove(runId, out _);
            return ToResult(failed);
        }
        finally
        {
            active.DetachCts();
        }
    }

    private static async Task ExecuteCommandPipelineAsync(
        CodingActionDefinition def,
        string workingRoot,
        string repoRoot,
        IReadOnlyDictionary<string, string> args,
        bool expandSecrets,
        Func<string, Task<string?>> readSecret,
        Action<string> setStep,
        Func<string, IReadOnlyList<string>, string?, int?, IReadOnlyDictionary<string, string>?, bool, Task<ActionProcessResult>> runProcess,
        Func<string, IReadOnlyList<string>, string?, string?, bool, Task<CodingActionBackgroundStartResult>> startBackground,
        CancellationToken ct)
    {
        var steps = def.Steps ?? [];
        if (steps.Count == 0)
            throw new InvalidOperationException($"Action '{def.Name}' has no command steps.");

        string? cachedBranch = null;
        string? cachedDefaultBranch = null;

        async Task<string> ExpandTemplateAsync(string raw, bool allowSecrets)
        {
            if (string.IsNullOrEmpty(raw) || !raw.Contains('{')) return raw;

            var sb = new StringBuilder(raw.Length + 32);
            var i = 0;
            while (i < raw.Length)
            {
                if (raw[i] == '{')
                {
                    // Single-pass handling of {{secret:name}} directly from the static template.
                    // Caller arguments are appended directly and NEVER re-scanned, eliminating second-order secret injection.
                    if (i + 1 < raw.Length && raw[i + 1] == '{')
                    {
                        var closeDouble = raw.IndexOf("}}", i + 2, StringComparison.Ordinal);
                        if (closeDouble >= 0)
                        {
                            var doubleToken = raw[i..(closeDouble + 2)];
                            if (allowSecrets && expandSecrets)
                            {
                                var secMatch = SecretTokenRegex().Match(doubleToken);
                                if (secMatch.Success && secMatch.Index == 0 && secMatch.Length == doubleToken.Length)
                                {
                                    var secretName = secMatch.Groups[1].Value;
                                    var secretVal = await readSecret(secretName).ConfigureAwait(false)
                                        ?? throw new InvalidOperationException($"Vault secret '{secretName}' was not found.");
                                    sb.Append(secretVal);
                                    i = closeDouble + 2;
                                    continue;
                                }
                            }
                            sb.Append(doubleToken);
                            i = closeDouble + 2;
                            continue;
                        }
                        sb.Append("{{");
                        i += 2;
                        continue;
                    }

                    var close = raw.IndexOf('}', i + 1);
                    if (close > i + 1)
                    {
                        // If another '{' appears before '}', treat the outer '{' as literal and advance.
                        var nestedOpen = raw.IndexOf('{', i + 1, close - i - 1);
                        if (nestedOpen < 0)
                        {
                            var token = raw[(i + 1)..close];
                            string? replacement = null;
                            var matched = false;

                            if (string.Equals(token, "repo", StringComparison.OrdinalIgnoreCase))
                            {
                                replacement = repoRoot;
                                matched = true;
                            }
                            else if (string.Equals(token, "workingRoot", StringComparison.OrdinalIgnoreCase))
                            {
                                replacement = workingRoot;
                                matched = true;
                            }
                            else if (string.Equals(token, "branch", StringComparison.OrdinalIgnoreCase))
                            {
                                cachedBranch ??= await ProbeGitAsync(workingRoot, ["rev-parse", "--abbrev-ref", "HEAD"], ct).ConfigureAwait(false);
                                replacement = cachedBranch;
                                matched = true;
                            }
                            else if (string.Equals(token, "defaultBranch", StringComparison.OrdinalIgnoreCase))
                            {
                                cachedDefaultBranch ??= await ProbeDefaultBranchAsync(workingRoot, ct).ConfigureAwait(false);
                                replacement = cachedDefaultBranch;
                                matched = true;
                            }
                            else if (token.StartsWith("arg:", StringComparison.OrdinalIgnoreCase))
                            {
                                var key = token[4..];
                                if (args.TryGetValue(key, out var val))
                                {
                                    replacement = val;
                                    matched = true;
                                }
                            }
                            else if (args.TryGetValue(token, out var directVal))
                            {
                                replacement = directVal;
                                matched = true;
                            }

                            if (matched)
                            {
                                // Single-pass: append directly and advance past '}'; never re-scan replacement!
                                sb.Append(replacement);
                                i = close + 1;
                                continue;
                            }
                        }
                    }
                }

                sb.Append(raw[i]);
                i++;
            }

            return sb.ToString();
        }

        for (var i = 0; i < steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var step = steps[i];
            var stepLabel = string.IsNullOrWhiteSpace(step.Name)
                ? $"Step {i + 1}/{steps.Count}: {step.Executable}"
                : $"Step {i + 1}/{steps.Count}: {step.Name}";
            setStep(stepLabel);

            if (step.Background)
            {
                RejectSecretTokensInCallerArgs(args);
                ValidateDeclaredSecretReferences(step.Executable, def.SecretRefs);
                if (step.Arguments is not null)
                {
                    foreach (var rawArg in step.Arguments)
                        ValidateDeclaredSecretReferences(rawArg, def.SecretRefs);
                }
                ValidateDeclaredSecretReferences(step.WorkingDirectory, def.SecretRefs);
            }

            var exe = await ExpandTemplateAsync(step.Executable, allowSecrets: false).ConfigureAwait(false);
            var stepArgs = new List<string>(step.Arguments?.Count ?? 0);
            if (step.Arguments is not null)
            {
                foreach (var a in step.Arguments)
                    stepArgs.Add(await ExpandTemplateAsync(a, allowSecrets: !step.Background).ConfigureAwait(false));
            }
            var stepDir = step.WorkingDirectory is null ? null : await ExpandTemplateAsync(step.WorkingDirectory, allowSecrets: false).ConfigureAwait(false);

            if (step.Background)
            {
                await startBackground(exe, stepArgs, step.Name ?? def.Name, stepDir, true).ConfigureAwait(false);
            }
            else
            {
                Dictionary<string, string>? stepEnv = null;
                if (step.Environment is not null && step.Environment.Count > 0)
                {
                    stepEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (k, v) in step.Environment)
                        stepEnv[k] = await ExpandTemplateAsync(v, allowSecrets: true).ConfigureAwait(false);
                }
                await runProcess(exe, stepArgs, stepDir, step.TimeoutSeconds, stepEnv, step.ContinueOnError).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> ProbeGitAsync(string workingRoot, string[] args, CancellationToken ct)
    {
        var (exit, stdout, _) = await GitProcess.RunAsync(workingRoot, args, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return exit == 0 ? stdout.Trim() : "";
    }

    private static async Task<string> ProbeDefaultBranchAsync(string workingRoot, CancellationToken ct)
    {
        var sym = await ProbeGitAsync(workingRoot, ["symbolic-ref", "--short", "refs/remotes/origin/HEAD"], ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(sym))
        {
            var slash = sym.IndexOf('/');
            return slash >= 0 && slash < sym.Length - 1 ? sym[(slash + 1)..] : sym;
        }
        foreach (var candidate in new[] { "main", "master" })
        {
            var (exit, _, _) = await GitProcess.RunAsync(workingRoot, ["show-ref", "--verify", "--quiet", "refs/heads/" + candidate], TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            if (exit == 0) return candidate;
        }
        return "main";
    }

    internal static async Task<ActionProcessResult> RunChildProcessAsync(
        string executable,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        Action<string> onOutput,
        CancellationToken ct,
        bool keepOutputTail = false,
        Encoding? outputEncoding = null)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = outputEncoding,
            StandardErrorEncoding = outputEncoding,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (environment is not null)
        {
            foreach (var (k, v) in environment) psi.Environment[k] = v;
        }

        IChildProcess proc;
        try
        {
            proc = ChildProcessLauncher.Start(psi) ?? throw new InvalidOperationException($"Could not start '{executable}'.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return new ActionProcessResult(-1, "", $"Could not start '{executable}': {ex.Message}");
        }

        using (proc)
        {
            try { proc.StandardInput.Close(); } catch { }
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var outGate = new object();
            var errGate = new object();

            async Task PumpAsync(StreamReader reader, StringBuilder sink, object gate, CancellationToken pumpCt)
            {
                var buffer = new char[2048];
                try
                {
                    while (true)
                    {
                        var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), pumpCt).ConfigureAwait(false);
                        if (read <= 0) break;
                        var chunk = new string(buffer, 0, read);
                        lock (gate)
                        {
                            if (keepOutputTail)
                            {
                                sink.Append(chunk);
                                if (sink.Length > MaxOutputChars)
                                    sink.Remove(0, sink.Length - MaxOutputChars);
                            }
                            else if (sink.Length < MaxOutputChars)
                            {
                                var remaining = MaxOutputChars - sink.Length;
                                sink.Append(chunk.Length <= remaining ? chunk : chunk[..remaining]);
                            }
                        }
                        onOutput(chunk);
                    }
                }
                catch (OperationCanceledException) when (pumpCt.IsCancellationRequested)
                {
                }
                catch (IOException)
                {
                }
            }

            var outTask = PumpAsync(proc.StandardOutput, stdout, outGate, ct);
            var errTask = PumpAsync(proc.StandardError, stderr, errGate, ct);

            try
            {
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                string outStr, errStr;
                lock (outGate) outStr = stdout.ToString();
                lock (errGate) errStr = stderr.ToString();
                return new ActionProcessResult(proc.ExitCode, outStr, errStr);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false); } catch { }
                throw;
            }
        }
    }

    [GeneratedRegex(@"\{\{\s*secret\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SecretTokenPrefixRegex();

    [GeneratedRegex(@"\{\{\s*secret\s*:\s*([A-Za-z0-9_][A-Za-z0-9._/\-:]{0,119})\s*\}\}", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SecretTokenRegex();

    private static void RejectSecretTokensInCallerArgs(IReadOnlyDictionary<string, string>? args)
    {
        if (args is null || args.Count == 0) return;
        foreach (var (k, v) in args)
        {
            if (!string.IsNullOrEmpty(v) && SecretTokenPrefixRegex().IsMatch(v))
                throw new InvalidOperationException($"Argument '{k}' cannot contain '{{{{secret:...}}}}' references.");
        }
    }

    private static void ValidateDeclaredSecretReferences(string? text, IReadOnlyList<string> secretRefs)
    {
        if (string.IsNullOrEmpty(text) || !SecretTokenPrefixRegex().IsMatch(text))
            return;
        var matches = SecretTokenRegex().Matches(text);
        if (matches.Count == 0)
            throw new InvalidOperationException("Malformed '{{secret:...}}' reference in background step.");
        foreach (Match m in matches)
        {
            var secretName = m.Groups[1].Value;
            if (!secretRefs.Contains(secretName, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Secret '{secretName}' is not declared in this action's secretRefs.");
        }
    }

    private static async Task<string> ExpandSecretsAsync(string raw, Func<string, Task<string?>> readSecret)
    {
        if (string.IsNullOrEmpty(raw) || !raw.Contains("{{secret:", StringComparison.Ordinal)) return raw;
        var matches = SecretTokenRegex().Matches(raw);
        if (matches.Count == 0) return raw;
        var sb = new StringBuilder(raw.Length);
        var last = 0;
        foreach (Match m in matches)
        {
            sb.Append(raw, last, m.Index - last);
            var name = m.Groups[1].Value;
            var value = await readSecret(name).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Vault secret '{name}' was not found.");
            sb.Append(value);
            last = m.Index + m.Length;
        }
        sb.Append(raw, last, raw.Length - last);
        return sb.ToString();
    }

    private static string? ResolveWorkingRoot(CodingActionRunRequest request)
        => !string.IsNullOrWhiteSpace(request.WorkingRoot) ? request.WorkingRoot : request.RepositoryRoot;

    private CodingActionRunProgress UpdateActive(ActiveRun active, Func<CodingActionRunProgress, CodingActionRunProgress> update)
    {
        var next = active.Update(update);
        RecordProgress(next);
        return next;
    }

    private void RecordProgress(CodingActionRunProgress progress)
    {
        lock (_historyGate)
        {
            var node = _history.First;
            while (node is not null)
            {
                if (node.Value.RunId == progress.RunId)
                {
                    if (!node.Value.IsActive && progress.IsActive)
                        return;
                    _history.Remove(node);
                    break;
                }
                node = node.Next;
            }
            _history.AddFirst(progress);
            while (_history.Count > MaxRunHistory) _history.RemoveLast();
        }
        RunChanged?.Invoke(progress);
    }

    private static CodingActionRunResult ToResult(CodingActionRunProgress p) => new(
        p.RunId, p.ActionId, p.ActionName, p.Scope, p.Status,
        p.Output, p.Summary, p.Error, p.BackgroundShellId, p.LlmCalls,
        p.Elapsed, p.MissingParameters, p.ApprovalSha256, p.FailureCode, p.RepairPacket, p.NeedsConfirmation,
        p.CrystalMode, p.Evidence, p.SynthesisGuidance, p.ApprovalSummary);

    private static CrystalSynthesisGuidance? ScrubSynthesisGuidance(CrystalSynthesisGuidance? guidance, ScriptSecretRegistry redactor)
    {
        if (guidance is null) return null;
        string? ScrubField(string? s)
            => string.IsNullOrWhiteSpace(s) ? s : CredentialPatterns.Scrub(redactor.Redact(s), "[redacted]");
        return new CrystalSynthesisGuidance(
            Instructions: ScrubField(guidance.Instructions),
            SkillPath: ScrubField(guidance.SkillPath),
            SkillContent: ScrubField(guidance.SkillContent),
            SourceLabel: ScrubField(guidance.SourceLabel));
    }

    private static IReadOnlyDictionary<string, string>? ScrubPendingArguments(
        IReadOnlyDictionary<string, string>? args,
        ScriptSecretRegistry? redactor)
    {
        if (args is null || args.Count == 0)
            return null;
        var scrubbed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in args)
        {
            if (string.IsNullOrWhiteSpace(key))
                continue;
            var safe = redactor is not null ? redactor.Redact(value ?? "") : (value ?? "");
            scrubbed[key] = CredentialPatterns.Scrub(safe, "[redacted]");
        }
        return scrubbed.Count > 0 ? scrubbed : null;
    }

    private static string FirstLine(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0) return trimmed.Length <= 160 ? trimmed : trimmed[..160] + "…";
        }
        return "";
    }

    private sealed class ActiveRun(string runId, CancellationTokenSource cts, CodingActionRunProgress initial)
    {
        private readonly object _gate = new();
        private CancellationTokenSource? _cts = cts;
        private CodingActionRunProgress _latest = initial;

        public string RunId { get; } = runId;
        public CodingActionRunProgress Latest { get { lock (_gate) return _latest; } }

        public CodingActionRunProgress Update(Func<CodingActionRunProgress, CodingActionRunProgress> mutate)
        {
            lock (_gate)
            {
                _latest = mutate(_latest);
                return _latest;
            }
        }

        public void Cancel()
        {
            CancellationTokenSource? current;
            lock (_gate) current = _cts;
            if (current is null) return;
            try { current.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void DetachCts()
        {
            lock (_gate) _cts = null;
        }
    }

    private sealed class ActionStepFailedException(string message, ActionProcessResult result) : InvalidOperationException(message)
    {
        public ActionProcessResult Result { get; } = result;
    }

    private sealed class ActionCrystalFailedException(string message, string? failureCode, CrystalRepairPacket? repairPacket) : InvalidOperationException(message)
    {
        public string? FailureCode { get; } = failureCode;
        public CrystalRepairPacket? RepairPacket { get; } = repairPacket;
    }
}
