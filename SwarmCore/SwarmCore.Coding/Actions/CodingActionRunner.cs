using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Tools;
using SwarmCore.Scripting;
using SwarmCore.Services.Abstractions;

namespace SwarmCore.Coding.Actions;

/// <summary>
/// Host-neutral execution engine for Talavine Code Actions (Command pipelines, C# scripts, and Built-in handlers).
/// Tracks active runs, streams live progress, supports Stop/cancellation with process-tree cleanup,
/// redacts vault secrets, and keeps bounded recent run history.
/// </summary>
public sealed partial class CodingActionRunner
{
    private const int MaxRunHistory = 40;
    private const int MaxOutputChars = 64 * 1024;

    private readonly ICodingActionStore _store;
    private readonly CodingActionScriptHost _scriptHost;
    private readonly Func<ICredentialStore?> _credentials;
    private readonly Func<ICodingActionLlmCallback?> _llm;
    private readonly Func<ICodingActionBackgroundStarter?> _background;
    private readonly Func<ICodingActionBuiltInHandler?> _builtIn;

    private readonly ConcurrentDictionary<string, ActiveRun> _active = new(StringComparer.Ordinal);
    private readonly object _historyGate = new();
    private readonly LinkedList<CodingActionRunProgress> _history = new();

    public CodingActionRunner(
        ICodingActionStore store,
        CodingActionScriptHost? scriptHost = null,
        Func<ICredentialStore?>? credentials = null,
        Func<ICodingActionLlmCallback?>? llm = null,
        Func<ICodingActionBackgroundStarter?>? background = null,
        Func<ICodingActionBuiltInHandler?>? builtIn = null)
    {
        _store = store;
        _scriptHost = scriptHost ?? new CodingActionScriptHost();
        _credentials = credentials ?? (() => null);
        _llm = llm ?? (() => null);
        _background = background ?? (() => null);
        _builtIn = builtIn ?? (() => null);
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

    public CodingActionRunProgress? LatestForAction(string actionId, CodingActionScope? scope = null)
    {
        lock (_historyGate)
        {
            return _history.FirstOrDefault(r =>
                string.Equals(r.ActionId, actionId, StringComparison.OrdinalIgnoreCase)
                && (scope is null || r.Scope == scope.Value));
        }
    }

    public CodingActionRunProgress? LatestForSession(string sessionId)
    {
        lock (_historyGate)
        {
            return _history.FirstOrDefault(r => string.Equals(r.SessionId, sessionId, StringComparison.Ordinal));
        }
    }

    public bool IsActionRunning(string actionId, CodingActionScope? scope = null)
        => _active.Values.Any(a =>
            string.Equals(a.Latest.ActionId, actionId, StringComparison.OrdinalIgnoreCase)
            && (scope is null || a.Latest.Scope == scope.Value)
            && a.Latest.IsActive);

    public async Task<bool> StopAsync(string runId, CancellationToken ct = default)
    {
        if (!_active.TryGetValue(runId, out var run)) return false;
        run.Cancel();
        if (!string.IsNullOrEmpty(run.Latest.BackgroundShellId) && _background() is { } bg)
        {
            var owner = run.Latest.SessionId ?? "global-actions";
            await bg.StopAsync(owner, run.Latest.BackgroundShellId, ct).ConfigureAwait(false);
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

    public async Task<CodingActionRunResult> RunAsync(CodingActionRunRequest request, CancellationToken ct = default)
    {
        var runId = Guid.NewGuid().ToString("N")[..12];
        var started = DateTimeOffset.UtcNow;

        var resolved = await _store.GetAsync(request.ActionId, request.Scope, request.RepositoryRoot, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            return new CodingActionRunResult(runId, request.ActionId, request.ActionId,
                request.Scope ?? CodingActionScope.Global, CodingActionRunStatus.Failed,
                "", null, $"Action '{request.ActionId}' was not found.", null, 0, TimeSpan.Zero);
        }

        var def = resolved.Definition;

        // Project actions from an untrusted repo require one-time approval for their exact content SHA-256.
        if (resolved.NeedsRepoApproval && !request.DryRun && !request.BypassRepoApproval)
        {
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
                Error = $"Project action '{def.Name}' needs one-time approval before running.",
                StartedUtc = started,
                EndedUtc = DateTimeOffset.UtcNow,
                ApprovalSha256 = resolved.ContentSha256,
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
        var secrets = new ScriptSecretRegistry();
        var outputBuilder = new StringBuilder();
        var outputGate = new object();
        var llmCalls = 0;
        string? customSummary = null;
        string? backgroundShellId = null;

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
        };

        var active = new ActiveRun(runId, linkedCts, initial);
        _active[runId] = active;
        RecordProgress(initial);

        long lastOutputNotifyTick = 0;

        void AppendOutput(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var safe = secrets.Redact(text);
            string snapshot;
            lock (outputGate)
            {
                outputBuilder.Append(safe);
                if (outputBuilder.Length > MaxOutputChars)
                    outputBuilder.Remove(0, outputBuilder.Length - MaxOutputChars);
                snapshot = outputBuilder.ToString();
            }
            var nowTick = Environment.TickCount64;
            var shouldNotify = nowTick - Volatile.Read(ref lastOutputNotifyTick) >= 150;
            if (shouldNotify)
            {
                Volatile.Write(ref lastOutputNotifyTick, nowTick);
                UpdateActive(active, p => p with { Output = snapshot, LlmCalls = Volatile.Read(ref llmCalls) });
            }
            else
            {
                active.Update(p => p with { Output = snapshot, LlmCalls = Volatile.Read(ref llmCalls) });
            }
        }

        void SetStep(string label)
            => UpdateActive(active, p => p with { StepLabel = secrets.Redact(label), LlmCalls = Volatile.Read(ref llmCalls) });

        async Task<string?> ReadSecretAsync(string secretName)
        {
            if (def.SecretRefs.Count > 0 && !def.SecretRefs.Contains(secretName, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Secret '{secretName}' is not declared in this action's secretRefs.");
            var store = _credentials();
            if (store is null) return null;
            var value = await store.GetAsync(secretName, linkedCts.Token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(value)) secrets.Register(value);
            return value;
        }

        async Task<ActionProcessResult> ExecuteProcessAsync(
            string executable,
            IReadOnlyList<string> args,
            string? workingDir,
            int? timeoutSeconds,
            IReadOnlyDictionary<string, string>? env,
            bool continueOnError)
        {
            var resolvedDir = string.IsNullOrWhiteSpace(workingDir)
                ? workingRoot
                : Path.IsPathRooted(workingDir) ? workingDir : Path.GetFullPath(Path.Combine(workingRoot, workingDir));

            if (request.DryRun)
            {
                var line = $"[dry-run] {CodingActionShell.QuoteCommandLine(executable, args)} (in {resolvedDir})\n";
                AppendOutput(line);
                return new ActionProcessResult(0, line, "");
            }

            // Expand any {{secret:name}} references in arguments or environment values.
            var expandedArgs = new string[args.Count];
            for (var i = 0; i < args.Count; i++)
                expandedArgs[i] = await ExpandSecretsAsync(args[i], ReadSecretAsync).ConfigureAwait(false);

            Dictionary<string, string>? expandedEnv = null;
            if (env is not null && env.Count > 0)
            {
                expandedEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (k, v) in env)
                    expandedEnv[k] = await ExpandSecretsAsync(v, ReadSecretAsync).ConfigureAwait(false);
            }

            AppendOutput($"> {secrets.Redact(CodingActionShell.QuoteCommandLine(executable, expandedArgs))}\n");

            var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds ?? def.TimeoutSeconds, 5, 3600));
            var result = await RunChildProcessAsync(executable, expandedArgs, resolvedDir, expandedEnv, timeout, AppendOutput, linkedCts.Token).ConfigureAwait(false);
            var safeResult = new ActionProcessResult(result.ExitCode, secrets.Redact(result.Stdout), secrets.Redact(result.Stderr));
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
            var startedBg = await starter.StartAsync(owner, label, commandLine, resolvedDir, replaceExisting, linkedCts.Token).ConfigureAwait(false);
            backgroundShellId = startedBg.ShellId;
            AppendOutput($"Started background process '{startedBg.Name}' ({startedBg.ShellId}) in {startedBg.WorkingDirectory}.\n");
            UpdateActive(active, p => p with { BackgroundShellId = backgroundShellId });
            return startedBg;
        }

        async Task<string> AskAiAsync(string prompt, string? input, int? maxTokens)
        {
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
                linkedCts.Token).ConfigureAwait(false);
            return secrets.Redact(text ?? "").Trim();
        }

        try
        {
            if (def.Kind == CodingActionKind.Commands)
            {
                await ExecuteCommandPipelineAsync(def, workingRoot, request.RepositoryRoot ?? workingRoot, boundArgs,
                    SetStep, ExecuteProcessAsync, StartBackgroundAsync, linkedCts.Token).ConfigureAwait(false);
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
                    linkedCts.Token,
                    ExecuteProcessAsync,
                    StartBackgroundAsync,
                    AskAiAsync,
                    ReadSecretAsync,
                    msg => AppendOutput(msg + "\n"),
                    SetStep,
                    summary => customSummary = secrets.Redact(summary));

                var timeout = TimeSpan.FromSeconds(Math.Clamp(def.TimeoutSeconds, 5, 3600));
                var scriptResult = await _scriptHost.ExecuteAsync(def.Script ?? "", context, timeout, linkedCts.Token).ConfigureAwait(false);
                if (!scriptResult.Ok)
                {
                    throw new InvalidOperationException(secrets.Redact(scriptResult.Error ?? "C# action failed."));
                }
                if (scriptResult.Value is string returnedText && !string.IsNullOrWhiteSpace(returnedText) && string.IsNullOrWhiteSpace(customSummary))
                {
                    customSummary = secrets.Redact(returnedText.Trim());
                }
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
        catch (Exception ex)
        {
            var safeError = secrets.Redact(ex.Message);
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
    }

    private static async Task ExecuteCommandPipelineAsync(
        CodingActionDefinition def,
        string workingRoot,
        string repoRoot,
        IReadOnlyDictionary<string, string> args,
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

        async Task<string> ExpandTemplateAsync(string raw)
        {
            if (string.IsNullOrEmpty(raw) || !raw.Contains('{')) return raw;
            var result = raw
                .Replace("{repo}", repoRoot, StringComparison.OrdinalIgnoreCase)
                .Replace("{workingRoot}", workingRoot, StringComparison.OrdinalIgnoreCase);

            if (result.Contains("{branch}", StringComparison.OrdinalIgnoreCase))
            {
                cachedBranch ??= await ProbeGitAsync(workingRoot, ["rev-parse", "--abbrev-ref", "HEAD"], ct).ConfigureAwait(false);
                result = result.Replace("{branch}", cachedBranch, StringComparison.OrdinalIgnoreCase);
            }
            if (result.Contains("{defaultBranch}", StringComparison.OrdinalIgnoreCase))
            {
                cachedDefaultBranch ??= await ProbeDefaultBranchAsync(workingRoot, ct).ConfigureAwait(false);
                result = result.Replace("{defaultBranch}", cachedDefaultBranch, StringComparison.OrdinalIgnoreCase);
            }
            foreach (var (key, value) in args)
            {
                result = result.Replace("{arg:" + key + "}", value, StringComparison.OrdinalIgnoreCase);
                result = result.Replace("{" + key + "}", value, StringComparison.OrdinalIgnoreCase);
            }
            return result;
        }

        for (var i = 0; i < steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var step = steps[i];
            var stepLabel = string.IsNullOrWhiteSpace(step.Name)
                ? $"Step {i + 1}/{steps.Count}: {step.Executable}"
                : $"Step {i + 1}/{steps.Count}: {step.Name}";
            setStep(stepLabel);

            var exe = await ExpandTemplateAsync(step.Executable).ConfigureAwait(false);
            var stepArgs = new List<string>(step.Arguments?.Count ?? 0);
            if (step.Arguments is not null)
            {
                foreach (var a in step.Arguments)
                    stepArgs.Add(await ExpandTemplateAsync(a).ConfigureAwait(false));
            }
            var stepDir = step.WorkingDirectory is null ? null : await ExpandTemplateAsync(step.WorkingDirectory).ConfigureAwait(false);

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
                        stepEnv[k] = await ExpandTemplateAsync(v).ConfigureAwait(false);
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

    private static async Task<ActionProcessResult> RunChildProcessAsync(
        string executable,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        TimeSpan timeout,
        Action<string> onOutput,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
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

            async Task PumpAsync(StreamReader reader, StringBuilder sink)
            {
                var buffer = new char[2048];
                while (true)
                {
                    var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
                    if (read <= 0) break;
                    var chunk = new string(buffer, 0, read);
                    sink.Append(chunk);
                    onOutput(chunk);
                }
            }

            var outTask = PumpAsync(proc.StandardOutput, stdout);
            var errTask = PumpAsync(proc.StandardError, stderr);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
                return new ActionProcessResult(proc.ExitCode, stdout.ToString(), stderr.ToString());
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                if (ct.IsCancellationRequested) throw;
                return new ActionProcessResult(-2, stdout.ToString(), $"Command '{executable}' timed out after {timeout.TotalSeconds:0}s.");
            }
        }
    }

    [GeneratedRegex(@"\{\{secret:([A-Za-z0-9_.\-:]+)\}\}", RegexOptions.Compiled)]
    private static partial Regex SecretTokenRegex();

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
        p.Elapsed, p.MissingParameters, p.ApprovalSha256);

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
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private sealed class ActionStepFailedException(string message, ActionProcessResult result) : InvalidOperationException(message)
    {
        public ActionProcessResult Result { get; } = result;
    }
}
