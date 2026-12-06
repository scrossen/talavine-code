using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Abstractions.Security;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Procedures;
using SwarmCore.Coding.Tools;

namespace SwarmCore.Coding.Actions;

/// <summary>
/// Executes <see cref="CodingActionKind.Crystal"/> actions natively through <see cref="CrystalRuntime"/>
/// and <see cref="CodingCrystalHost"/> with 7-point Pre-Flight verification, workspace confinement,
/// two-phase write-ahead <c>outcome_uncertain</c> barriers, 0 LLM tokens, and scrubbed <see cref="CrystalRepairPacket"/>
/// reporting on drift or failure.
/// </summary>
public sealed class CodingCrystalActionExecutor : ICodingActionCrystalExecutor
{
    public const string ActionCrystalAgentId = "coding-action-crystal";

    private readonly Func<IAgentProcedureStore?> _procedureStoreProvider;
    private readonly InMemoryCrystalProcedureStore _fallbackStore = new();
    private readonly CodingProcedureStepExecutor _shellExecutor;
    private readonly Func<string, CancellationToken, Task<CodingPermissionPolicy>>? _permissionPolicyResolver;
    private readonly Func<IReadOnlyList<string>> _protectedPathsProvider;
    private readonly Func<string, IReadOnlyList<CrystalToolDescriptor>>? _toolsProvider;
    private readonly Func<string, Func<CrystalToolInvocationRequest, CancellationToken, Task<CrystalToolExecutionResult>>>? _dispatcherFactory;

    public CodingCrystalActionExecutor(
        IAgentProcedureStore? procedureStore = null,
        CodingProcedureStepExecutor? shellExecutor = null,
        Func<string, CancellationToken, Task<CodingPermissionPolicy>>? permissionPolicyResolver = null,
        Func<IReadOnlyList<string>>? protectedPathsProvider = null,
        Func<string, IReadOnlyList<CrystalToolDescriptor>>? toolsProvider = null,
        Func<string, Func<CrystalToolInvocationRequest, CancellationToken, Task<CrystalToolExecutionResult>>>? dispatcherFactory = null)
        : this(
            () => procedureStore,
            shellExecutor,
            permissionPolicyResolver,
            protectedPathsProvider,
            toolsProvider,
            dispatcherFactory)
    {
    }

    public CodingCrystalActionExecutor(
        Func<IAgentProcedureStore?> procedureStoreProvider,
        CodingProcedureStepExecutor? shellExecutor = null,
        Func<string, CancellationToken, Task<CodingPermissionPolicy>>? permissionPolicyResolver = null,
        Func<IReadOnlyList<string>>? protectedPathsProvider = null,
        Func<string, IReadOnlyList<CrystalToolDescriptor>>? toolsProvider = null,
        Func<string, Func<CrystalToolInvocationRequest, CancellationToken, Task<CrystalToolExecutionResult>>>? dispatcherFactory = null)
    {
        _procedureStoreProvider = procedureStoreProvider ?? (() => null);
        _shellExecutor = shellExecutor ?? ExecuteShellStepAsync;
        _permissionPolicyResolver = permissionPolicyResolver;
        _protectedPathsProvider = protectedPathsProvider ?? (() => []);
        _toolsProvider = toolsProvider;
        _dispatcherFactory = dispatcherFactory;
    }

    public async Task<CodingActionCrystalRunResult> ExecuteAsync(
        CodingActionDefinition action,
        CodingActionRunRequest request,
        Action<string> onOutput,
        Action<string> onStep,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(action.CrystalJson))
        {
            return new CodingActionCrystalRunResult(
                Succeeded: false,
                Error: $"Crystal action '{action.Name}' is missing its crystal/0.1 definition.",
                FailureCode: "schema_invalid");
        }
        if (!CrystalCodec.TryParse(action.CrystalJson, out var doc, out var validation) || doc is null)
        {
            var err = $"Invalid crystal/0.1 definition ({validation.FirstFailureCode ?? "schema_invalid"}): {string.Join("; ", validation.Errors)}";
            return new CodingActionCrystalRunResult(
                Succeeded: false,
                Error: err,
                FailureCode: validation.FirstFailureCode ?? "schema_invalid");
        }

