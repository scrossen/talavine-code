using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Tools;
using SwarmCore.Missions;
using SwarmCore.Scripting;
using SwarmCore.Services.Abstractions;

namespace SwarmCore.Coding.Actions;

/// <summary>Result of a deterministic process call made from a C# action script.</summary>
public sealed record ActionProcessResult(int ExitCode, string Stdout, string Stderr)
{
    public bool Succeeded => ExitCode == 0;
    public string Combined => string.IsNullOrWhiteSpace(Stderr) ? Stdout : string.IsNullOrWhiteSpace(Stdout) ? Stderr : Stdout.TrimEnd() + "\n" + Stderr;
}

/// <summary>Globals exposed to C# (.csx) Action scripts. Scripts access everything via <c>ctx</c>.</summary>
public sealed class CodingActionScriptGlobals
{
    public required CodingActionContext ctx { get; init; }
}

/// <summary>
/// Ergonomic, token-free host API passed as <c>ctx</c> to C# Actions.
/// Process calls stream output live, vault secrets are auto-redacted, and <see cref="AskAiAsync"/>
/// is strictly opt-in (0 tokens unless the script explicitly calls it).
/// </summary>
public sealed class CodingActionContext
{
    private readonly Func<string, IReadOnlyList<string>, string?, int?, IReadOnlyDictionary<string, string>?, bool, Task<ActionProcessResult>> _runProcess;
    private readonly Func<string, IReadOnlyList<string>, string?, string?, bool, Task<CodingActionBackgroundStartResult>> _runBackground;
    private readonly Func<string, string?, int?, Task<string>> _askAi;
    private readonly Func<string, Task<string?>> _readSecret;
    private readonly Func<CodingActionAgentRequest, CancellationToken, Task<CodingActionAgentResult>>? _runAgent;
    private readonly Action<string> _log;
    private readonly Action<string> _progress;
    private readonly Action<string> _setSummary;

    internal CodingActionContext(
        string? repoRoot,
        string workingRoot,
        string? sessionId,
        IReadOnlyDictionary<string, string> args,
        bool dryRun,
        CancellationToken cancellationToken,
        Func<string, IReadOnlyList<string>, string?, int?, IReadOnlyDictionary<string, string>?, bool, Task<ActionProcessResult>> runProcess,
        Func<string, IReadOnlyList<string>, string?, string?, bool, Task<CodingActionBackgroundStartResult>> runBackground,
        Func<string, string?, int?, Task<string>> askAi,
        Func<string, Task<string?>> readSecret,
        Action<string> log,
        Action<string> progress,
        Action<string> setSummary,
        Func<CodingActionAgentRequest, CancellationToken, Task<CodingActionAgentResult>>? runAgent = null)
    {
        RepoRoot = repoRoot ?? workingRoot;
        WorkingRoot = workingRoot;
        SessionId = sessionId;
        Args = args;
        DryRun = dryRun;
        CancellationToken = cancellationToken;
        _runProcess = runProcess;
        _runBackground = runBackground;
        _askAi = askAi;
        _readSecret = readSecret;
        _runAgent = runAgent;
        _log = log;
        _progress = progress;
        _setSummary = setSummary;
        Git = new CodingActionGitHelper(this);
    }

    public string RepoRoot { get; }
    public string WorkingRoot { get; }
    public string? SessionId { get; }
    public IReadOnlyDictionary<string, string> Args { get; }
    public bool DryRun { get; }
    public CancellationToken CancellationToken { get; }
    public CodingActionGitHelper Git { get; }

