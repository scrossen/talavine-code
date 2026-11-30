using System.Text.Json.Serialization;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.Services;

namespace SwarmCore.LlmRouting.Providers;

/// <summary>
/// Closed, runtime-only image/account exchange. The existing process runner owns launch, containment,
/// timeout, pipe draining and child join. It never receives raw image or authentication frames as output.
/// </summary>
internal sealed class SubscriptionCliImageHostProtocol
{
    private readonly Func<CodexImageJobExchange, CancellationToken, Task> _exchange;
    private readonly Func<CancellationToken, Task> _requireCurrentAuthority;
    private int _launchState;
    private CodexImageAccountIdentity? _pendingAccount;
    private IReadOnlyList<CodexImageJobOutput>? _pendingOutputs;
    private bool _protocolFinished;
    private string? _pendingPlanType;
    internal SubscriptionCliProcessOperation Operation { get; }
    internal string? DeclaredModel { get; private init; }
    internal string? DeclaredWorkingDirectory { get; private init; }
    internal bool JoinAccepted { get; private set; }
    [JsonIgnore] internal CodexImageAccountIdentity? Account { get; private set; }
    [JsonIgnore] internal string? AccountPlanType { get; private set; }
    [JsonIgnore] internal IReadOnlyList<CodexImageJobOutput>? Outputs { get; private set; }

    private SubscriptionCliImageHostProtocol(SubscriptionCliProcessOperation operation,
        Func<CodexImageJobExchange, CancellationToken, Task> exchange,
        Func<CancellationToken, Task> requireCurrentAuthority)
    { Operation = operation; _exchange = exchange; _requireCurrentAuthority = requireCurrentAuthority; }

    internal static SubscriptionCliImageHostProtocol Inspect(Func<CancellationToken, Task> requireCurrentAuthority)
    {
        ArgumentNullException.ThrowIfNull(requireCurrentAuthority);
        SubscriptionCliImageHostProtocol? result = null;
        result = new(SubscriptionCliProcessOperation.AccountMetadata, async (exchange, ct) =>
        {
            result!._pendingAccount = await exchange.InspectAccountAsync(ct).ConfigureAwait(false);
            result._pendingPlanType = exchange.ObservedPlanType;
        }, requireCurrentAuthority);
        return result;
    }

    internal static SubscriptionCliImageHostProtocol Generate(CodexImageAccountIdentity account, string ownedDirectory,
        string model, string prompt, Func<CancellationToken, Task> requireCurrentAuthority,
        Func<string, CancellationToken, Task> prepareOutput,
        Func<string, string, CancellationToken, Task>? recordTurnDispatchIntent = null, string? requiredPlanType = null,
        bool requireEmptyMcpConfiguration = false)
    {
        ArgumentNullException.ThrowIfNull(account); ArgumentNullException.ThrowIfNull(requireCurrentAuthority);
        ArgumentNullException.ThrowIfNull(prepareOutput);
        SubscriptionCliImageHostProtocol? result = null;
        result = new(SubscriptionCliProcessOperation.ImageJob, async (exchange, ct) =>
            result!._pendingOutputs = await exchange.GenerateAsync(account, ownedDirectory, model, prompt,
                requireCurrentAuthority, prepareOutput, ct, recordTurnDispatchIntent, requiredPlanType, requireEmptyMcpConfiguration).ConfigureAwait(false), requireCurrentAuthority)
            { DeclaredModel = model, DeclaredWorkingDirectory = Path.GetFullPath(ownedDirectory) };
        return result;
    }

    internal static SubscriptionCliImageHostProtocol Enroll(string expectedScopeHash, string ownedDirectory,
        Func<CodexImageBrowserAuthorization, CancellationToken, Task> browserHandoff,
        Func<CancellationToken, Task> requireCurrentAuthority)
    {
        ArgumentNullException.ThrowIfNull(browserHandoff); ArgumentNullException.ThrowIfNull(requireCurrentAuthority);
        SubscriptionCliImageHostProtocol? result = null;
        result = new(SubscriptionCliProcessOperation.AccountEnrollment, async (exchange, ct) =>
        {
            result!._pendingAccount = await exchange.EnrollAsync(expectedScopeHash, browserHandoff, requireCurrentAuthority, ct).ConfigureAwait(false);
            result._pendingPlanType = exchange.ObservedPlanType;
        }, requireCurrentAuthority) { DeclaredWorkingDirectory = Path.GetFullPath(ownedDirectory) };
        return result;
    }

