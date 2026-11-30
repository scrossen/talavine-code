using System.Text.Json;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.Providers;

namespace SwarmCore.LlmRouting.Services;

/// <summary>Host-owned new-home sign-in only. No canonical auth/config is read, copied, selected or replaced.</summary>
public sealed class CodexImageControlledEnrollment(ISubscriptionCliProcessRunner runner)
{
    private readonly string _executableHash = CodexImageJobLaunchPolicy.QualifiedExecutableSha256;
    private readonly Action _machinePolicy = CodexImageAccountProbe.ProbeFiles.RequireMachinePolicy;
    internal CodexImageControlledEnrollment(ISubscriptionCliProcessRunner runner, string fixtureHash, Action fixtureMachinePolicy)
        : this(runner) { _executableHash = fixtureHash; _machinePolicy = fixtureMachinePolicy; }

    public async Task<CodexImageAccountFacts> EnrollAsync(string executable, string controlledHome, string canonicalHome, string ownedDirectory,
        string expectedCanonicalScopeHash, Func<CodexImageBrowserAuthorization, CancellationToken, Task> browserHandoff,
        Func<CancellationToken, Task> requireCurrentAuthority, Action requireLocalAuthority, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(browserHandoff); ArgumentNullException.ThrowIfNull(requireCurrentAuthority);
        ArgumentNullException.ThrowIfNull(requireLocalAuthority);
        if (!Path.IsPathFullyQualified(controlledHome) || !Path.IsPathFullyQualified(canonicalHome)
            || Path.GetFullPath(controlledHome).Equals(Path.GetFullPath(canonicalHome), StringComparison.OrdinalIgnoreCase)
            || expectedCanonicalScopeHash is not { Length: 64 } || !expectedCanonicalScopeHash.All(Uri.IsHexDigit))
            throw new UnauthorizedAccessException("Sign-in needs a distinct controlled home and an exact canonical account scope.");
        ct.ThrowIfCancellationRequested(); requireLocalAuthority(); await requireCurrentAuthority(ct).ConfigureAwait(false);
        using var files = await Task.Run(() => CodexImageAccountProbe.ProbeFiles.Acquire(executable, controlledHome, ownedDirectory,
            _executableHash, _machinePolicy), ct).ConfigureAwait(false);
        files.RequireControlledConfiguration();
        await requireCurrentAuthority(ct).ConfigureAwait(false); files.RequireCurrent(); requireLocalAuthority(); ct.ThrowIfCancellationRequested();
        if (File.Exists(Path.Combine(controlledHome, "auth.json")))
            throw new UnauthorizedAccessException("This new-home sign-in already has opaque authentication. Check its existing account instead of starting another login.");
        // Non-overwriting intent plus the held file/directory prevents a second signup or a delete/recreate race.
        using var intent = new FileStream(Path.Combine(controlledHome, "enrollment.started.json"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        await JsonSerializer.SerializeAsync(intent, new { schema = 1, expectedCanonicalScopeHash,
            cliSha256 = _executableHash, configurationSha256 = CodexImageJobLaunchPolicy.ConfigurationSha256,
            startedAtUtc = DateTimeOffset.UtcNow }, cancellationToken: ct).ConfigureAwait(false);
        await intent.FlushAsync(ct).ConfigureAwait(false); intent.Flush(flushToDisk: true);
        var os = new Dictionary<string, string?>();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "ProgramFiles", "ProgramFiles(x86)", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE" })
            os[name] = Environment.GetEnvironmentVariable(name);
        os["ProgramData"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var environment = CodexImageJobLaunchPolicy.EnvironmentSnapshot(controlledHome, ownedDirectory, os);
        var protocol = SubscriptionCliImageHostProtocol.Enroll(expectedCanonicalScopeHash, ownedDirectory, browserHandoff, requireCurrentAuthority);
        var request = new SubscriptionCliProcessRequest(executable,
            CodexImageJobLaunchPolicy.Arguments(CodexImageJobLaunchMode.EnrollAccount), null, ownedDirectory,
            TimeSpan.FromMinutes(10), ProviderName: SubscriptionCliCatalog.CodexCliProvider,
            Operation: SubscriptionCliProcessOperation.AccountEnrollment, Priority: SubscriptionCliProcessPriority.Foreground)
        {
            ImageHostProtocol = protocol, ChildEnvironmentSnapshot = environment,
            ValidateFinalLaunch = info =>
            {
                ct.ThrowIfCancellationRequested(); requireLocalAuthority(); files.RequireControlledConfiguration();
                CodexImageJobLaunchPolicy.ValidatePreparedLaunch(info, executable, controlledHome, ownedDirectory,
                    CodexImageJobLaunchMode.EnrollAccount, environment);
            }
        };
        var result = await runner.RunAsync(request, ct).ConfigureAwait(false);
        await requireCurrentAuthority(ct).ConfigureAwait(false); files.RequireControlledConfiguration(); requireLocalAuthority();
        if (result.ExitCode != 0 || result.OutputWasTruncated || !protocol.JoinAccepted || protocol.Account is not { } account
            || !account.ScopeHash.Equals(expectedCanonicalScopeHash, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The exact subscription sign-in could not be verified. Keep its existing intent; no image job was started.");
        ct.ThrowIfCancellationRequested();
        return new(account, protocol.AccountPlanType);
    }
}