    public string Arg(string name, string? defaultValue = null)
        => Args.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) ? value : defaultValue ?? "";

    public void Log(string message) => _log(message);
    public void Progress(string stepLabel) => _progress(stepLabel);
    public void SetSummary(string summary) => _setSummary(summary);

    /// <summary>Runs an executable directly (no shell interpolation) and throws on non-zero exit unless <paramref name="continueOnError"/> is true.</summary>
    public Task<ActionProcessResult> RunAsync(string executable, params string[] args)
        => _runProcess(executable, args, null, null, null, false);

    public Task<ActionProcessResult> RunAsync(
        string executable,
        IReadOnlyList<string> args,
        string? workingDir = null,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, string>? env = null,
        bool continueOnError = false)
        => _runProcess(executable, args, workingDir, timeoutSeconds, env, continueOnError);

    /// <summary>Runs a command through the platform shell (<c>pwsh</c>/<c>cmd</c> on Windows, <c>bash</c>/<c>sh</c> on Unix).</summary>
    public Task<ActionProcessResult> ShellAsync(string command, string? workingDir = null, int? timeoutSeconds = null, bool continueOnError = false)
    {
        var (exe, args) = CodingActionShell.ResolvePlatformShell(command);
        return _runProcess(exe, args, workingDir, timeoutSeconds, null, continueOnError);
    }

    /// <summary>Starts (or replaces) a managed background process so long-lived dev servers/apps stay alive with a Stop control.</summary>
    public Task<CodingActionBackgroundStartResult> RunBackgroundAsync(
        string executable,
        IReadOnlyList<string>? args = null,
        string? name = null,
        string? workingDir = null,
        bool replaceExisting = true)
        => _runBackground(executable, args ?? [], name, workingDir, replaceExisting);

    /// <summary>
    /// Optional bounded micro-LLM call routed through the session's selected model (or default model, or the action's
    /// explicit model override). Never called unless the script invokes it; keep prompts small and focused.
    /// </summary>
    public Task<string> AskAiAsync(string prompt, string? input = null, int? maxTokens = null)
        => _askAi(prompt, input, maxTokens);

    /// <summary>Reads a declared vault secret by name and registers its value for automatic redaction from all output.</summary>
    public Task<string?> SecretAsync(string secretName) => _readSecret(secretName);

    /// <summary>
    /// Spawns a fresh, narrow coding sub-agent through the host's <see cref="ICodingActionAgentCallback"/>
    /// and waits for it to settle. Inherits session authority and budget limits.
    /// </summary>
    public Task<CodingActionAgentResult> RunAgentAsync(
        string task,
        string? agentRole = null,
        string? lane = null,
        string? model = null,
        bool worktree = false,
        int timeoutSeconds = 300,
        string? title = null)
    {
        if (string.IsNullOrWhiteSpace(task))
            throw new ArgumentException("Agent task description is required.", nameof(task));
        if (DryRun)
        {
            var preview = task.Length <= 80 ? task : task[..80] + "...";
            Log($"[dry-run agent] role={agentRole ?? "default"} worktree={worktree}: {preview}");
            return Task.FromResult(new CodingActionAgentResult(
                true, "dry-run", "idle", "[dry-run agent output]", null, null, null, 0, 0));
        }
        if (_runAgent is null)
            throw new InvalidOperationException("Sub-agent execution is not available in this host.");

        var request = new CodingActionAgentRequest(
            task,
            Title: title,
            AgentRole: agentRole,
            Lane: lane,
            Model: model,
            Isolation: worktree ? "worktree" : null,
            TimeoutSeconds: timeoutSeconds,
            SessionId: SessionId,
            WorkingRoot: WorkingRoot);
        return _runAgent(request, CancellationToken);
    }

    /// <summary>Runs a named stage block with start/completion logging and elapsed duration tracking.</summary>
    public async Task<T> StageAsync<T>(string name, Func<Task<T>> work)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Stage name is required.", nameof(name));
        ArgumentNullException.ThrowIfNull(work);
        CancellationToken.ThrowIfCancellationRequested();

        Progress($"Stage: {name}");
        Log($"[stage:{name}] starting");
        var sw = Stopwatch.StartNew();
        var result = await work().ConfigureAwait(false);
        sw.Stop();
        Log($"[stage:{name}] finished in {sw.ElapsedMilliseconds}ms");
        return result;
    }

    /// <summary>
    /// Executes ordered stages sequentially with bounded backtracking when a downstream verification
    /// or review stage returns <see cref="ActionStageDecision.BacktrackTo"/>.
    /// </summary>
    public async Task<ActionPipelineResult> RunStagesAsync(IReadOnlyList<ActionPipelineStage> stages, int maxBacktracks = 3)
    {
        ArgumentNullException.ThrowIfNull(stages);
        if (stages.Count == 0)
            throw new ArgumentException("At least one pipeline stage is required.", nameof(stages));

        var backtrackCap = Math.Clamp(maxBacktracks, 0, 10);
        var indexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < stages.Count; i++)
        {
            var stageName = stages[i].Name;
            if (string.IsNullOrWhiteSpace(stageName))
                throw new ArgumentException($"Stage at index {i} must have a non-empty name.", nameof(stages));
            if (!indexByName.TryAdd(stageName.Trim(), i))
                throw new ArgumentException($"Duplicate pipeline stage name '{stageName}'.", nameof(stages));
        }

        var artifacts = new Dictionary<string, object?>(StringComparer.Ordinal);
        var history = new List<ActionStageExecutionRecord>();
        var attempts = new Dictionary<int, int>();
        string? pendingFeedback = null;
        var backtracksUsed = 0;
        var index = 0;

        while (index < stages.Count)
        {
            CancellationToken.ThrowIfCancellationRequested();
            var stage = stages[index];
            var attempt = attempts.GetValueOrDefault(index) + 1;
            attempts[index] = attempt;

            Progress($"Stage {index + 1}/{stages.Count}: {stage.Name} (attempt {attempt})");
            Log($"[pipeline] stage '{stage.Name}' attempt {attempt}" + (pendingFeedback is null ? "" : $" (feedback: {pendingFeedback})"));

            var stageCtx = new ActionStageContext(stage.Name, attempt, pendingFeedback, artifacts);
            pendingFeedback = null;

            var sw = Stopwatch.StartNew();
            var decision = await stage.ExecuteAsync(stageCtx).ConfigureAwait(false);
            sw.Stop();

            history.Add(new ActionStageExecutionRecord(
                stage.Name,
                attempt,
                decision.Outcome,
                decision.TargetStage,
                decision.Reason,
                sw.Elapsed));

            switch (decision.Outcome)
            {
                case ActionStageOutcome.Continue:
                    index++;
                    break;

                case ActionStageOutcome.Fail:
                    var failReason = string.IsNullOrWhiteSpace(decision.Reason)
                        ? $"Stage '{stage.Name}' failed."
                        : decision.Reason;
                    return new ActionPipelineResult(false, backtracksUsed, failReason, history, artifacts);

                case ActionStageOutcome.Backtrack:
                    var targetName = decision.TargetStage?.Trim();
                    if (string.IsNullOrWhiteSpace(targetName) || !indexByName.TryGetValue(targetName, out var targetIndex))
                        return new ActionPipelineResult(false, backtracksUsed, $"Invalid backtrack target stage '{decision.TargetStage}'.", history, artifacts);
                    if (targetIndex > index)
                        return new ActionPipelineResult(false, backtracksUsed, $"Stage '{stage.Name}' cannot backtrack forward to '{targetName}'.", history, artifacts);
                    if (backtracksUsed >= backtrackCap)
                        return new ActionPipelineResult(false, backtracksUsed, $"Exceeded max backtracks ({backtrackCap}) at stage '{stage.Name}'.", history, artifacts);

                    backtracksUsed++;
                    pendingFeedback = decision.Reason;
                    Log($"[pipeline] backtracking from '{stage.Name}' to '{stages[targetIndex].Name}' ({backtracksUsed}/{backtrackCap})");
                    index = targetIndex;
                    break;
            }
        }

        return new ActionPipelineResult(true, backtracksUsed, null, history, artifacts);
    }

    public string ResolvePath(string relativeOrAbsolutePath)
    {
        if (string.IsNullOrWhiteSpace(relativeOrAbsolutePath))
            throw new ArgumentException("Path cannot be empty.", nameof(relativeOrAbsolutePath));

        var candidate = Path.IsPathRooted(relativeOrAbsolutePath)
            ? Path.GetFullPath(relativeOrAbsolutePath)
            : Path.GetFullPath(Path.Combine(WorkingRoot, relativeOrAbsolutePath));

        var canonicalTarget = Path.TrimEndingDirectorySeparator(
            SandboxPathResolver.CanonicalPath(SandboxPathResolver.ResolvePhysicalPath(candidate)));

        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        bool IsInside(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return false;
            var canonicalRoot = Path.TrimEndingDirectorySeparator(
                SandboxPathResolver.CanonicalPath(SandboxPathResolver.ResolvePhysicalPath(Path.GetFullPath(root))));
            var prefix = canonicalRoot + Path.DirectorySeparatorChar;
            return string.Equals(canonicalTarget, canonicalRoot, comparison)
                || canonicalTarget.StartsWith(prefix, comparison);
        }

        if (!IsInside(WorkingRoot) && !IsInside(RepoRoot))
        {
            throw new UnauthorizedAccessException(
                $"Path '{relativeOrAbsolutePath}' escapes the action working and repository roots.");
        }

        return canonicalTarget;
    }

    public bool FileExists(string path) => File.Exists(ResolvePath(path));
    public string ReadFile(string path) => File.ReadAllText(ResolvePath(path));
    public void WriteFile(string path, string content)
    {
        var full = ResolvePath(path);
        if (DryRun)
        {
            Log($"[dry-run] Would write {path} ({content?.Length ?? 0} chars)");
            return;
        }
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(full, content);
    }
}