    internal async Task<SubscriptionCliBoundedTextCapture> RunAsync(StreamReader output, StreamWriter input, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _launchState, 2, 1) != 1)
            throw new UnauthorizedAccessException("This image/account exchange has no unused process admission.");
        var exchange = new CodexImageJobExchange(output, input);
        try
        {
            await _requireCurrentAuthority(ct).ConfigureAwait(false);
            await _exchange(exchange, ct).ConfigureAwait(false);
            input.Close();
            await exchange.DrainToEndAsync(ct).ConfigureAwait(false);
            await _requireCurrentAuthority(ct).ConfigureAwait(false);
            _protocolFinished = true;
            return new("The owned CLI protocol completed; no binary or authentication frames were retained.", false);
        }
        catch
        {
            Invalidate();
            throw;
        }
        finally { input.Close(); }
    }

    internal async Task AcceptJoinedProcessAsync(int exitCode, bool truncated, CancellationToken ct)
    {
        try
        {
            if (!_protocolFinished || exitCode != 0 || truncated) { Invalidate(); return; }
            await _requireCurrentAuthority(ct).ConfigureAwait(false);
            Account = _pendingAccount; AccountPlanType = _pendingPlanType; Outputs = _pendingOutputs; JoinAccepted = true;
            _pendingAccount = null; _pendingPlanType = null; _pendingOutputs = null;
        }
        catch { Invalidate(); throw; }
    }

    internal void Invalidate()
    {
        Account = null; AccountPlanType = null; Outputs = null; _pendingAccount = null; _pendingPlanType = null; _pendingOutputs = null;
        JoinAccepted = false; _protocolFinished = false;
    }

    internal void ClaimProcessLaunch()
    {
        if (Interlocked.CompareExchange(ref _launchState, 1, 0) != 0)
            throw new UnauthorizedAccessException("This image/account process admission was already consumed; inspect its original result.");
    }

    internal static void RequireRequest(SubscriptionCliProcessRequest request)
    {
        var ownedMode = request.Operation is SubscriptionCliProcessOperation.AccountMetadata or SubscriptionCliProcessOperation.ImageJob
            or SubscriptionCliProcessOperation.AccountEnrollment;
        if (request.ImageHostProtocol is not { } protocol)
        {
            if (ownedMode) throw new UnauthorizedAccessException("The image/account process requires its owning host protocol.");
            return;
        }
        if (!ownedMode || protocol.Operation != request.Operation || request.ProviderName != SubscriptionCliCatalog.CodexCliProvider
            || request.ValidateFinalLaunch is null || request.ChildEnvironmentSnapshot is null
            || request.StandardInput is not null || request.CatalogProtocol is not null || request.OutputPath is not null
            || request.Operation == SubscriptionCliProcessOperation.ImageJob && (string.IsNullOrWhiteSpace(protocol.DeclaredModel)
                || request.RequestedModel != protocol.DeclaredModel
                || !Path.GetFullPath(request.WorkingDirectory).Equals(protocol.DeclaredWorkingDirectory,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new UnauthorizedAccessException("The closed image/account protocol has no exact host-owned process admission.");
        if (request.Operation == SubscriptionCliProcessOperation.AccountEnrollment
            && (request.RequestedModel is not null || protocol.DeclaredWorkingDirectory is null
                || !Path.GetFullPath(request.WorkingDirectory).Equals(protocol.DeclaredWorkingDirectory,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new UnauthorizedAccessException("The browser sign-in has no exact owned directory or is trying to select a model.");
    }

    internal static string SafeStandardError(SubscriptionCliProcessRequest request, string stderr)
        => request.ImageHostProtocol is null ? stderr : stderr.Length == 0 ? "" : "Native CLI diagnostics were suppressed.";
}