        var workingRoot = !string.IsNullOrWhiteSpace(request.WorkingRoot)
            ? request.WorkingRoot
            : request.RepositoryRoot;
        if (string.IsNullOrWhiteSpace(workingRoot) || !Directory.Exists(workingRoot))
        {
            return new CodingActionCrystalRunResult(
                Succeeded: false,
                Error: "Open a repository or working folder before running this Crystal action.",
                FailureCode: "invalid_workspace");
        }

        var normalizedWorkRoot = Path.GetFullPath(workingRoot);
        var scopeAnchor = !string.IsNullOrWhiteSpace(request.RepositoryRoot)
            ? request.RepositoryRoot
            : normalizedWorkRoot;
        var scopeId = $"{CodingCrystalService.ScopeIdFor(scopeAnchor)}:{action.Scope.ToString().ToLowerInvariant()}:{action.Id.ToLowerInvariant()}";

        var runtimeInputs = BuildTypedInputs(doc, request.Arguments);
        var protectedPaths = _protectedPathsProvider() ?? [];
        var permissionPolicy = _permissionPolicyResolver is not null
            ? await _permissionPolicyResolver(normalizedWorkRoot, ct).ConfigureAwait(false)
            : CodingPermissionPolicy.AutoNoRules;

        var tools = _toolsProvider is not null
            ? _toolsProvider(normalizedWorkRoot)
            : CodingCrystalHost.CreateBuiltInToolDescriptors();

        var innerDispatcher = _dispatcherFactory is not null
            ? _dispatcherFactory(normalizedWorkRoot)
            : CodingCrystalHost.CreateLocalDispatcher(normalizedWorkRoot, _shellExecutor, protectedPaths);

        var stepNumber = 0;
        var totalSteps = doc.Steps.Count;
        var streamedAnyOutput = false;

        async Task<CrystalToolExecutionResult> StreamingDispatcherAsync(CrystalToolInvocationRequest inv, CancellationToken stepCt)
        {
            var idx = Interlocked.Increment(ref stepNumber);
            onStep($"Step {idx}/{totalSteps}: {inv.StepId} ({inv.ToolId})");

            var res = await innerDispatcher(inv, stepCt).ConfigureAwait(false);
            var snippet = CrystalResultNormalizer.ScrubTailSnippet(res.RawText, maxChars: 2000);
            if (!string.IsNullOrWhiteSpace(snippet))
            {
                streamedAnyOutput = true;
                onOutput($"[{inv.StepId}] {snippet.TrimEnd()}\n");
            }
            else if (res.StructuredContent is not null)
            {
                var scrubbedNode = CrystalResultNormalizer.ScrubJsonNode(res.StructuredContent);
                if (scrubbedNode is not null)
                {
                    streamedAnyOutput = true;
                    onOutput($"[{inv.StepId}] {scrubbedNode.ToJsonString()}\n");
                }
            }
            return res;
        }

        var host = new CodingCrystalHost(
            normalizedWorkRoot,
            tools,
            StreamingDispatcherAsync,
            permissionPolicy: permissionPolicy,
            userInitiatedConfirmation: request.IsUserInitiated,
            protectedPaths: protectedPaths,
            getGitBranchAsync: branchCt => ProbeGitBranchAsync(normalizedWorkRoot, branchCt));

        if (request.DryRun)
        {
            return await RunDryRunPreFlightAsync(doc, runtimeInputs, host, onOutput, onStep, ct).ConfigureAwait(false);
        }

        var store = _procedureStoreProvider() ?? _fallbackStore;
        var runtime = new CrystalRuntime(store, ActionCrystalAgentId);
        var key = runtime.KeyFor(scopeId, doc.Slug);
        var history = await store.GetAsync(key, ct).ConfigureAwait(false);

        var shouldReplay = HasMatchingActiveRevision(history, doc) || HasUnresolvedBarrier(history);

        var run = shouldReplay
            ? await runtime.ReplayAsync(scopeId, doc.Slug, runtimeInputs, host, ct, confirmed: request.Confirmed).ConfigureAwait(false)
            : await runtime.LearnAndVerifyAsync(scopeId, doc, runtimeInputs, host, ct, confirmed: request.Confirmed).ConfigureAwait(false);

        if (run.Succeeded)
        {
            if (run.Evidence is { Evidence.Count: > 0 } evidence && !streamedAnyOutput)
            {
                foreach (var item in evidence.Evidence)
                {
                    onOutput($"[{item.StepId}] {item.Result?.ToJsonString() ?? "{}"}\n");
                }
            }

            var summary = run.Completion?.Summary
                ?? (run.Evidence is not null
                    ? $"{doc.Name} prepared evidence ({run.Evidence.Evidence.Count} step(s)) at 0 LLM tokens."
                    : $"{doc.Name} completed ({doc.Steps.Count} step(s)) at 0 LLM tokens.");

            return new CodingActionCrystalRunResult(
                Succeeded: true,
                Summary: summary);
        }