/// <summary>Deterministic Git helpers built over <see cref="CodingActionContext"/>.</summary>
public sealed class CodingActionGitHelper(CodingActionContext ctx)
{
    public Task<ActionProcessResult> RunAsync(params string[] args)
        => ctx.RunAsync("git", args);

    public Task<ActionProcessResult> TryRunAsync(params string[] args)
        => ctx.RunAsync("git", args, continueOnError: true);

    public async Task<string> CurrentBranchAsync()
    {
        var res = await TryRunAsync("rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false);
        return res.Succeeded ? res.Stdout.Trim() : "";
    }

    public async Task<string> DefaultBranchAsync()
    {
        var sym = await TryRunAsync("symbolic-ref", "--short", "refs/remotes/origin/HEAD").ConfigureAwait(false);
        if (sym.Succeeded)
        {
            var raw = sym.Stdout.Trim();
            var slash = raw.IndexOf('/');
            return slash >= 0 && slash < raw.Length - 1 ? raw[(slash + 1)..] : raw;
        }
        foreach (var candidate in new[] { "main", "master" })
        {
            var check = await TryRunAsync("show-ref", "--verify", "--quiet", "refs/heads/" + candidate).ConfigureAwait(false);
            if (check.Succeeded) return candidate;
        }
        return "main";
    }

    public async Task<string> StatusShortAsync()
    {
        var res = await TryRunAsync("status", "--short").ConfigureAwait(false);
        return res.Succeeded ? res.Stdout.TrimEnd('\r', '\n') : "";
    }

    public async Task<bool> HasChangesAsync()
        => !string.IsNullOrWhiteSpace(await StatusShortAsync().ConfigureAwait(false));

    public async Task<IReadOnlyList<string>> ChangedFilesAsync()
    {
        var status = await StatusShortAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(status)) return [];
        return status.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Length > 3 ? line[3..].Trim() : line.Trim())
            .Where(path => path.Length > 0)
            .ToArray();
    }

    public async Task<string> DiffAsync(bool staged = false, int maxChars = 16000)
    {
        var res = staged
            ? await TryRunAsync("diff", "--cached").ConfigureAwait(false)
            : await TryRunAsync("diff").ConfigureAwait(false);
        var text = res.Stdout ?? "";
        return text.Length <= maxChars ? text : text[..maxChars] + "\n... (diff truncated)";
    }

    public Task<ActionProcessResult> StageAllAsync() => RunAsync("add", "-A");

    public Task<ActionProcessResult> CommitAsync(string message)
        => RunAsync("commit", "-m", message);

    public Task<ActionProcessResult> MergeAsync(string branch)
        => RunAsync("merge", branch);

    public Task<ActionProcessResult> PushAsync(string? remote = null, string? branch = null)
    {
        var args = new List<string> { "push" };
        if (!string.IsNullOrWhiteSpace(remote)) args.Add(remote);
        if (!string.IsNullOrWhiteSpace(branch)) args.Add(branch);
        return RunAsync(args.ToArray());
    }
}

