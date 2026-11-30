using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.Providers;

namespace SwarmCore.LlmRouting.Services;

/// <summary>One image-only subscription process/turn. No price quote, API route, fallback, login or replay.</summary>
public sealed class CodexSubscriptionImageJobProvider(ISubscriptionCliProcessRunner runner,
    ICodexSubscriptionImageHomeSource homes) : ISubscriptionImageJobProvider
{
    private const string ProtocolVersion = "talavine-codex-original-image/v1";
    private readonly string _binarySha = CodexImageJobLaunchPolicy.QualifiedExecutableSha256;
    private readonly Action _machinePolicy = CodexImageAccountProbe.ProbeFiles.RequireMachinePolicy;
    internal CodexSubscriptionImageJobProvider(ISubscriptionCliProcessRunner runner, ICodexSubscriptionImageHomeSource homes,
        string fixtureBinarySha, Action fixtureMachinePolicy) : this(runner, homes)
    { _binarySha = fixtureBinarySha; _machinePolicy = fixtureMachinePolicy; }

    public async Task<SubscriptionImageJobResult> GenerateAsync(SubscriptionImageJobRequest request,
        SubscriptionImageJobExecution execution, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(execution);
        var nativeModel = NativeModel(request.Model);
        if (request.OperationId == Guid.Empty || request.Provider != SubscriptionCliCatalog.CodexCliProvider
            || request.AccountScopeHash is not { Length: 64 } || !request.AccountScopeHash.All(Uri.IsHexDigit)
            || string.IsNullOrWhiteSpace(request.Prompt) || request.Prompt.Length > 32_000 || request.MaxAcceptedOutputs != 1
            || request.MaxOriginalBytes is < 1 or > 12 * 1024 * 1024
            || request.RequestedAspectRatio is not ("1:1" or "4:5" or "5:4" or "16:9" or "9:16" or "4:3" or "3:4" or "3:2" or "2:3")
            || request.DeadlineUtc <= DateTimeOffset.UtcNow || request.DeadlineUtc > DateTimeOffset.UtcNow.AddMinutes(10))
            throw new UnauthorizedAccessException("The exact subscription image job admission is invalid.");
        ArgumentNullException.ThrowIfNull(execution.RequireCurrentAuthorityAsync);
        ArgumentNullException.ThrowIfNull(execution.RecordNativeThreadAsync);
        ArgumentNullException.ThrowIfNull(execution.RecordTurnDispatchIntentAsync);
        ArgumentNullException.ThrowIfNull(execution.ValidateOriginal);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.DeadlineUtc - DateTimeOffset.UtcNow); var ct = deadline.Token;
        await execution.RequireCurrentAuthorityAsync(ct).ConfigureAwait(false);
        await using var home = await homes.AcquireAsync(request, ct).ConfigureAwait(false);
        home.RequireCurrent();
        if (home.Account.ScopeHash != request.AccountScopeHash || home.AccountScopeHash != request.AccountScopeHash)
            throw new UnauthorizedAccessException("This job does not own the connected subscription account.");
        using var files = await Task.Run(() => CodexImageAccountProbe.ProbeFiles.Acquire(home.ExecutablePath,
            home.ControlledHome, home.WorkingDirectory, _binarySha, _machinePolicy), ct).ConfigureAwait(false);
        files.RequireControlledConfiguration(); files.HoldOwnedDirectory(home.ProofDirectory);
        async Task Current(CancellationToken token)
        {
            await execution.RequireCurrentAuthorityAsync(token).ConfigureAwait(false);
            home.RequireCurrent(); files.RequireControlledConfiguration(); token.ThrowIfCancellationRequested();
        }
        await Current(ct).ConfigureAwait(false);
        var prompt = request.Prompt + "\n\nRequested original-image layout: " + request.RequestedAspectRatio
            + ". Generate one useful original PNG. Keep the original pixels; the host records actual dimensions.";
        var safeId = "codex-image-" + request.OperationId.ToString("N");
        var admission = new { schema = 1, request.OperationId, request.Provider, request.Model, request.AccountScopeHash,
            promptSha256 = Hash(request.Prompt), nativePromptSha256 = Hash(prompt), request.RequestedAspectRatio,
            request.MaxAcceptedOutputs, request.MaxOriginalBytes, request.DeadlineUtc,
            cliVersion = CodexImageJobLaunchPolicy.QualifiedVersion, cliSha256 = _binarySha,
            configurationSha256 = CodexImageJobLaunchPolicy.ConfigurationSha256, protocolVersion = ProtocolVersion,
            providerModuleId = typeof(CodexSubscriptionImageJobProvider).Assembly.ManifestModule.ModuleVersionId };
        // Immutable intent before ANY image process. A direct retry cannot silently acquire another process.
        await WriteNewAsync(Path.Combine(home.ProofDirectory, safeId + ".admission.json"), admission, ct).ConfigureAwait(false);
        var os = new Dictionary<string, string?>();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "ProgramFiles", "ProgramFiles(x86)", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE" })
            os[name] = Environment.GetEnvironmentVariable(name);
        os["ProgramData"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var environment = CodexImageJobLaunchPolicy.EnvironmentSnapshot(home.ControlledHome, home.WorkingDirectory, os);
        CodexImageOutputDirectory? output = null;
        try
        {
            var protocol = SubscriptionCliImageHostProtocol.Generate(home.Account, home.WorkingDirectory, nativeModel, prompt, Current,
                async (thread, token) =>
                {
                    await execution.RecordNativeThreadAsync(thread, token).ConfigureAwait(false);
                    await Current(token).ConfigureAwait(false);
                    await WriteNewAsync(Path.Combine(home.ProofDirectory, safeId + ".thread.json"),
                        new { schema = 1, request.OperationId, threadId = thread }, token).ConfigureAwait(false);
                    output = await Task.Run(() => new CodexImageOutputDirectory(home.ControlledHome, thread), token).ConfigureAwait(false);
                }, async (thread, input, token) =>
                {
                    await execution.RecordTurnDispatchIntentAsync(thread, input, token).ConfigureAwait(false);
                    await Current(token).ConfigureAwait(false);
                    await WriteNewAsync(Path.Combine(home.ProofDirectory, safeId + ".turn-intent.json"),
                        new { schema = 1, request.OperationId, threadId = thread, clientInputId = input }, token).ConfigureAwait(false);
                }, requiredPlanType: "pro", requireEmptyMcpConfiguration: true);
            var process = new SubscriptionCliProcessRequest(home.ExecutablePath,
                CodexImageJobLaunchPolicy.Arguments(CodexImageJobLaunchMode.Generate), null, home.WorkingDirectory,
                request.DeadlineUtc - DateTimeOffset.UtcNow, ProviderName: request.Provider,
                Operation: SubscriptionCliProcessOperation.ImageJob, Priority: SubscriptionCliProcessPriority.Background)
            {
                ImageHostProtocol = protocol, ChildEnvironmentSnapshot = environment, RequestedModel = nativeModel,
                ValidateFinalLaunch = info =>
                {
                    ct.ThrowIfCancellationRequested(); home.RequireCurrent(); files.RequireControlledConfiguration();
                    CodexImageJobLaunchPolicy.ValidatePreparedLaunch(info, home.ExecutablePath, home.ControlledHome,
                        home.WorkingDirectory, CodexImageJobLaunchMode.Generate, environment);
                }
            };
            await Current(ct).ConfigureAwait(false);
            var result = await runner.RunAsync(process, ct).ConfigureAwait(false);
            await Current(ct).ConfigureAwait(false);
            if (result.ExitCode != 0 || result.OutputWasTruncated || !protocol.JoinAccepted || protocol.Outputs is not { Count: 1 } outputs || output is null)
                throw new InvalidOperationException("The original image job needs inspection; do not repeat generation.");
            var native = outputs[0];
            var image = await output.ReadOriginalAsync(native, request.MaxOriginalBytes, execution.ValidateOriginal, ct).ConfigureAwait(false);
            await Current(ct).ConfigureAwait(false);
            var proof = new { schema = 1, admission, native.ThreadId, native.TurnId, native.ItemId,
                image.Sha256, image.MimeType, image.Width, image.Height, bytes = image.Bytes.Length,
                subscriptionJobs = 1, nativeInternalImageCallsMeasured = false, observedBackend = (string?)null };
            var proofBytes = await WriteNewAsync(Path.Combine(home.ProofDirectory, safeId + ".proof.json"), proof, ct).ConfigureAwait(false);
            await Current(ct).ConfigureAwait(false);
            return new(request.Provider, request.Model, request.AccountScopeHash, native.ThreadId, native.TurnId, native.ItemId,
                image, ObservedBackend: null, ProviderProofId: safeId, ProviderProofSha256: Convert.ToHexStringLower(SHA256.HashData(proofBytes)));
        }
        finally { output?.Dispose(); }
    }

    private static string NativeModel(string model)
    {
        if (string.IsNullOrEmpty(model)) throw new UnauthorizedAccessException("Keep the exact selected Codex subscription model.");
        if (model.StartsWith(SubscriptionCliCatalog.CodexCliModelPrefix + ":", StringComparison.Ordinal))
            model = model[(SubscriptionCliCatalog.CodexCliModelPrefix.Length + 1)..];
        if (model is not { Length: > 0 and <= 160 } || model is "default" or "auto"
            || model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new UnauthorizedAccessException("Keep the exact selected Codex subscription model.");
        return model;
    }
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static async Task<byte[]> WriteNewAsync(string path, object value, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > 16_000) throw new InvalidDataException("The native image proof exceeds its bound.");
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
        await file.WriteAsync(bytes, ct).ConfigureAwait(false); await file.FlushAsync(ct).ConfigureAwait(false); file.Flush(flushToDisk: true);
        return bytes;
    }
}
