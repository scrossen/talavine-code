using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.Services;

namespace SwarmCore.LlmRouting.Providers;

public sealed partial class CodexCliLlmProvider
{
    private NativeVisionPreparation? nativeVisionPreparation;
    internal Func<string>? NativeVisionHomeOverride { get; set; }
    private sealed record NativeVisionPreparation(string RequestedModel, string NativeModel, string Home,
        string? ConfigurationSha256, string? AuthenticationSha256, DateTime ObservedAtUtc);
    private sealed record NativeConfiguration(string? Model, string? Sha256);

    public async Task<LlmPreparedVisionModel> PrepareVisionModelAsync(string model, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var native = NormalizeCliModel(model);
        var isDefault = model is "default" or "codex-cli:default";
        if (native is null && !isDefault) throw new InvalidOperationException("The native default alias is unknown.");
        if (!isDefault && CliPack.FoundationProviders.Any(provider =>
                ProviderPacks.ProviderPackCatalog.TryGetModelFacts(provider, SplitModelAndEffort(native!).Model, out var facts) && facts?.SupportsVision == true))
            return new(ProviderName, model, model, "reviewed-foundation-provider-pack", DateTime.UtcNow);
        // Uses the existing authenticated, bounded, read-only native model/list
        // protocol. Omitted modality fields are never defaulted to image support.
        var catalog = await GetModelCatalogAsync(cancellationToken).ConfigureAwait(false);
        var home = GetNativeVisionHome(LastAuthenticatedExecutablePath ?? ExecutableOptions.ExecutablePath ?? CommandName);
        var config = ReadNativeConfiguration(home, requireModel: isDefault);
        native = isDefault ? config.Model : native;
        if (string.IsNullOrWhiteSpace(native) || native is "default" or "auto" || native.Length > 128
            || native.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':')))
            throw new InvalidDataException("The native default does not resolve to an exact model.");
        var resolved = Pack.ModelPrefix + ":" + native;
        if (catalog.Details.SingleOrDefault(d => d.Id == resolved)?.InputModalities?.Contains("image", StringComparer.Ordinal) != true)
            throw new InvalidDataException("The authenticated native catalog has no explicit image-input capability for the resolved model.");
        var evidence = new NativeVisionPreparation(model, native, home, config.Sha256,
            HashNativeFile(Path.Combine(home, "auth.json"), allowAbsent: true), DateTime.UtcNow);
        Volatile.Write(ref nativeVisionPreparation, evidence);
        return new(ProviderName, model, resolved, "authenticated-installed-cli-model-list", evidence.ObservedAtUtc, evidence.ConfigurationSha256);
    }

    private bool HasPreparedNativeVision(string model)
    {
        var evidence = Volatile.Read(ref nativeVisionPreparation);
        if (evidence is null || evidence.RequestedModel != model) return false;
        try { ValidateNativeVisionSnapshot(evidence); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { return false; }
    }

    private NativeVisionPreparation? GetPreparedNativeVision(string model, string executable)
    {
        var evidence = Volatile.Read(ref nativeVisionPreparation);
        var isDefault = model is "default" or "codex-cli:default";
        if (evidence is null || evidence.RequestedModel != model)
        {
            if (isDefault || !SupportsVision(model)) throw new InvalidOperationException("The native vision route needs fresh provider-owned model preparation.");
            return null; // Existing exact foundation-pack capability remains valid.
        }
        if (!PathEquals(evidence.Home, GetNativeVisionHome(executable))) throw new InvalidOperationException("The native model configuration home changed.");
        ValidateNativeVisionSnapshot(evidence);
        return evidence;
    }

    private string GetNativeVisionHome(string executable)
    {
        if (NativeVisionHomeOverride is { } testHome) return Path.GetFullPath(testHome());
        var info = SubscriptionCliProcessStartInfo.Create(executable, [], privateCliDataRoot: _options.Value.PrivateCliDataRoot);
        info.Environment.TryGetValue("CODEX_HOME", out var home);
        if (string.IsNullOrWhiteSpace(home)) home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        if (!Path.IsPathFullyQualified(home)) throw new InvalidDataException("The native configuration home is not absolute.");
        return Path.GetFullPath(home);
    }

    private void ValidatePreparedNativeVision(NativeVisionPreparation evidence, ProcessStartInfo info, string executable, IReadOnlyList<string> arguments)
    {
        info.Environment.TryGetValue("CODEX_HOME", out var home);
        if (string.IsNullOrWhiteSpace(home)) home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        if (!Path.IsPathFullyQualified(home)) throw new InvalidOperationException("The native launch configuration home is not absolute.");
        if (!PathEquals(evidence.Home, home)) throw new InvalidOperationException("The native launch changed its configuration owner.");
        ValidateNativeVisionSnapshot(evidence);
        var resolvedExecutable = CodexCliLaunchPath.Resolve(executable) ?? executable;
        var matches = WindowsBatchLaunch.IsBatchFile(resolvedExecutable)
            ? WindowsBatchLaunch.MatchesConfiguredLaunch(info, resolvedExecutable, arguments)
            : PathEquals(info.FileName, resolvedExecutable) && string.IsNullOrEmpty(info.Arguments) && info.ArgumentList.SequenceEqual(arguments);
        var models = arguments.Select((value, index) => (value, index)).Where(p => p.value == CliPack.ModelArgument).ToArray();
        if (!matches || models.Length != 1 || models[0].index + 1 >= arguments.Count || arguments[models[0].index + 1] != evidence.NativeModel)
            throw new InvalidOperationException("The native launch did not retain its resolved exact model.");
    }

    private static void ValidateNativeVisionSnapshot(NativeVisionPreparation evidence)
    {
        var age = DateTime.UtcNow - evidence.ObservedAtUtc;
        if (age < TimeSpan.Zero || age > TimeSpan.FromMinutes(10)
            || HashNativeFile(Path.Combine(evidence.Home, "config.toml"), allowAbsent: true) != evidence.ConfigurationSha256
            || HashNativeFile(Path.Combine(evidence.Home, "auth.json"), allowAbsent: true) != evidence.AuthenticationSha256)
            throw new InvalidOperationException("Native vision configuration or account evidence changed; prepare the route again.");
    }

    private static bool PathEquals(string left, string right) => string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static NativeConfiguration ReadNativeConfiguration(string home, bool requireModel)
    {
        var path = Path.Combine(home, "config.toml");
        if (!File.Exists(path))
        {
            if (requireModel) throw new InvalidDataException("The native default has no explicit configured model.");
            return new(null, null);
        }
        var bytes = ReadNativeFile(path);
        var text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\ufeff');
        string? model = null; var modelSeen = false; var topLevel = true;
        foreach (var line in text.Split('\n'))
        {
            var value = line.Trim(); if (value.Length == 0 || value.StartsWith('#')) continue;
            if (value.StartsWith('['))
            {
                var table = value.TrimStart('[').TrimStart();
                if (new[] { "model_providers", "profiles", "\"model_providers\"", "\"profiles\"", "'model_providers'", "'profiles'" }
                    .Any(name => table.StartsWith(name, StringComparison.Ordinal) && table.Length > name.Length && table[name.Length] is '.' or ']' or ' ' or '\t'))
                    throw new InvalidDataException("Native default resolution refuses ambiguous profile or custom provider tables.");
                topLevel = false; continue;
            }
            if (!topLevel) continue;
            if (value.StartsWith("model_providers.", StringComparison.Ordinal) || value.StartsWith("profiles.", StringComparison.Ordinal)
                || value.StartsWith("model_catalog_json", StringComparison.Ordinal) || value.StartsWith("model_catalog_url", StringComparison.Ordinal))
                throw new InvalidDataException("Native default resolution refuses overridden catalog or provider authority.");
            // A small model-only reader fails on multiline top-level settings
            // instead of treating text inside a string as configuration authority.
            if (value.Contains("\"\"\"", StringComparison.Ordinal) || value.Contains("'''", StringComparison.Ordinal))
                throw new InvalidDataException("Native default resolution requires an unambiguous single-line model setting.");
            var assignment = Regex.Match(value, @"^(?<key>[A-Za-z_][A-Za-z_0-9]*)\s*=\s*(?<value>.*)$");
            if (!assignment.Success) continue;
            var key = assignment.Groups["key"].Value;
            if (key is not ("model" or "profile" or "model_provider")) continue;
            var literal = Regex.Match(assignment.Groups["value"].Value, "^(?:\"(?<double>[^\"\\\\]*)\"|'(?<single>[^']*)')\\s*(?:#.*)?$");
            if (!literal.Success) throw new InvalidDataException("Native model controls must be unambiguous literal strings.");
            var selected = literal.Groups["double"].Success ? literal.Groups["double"].Value : literal.Groups["single"].Value;
            if (key == "profile" || key == "model_provider" && selected != "openai")
                throw new InvalidDataException("Native default resolution refuses selected profiles or custom providers.");
            if (key == "model") { if (modelSeen) throw new InvalidDataException("Native model is repeated."); modelSeen = true; model = selected; }
        }
        if (requireModel && string.IsNullOrWhiteSpace(model)) throw new InvalidDataException("The native default has no exact top-level model.");
        return new(model, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private static string? HashNativeFile(string path, bool allowAbsent)
    {
        if (!File.Exists(path) && allowAbsent) return null;
        return Convert.ToHexString(SHA256.HashData(ReadNativeFile(path))).ToLowerInvariant();
    }

    private static byte[] ReadNativeFile(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null || file.Length > 1024 * 1024) throw new InvalidDataException("Native model metadata must be an ordinary bounded file.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > 1024 * 1024) throw new InvalidDataException("Native model metadata exceeds its bound.");
        using var memory = new MemoryStream(); var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = stream.Read(chunk); if (read == 0) break;
            if (memory.Length + read > 1024 * 1024) throw new InvalidDataException("Native model metadata exceeds its bound.");
            memory.Write(chunk, 0, read);
        }
        return memory.ToArray();
    }
}