internal static class CodingActionShell
{
    public static (string Executable, string[] Arguments) ResolvePlatformShell(string command)
    {
        if (OperatingSystem.IsWindows())
        {
            return ("pwsh", ["-NoLogo", "-NoProfile", "-Command", command]);
        }
        var bash = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
        return (bash, ["-lc", command]);
    }

    public static string QuoteCommandLine(string executable, IReadOnlyList<string> args)
    {
        var parts = new List<string>(args.Count + 1) { QuoteArg(executable) };
        foreach (var arg in args) parts.Add(QuoteArg(arg));
        return string.Join(' ', parts);
    }

    private static string QuoteArg(string arg)
    {
        if (arg.Contains('\0'))
            throw new ArgumentException("Command argument cannot contain NUL characters.", nameof(arg));
        if (arg.Length == 0) return "\"\"";

        if (!OperatingSystem.IsWindows())
        {
            if (arg.All(static c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':' or '=' or '+' or '@'))
                return arg;
            return "'" + arg.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        }

        if (arg.All(static c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or '\\' or ':' or '=' or '+' or '@'))
            return arg;

        // Windows CommandLineToArgvW-compatible double quoting.
        var sb = new StringBuilder(arg.Length + 4);
        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in arg)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(ch);
            }
        }
        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }
}