        if (!streamedAnyOutput && run.Outcomes is { Count: > 0 })
        {
            foreach (var outcome in run.Outcomes)
            {
                var status = outcome.Passed ? "PASS" : (outcome.OutcomeUncertain ? "UNCERTAIN" : "FAIL");
                var detail = string.IsNullOrWhiteSpace(outcome.FailureMessage) ? string.Empty : $": {outcome.FailureMessage}";
                onOutput($"[{outcome.StepId}] {status}{detail}\n");
                if (!string.IsNullOrWhiteSpace(outcome.ScrubbedTailSnippet))
                    onOutput(outcome.ScrubbedTailSnippet.TrimEnd() + "\n");
            }
        }

        var safeError = CrystalResultNormalizer.ScrubMessage(run.FailureMessage)
            ?? $"Crystal '{doc.Name}' failed ({run.FailureCode ?? "failed"}).";

        return new CodingActionCrystalRunResult(
            Succeeded: false,
            Error: safeError,
            FailureCode: run.FailureCode,
            RepairPacket: run.RepairPacket);
    }

    private static async Task<CodingActionCrystalRunResult> RunDryRunPreFlightAsync(
        CrystalDocument doc,
        JsonObject? runtimeInputs,
        CodingCrystalHost host,
        Action<string> onOutput,
        Action<string> onStep,
        CancellationToken ct)
    {
        onStep("Dry-run: validating inputs and Pre-Flight checks…");

        var preFlight = await CrystalRuntime.DryRunPreFlightAsync(doc, runtimeInputs, host, ct, confirmed: true).ConfigureAwait(false);
        if (!preFlight.Succeeded)
        {
            return new CodingActionCrystalRunResult(
                Succeeded: false,
                Error: CrystalResultNormalizer.ScrubMessage(preFlight.FailureMessage) ?? $"Crystal Pre-Flight failed ({preFlight.FailureCode ?? "failed"}).",
                FailureCode: preFlight.FailureCode,
                RepairPacket: preFlight.RepairPacket);
        }

        onOutput($"[dry-run] Crystal '{doc.Slug}' ({CrystalDocument.CurrentSpecVersion}) Pre-Flight OK — {doc.Steps.Count} step(s):\n");
        for (var i = 0; i < doc.Steps.Count; i++)
        {
            var s = doc.Steps[i];
            onOutput($"  {i + 1}. {s.Id}: {s.ToolId} ({CrystalWireNames.ToWire(s.SideEffect)})\n");
        }

        return new CodingActionCrystalRunResult(
            Succeeded: true,
            Summary: preFlight.Completion?.Summary ?? $"Dry run Pre-Flight passed for {doc.Name} ({doc.Steps.Count} step(s), 0 dispatches).");
    }

    private static bool HasMatchingActiveRevision(AgentProcedureHistory? history, CrystalDocument doc)
    {
        if (history?.ActiveRevisionId is not { } activeId) return false;
        var active = history.Revisions.SingleOrDefault(r => r.Id == activeId);
        if (active is not { State: AgentProcedureRevisionState.Active, Verification: not null }
            || string.IsNullOrWhiteSpace(active.CrystalDefinitionJson))
        {
            return false;
        }

        try
        {
            var storedSha = CrystalJcsCanonicalizer.Sha256HexLower(JsonNode.Parse(active.CrystalDefinitionJson));
            var currentSha = CrystalJcsCanonicalizer.Sha256HexLower(CrystalCodec.ToJsonObject(doc));
            return string.Equals(storedSha, currentSha, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
        {
            return false;
        }
    }

    private static bool HasUnresolvedBarrier(AgentProcedureHistory? history)
        => history is { ActiveRevisionId: null }
           && history.Revisions.LastOrDefault() is
           {
               State: AgentProcedureRevisionState.Rejected,
               FailureCode: "outcome_uncertain" or "effect_checkpoint_required",
           };

    internal static JsonObject? BuildTypedInputs(
        CrystalDocument doc,
        IReadOnlyDictionary<string, string>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
            return null;

        var obj = new JsonObject();
        foreach (var (k, v) in arguments)
        {
            if (doc.Parameters is not null && doc.Parameters.TryGetValue(k, out var spec))
            {
                // Omit empty/whitespace optional parameter values so Crystal default/optional handling applies cleanly.
                if (string.IsNullOrWhiteSpace(v) && !spec.IsRequired)
                    continue;

                if (spec.Type == CrystalParamType.Integer
                    && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv))
                {
                    obj[k] = iv;
                    continue;
                }
                if (spec.Type == CrystalParamType.Boolean && bool.TryParse(v, out var bv))
                {
                    obj[k] = bv;
                    continue;
                }
            }
            else if (string.IsNullOrWhiteSpace(v))
            {
                continue;
            }
            obj[k] = v;
        }
        return obj.Count > 0 ? obj : null;
    }

    private static async Task<string?> ProbeGitBranchAsync(string workingRoot, CancellationToken ct)
    {
        var (exit, stdout, _) = await GitProcess.RunAsync(workingRoot, ["rev-parse", "--abbrev-ref", "HEAD"], TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        return exit == 0 && !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : null;
    }

    /// <summary>
    /// Self-contained fallback shell step executor inside <c>SwarmCore.Coding</c> when a host
    /// does not supply a custom <see cref="CodingProcedureStepExecutor"/>.
    /// </summary>
    private static async Task<CodingProcedureStepOutcome> ExecuteShellStepAsync(
        CodingProcedureStepSpec step,
        string workingDirectory,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var (exe, args) = CodingActionShell.ResolvePlatformShell(step.Command);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";

        IChildProcess proc;
        try
        {
            proc = ChildProcessLauncher.Start(psi) ?? throw new InvalidOperationException($"Could not start '{exe}'.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            sw.Stop();
            return new CodingProcedureStepOutcome(step.Command, step.WorkingDirectory, -1, false, ex.Message, sw.Elapsed, false, ex.Message);
        }

        using (proc)
        {
            try { proc.StandardInput.Close(); } catch { }
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(step.TimeoutSeconds, 5, 600)));

            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                var stdout = await outTask.ConfigureAwait(false);
                var stderr = await errTask.ConfigureAwait(false);
                sw.Stop();

                var combined = CodingCrystalResultAdapter.CombineStdoutStderr(stdout, stderr);
                var scrubbed = CrystalResultNormalizer.ScrubOutputTail(combined);
                var passed = proc.ExitCode == step.ExpectedExitCode;
                return new CodingProcedureStepOutcome(
                    step.Command,
                    step.WorkingDirectory,
                    proc.ExitCode,
                    TimedOut: false,
                    OutputSnippet: scrubbed,
                    Elapsed: sw.Elapsed,
                    Passed: passed,
                    FailureMessage: passed ? null : $"Exited with code {proc.ExitCode}.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                sw.Stop();
                return new CodingProcedureStepOutcome(
                    step.Command,
                    step.WorkingDirectory,
                    -2,
                    TimedOut: true,
                    OutputSnippet: $"Timed out after {step.TimeoutSeconds}s.",
                    Elapsed: sw.Elapsed,
                    Passed: false,
                    FailureMessage: $"Timed out after {step.TimeoutSeconds}s.");
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw;
            }
        }
    }

    private sealed class InMemoryCrystalProcedureStore : IAgentProcedureStore
    {
        private readonly ConcurrentDictionary<AgentProcedureKey, AgentProcedureHistory> _items = new();
        private readonly object _gate = new();

        public Task<AgentProcedureHistory?> GetAsync(AgentProcedureKey key, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(_items.TryGetValue(key, out var h) ? h : null);
        }

        public Task<bool> CompareExchangeAsync(AgentProcedureKey key, long expectedVersion, AgentProcedureHistory replacement, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                var currentVersion = _items.TryGetValue(key, out var existing) ? existing.Version : 0;
                if (currentVersion != expectedVersion) return Task.FromResult(false);
                _items[key] = replacement;
                return Task.FromResult(true);
            }
        }

        public Task<IReadOnlyList<AgentProcedureHistory>> ListAsync(string profileId, string agentId, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<AgentProcedureHistory> list = _items.Values
                .Where(h => string.Equals(h.Key.ProfileId, profileId, StringComparison.Ordinal)
                         && string.Equals(h.Key.AgentId, agentId, StringComparison.Ordinal))
                .ToArray();
            return Task.FromResult(list);
        }
    }
}