/// <summary>
/// Compiles, safety-checks, caches, and executes C# (.csx) Action scripts via <see cref="RoslynScriptHost"/>.
/// </summary>
public sealed class CodingActionScriptHost
{
    private static readonly string[] BlockedSymbols =
    [
        .. CSharpDangerousApis.BlockedSymbolPrefixes,
        .. CSharpDangerousApis.WriteAndNetworkSymbolPrefixes,
        .. CSharpDangerousApis.ReflectionInvocationSymbolPrefixes,
        "System.Environment.Exit",
        "System.Environment.FailFast",
        "SwarmCore.Coding.Tools.GitProcess",
        "SwarmCore.Abstractions.Processes.ChildProcessLauncher",
    ];

    private static readonly SemanticSafetyOptions SafetyOptions = new()
    {
        BlockDynamicBinding = true,
    };

    private static readonly Assembly[] ScriptReferences =
    [
        typeof(object).Assembly,
        typeof(Enumerable).Assembly,
        typeof(Console).Assembly,
        typeof(Task).Assembly,
        typeof(Path).Assembly,
        typeof(Regex).Assembly,
        typeof(JsonSerializer).Assembly,
        typeof(CodingActionScriptGlobals).Assembly,
        Assembly.Load("System.Runtime"),
        Assembly.Load("System.Collections"),
    ];

    private static readonly string[] ScriptImports =
    [
        "System",
        "System.Collections.Generic",
        "System.IO",
        "System.Linq",
        "System.Text",
        "System.Text.Json",
        "System.Text.RegularExpressions",
        "System.Threading",
        "System.Threading.Tasks",
        "SwarmCore.Coding.Actions",
    ];

    private readonly RoslynScriptHost _host = new(typeof(CodingActionScriptGlobals), ScriptReferences, ScriptImports);

    /// <summary>Validates syntax, types, and safety rules against the real typed script compilation before saving or running.</summary>
    public (bool Ok, string? Error) Validate(string? script)
    {
        if (string.IsNullOrWhiteSpace(script))
            return (false, "C# action script cannot be empty.");

        var (compilation, compileErrors) = _host.CompileForAnalysis(script);
        if (compilation is null) return (false, "C# compilation error:\n" + compileErrors);

        var safety = CSharpSemanticSafety.Analyze(compilation, BlockedSymbols, [], SafetyOptions);
        if (safety.BlockedSymbols.Count > 0)
        {
            return (false, "Blocked C# APIs in action script: " + string.Join(", ", safety.BlockedSymbols.Distinct(StringComparer.Ordinal)));
        }

        return (true, null);
    }

    public async Task<RoslynScriptResult> ExecuteAsync(string script, CodingActionContext context, TimeSpan timeout, CancellationToken ct)
    {
        var (ok, validationError) = Validate(script);
        if (!ok) return new RoslynScriptResult(false, null, validationError);

        var globals = new CodingActionScriptGlobals { ctx = context };
        var cancellable = CSharpLoopCancellation.Inject(script, "ctx.CancellationToken.ThrowIfCancellationRequested();");
        return await _host.RunAsync(cancellable, globals, timeout, ct).ConfigureAwait(false);
    }
}
