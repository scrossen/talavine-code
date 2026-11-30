using System.Text.Json;
using SwarmCore.Abstractions.Security;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Projects;
using SwarmCore.Coding.RepositorySearch;

namespace SwarmCore.Coding.TaskControl;

/// <summary>Checks the exact saved local launch and source reviewed by the editor.</summary>
internal static class TaskDebuggerReview
{
    private const int MaxConfigurationBytes = 128 * 1024;
    private const int MaxSourceBytes = 2 * 1024 * 1024;
    private static readonly HashSet<string> Fields =
        ["name", "type", "request", "program", "cwd", "stopOnEntry", "console", "skipFiles", "autoAttachChildProcesses", "sourceMaps"];

    internal static bool SafeSource(string root, string? path) =>
        path is { Length: > 0 and <= 512 } && !CodingAppFiles.Sensitive(path)
        && CredentialPatterns.Scrub(path, "[redacted]") == path
        && RepositoryFileEvidence.PathExclusion(path) is null
        && IdeCompanionServer.IsConfinedFile(path, root)
        && RepositoryFileEvidence.AncestorExclusion(root, path) is null
        && new FileInfo(Path.Combine(root, path)).LinkTarget is null;

    public static async Task<bool> SameSourceAsync(string root, TaskDebugBreakpoint? point, CancellationToken ct)
    {
        if (point is not { Line: > 0 and <= 10000000, SourceHash.Length: 64 } || !SafeSource(root, point.Path)) return false;
        var capture = await RepositoryFileEvidence.ReadAsync(root, point.Path, MaxSourceBytes, MaxSourceBytes, ct).ConfigureAwait(false);
        return capture.File?.Sha256.Equals(point.SourceHash, StringComparison.OrdinalIgnoreCase) == true;
    }

    public static async Task ValidateAsync(string root, TaskDebugBegin request, CancellationToken ct)
    {
        if (request.ConfigurationName is not { Length: > 0 and <= 120 } name || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) || name.Contains("${")
            || CredentialPatterns.Scrub(name, "[redacted]") != name || request.ConfigurationHash is not { Length: 64 })
            throw new InvalidOperationException("Choose a saved local launch configuration.");
        var capture = await RepositoryFileEvidence.ReadAsync(root, ".vscode/launch.json", MaxConfigurationBytes,
            MaxConfigurationBytes, ct, includeText: true).ConfigureAwait(false);
        if (capture.File?.Sha256.Equals(request.ConfigurationHash, StringComparison.OrdinalIgnoreCase) != true || capture.Text is null)
            throw new TaskControlConflictException("The launch file changed. Review it again.");
        using var doc = JsonDocument.Parse(capture.Text, new JsonDocumentOptions
        { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 32 });
        var data = doc.RootElement;
        if (data.ValueKind != JsonValueKind.Object || !Unique(data) || !data.TryGetProperty("configurations", out var configurations)
            || configurations.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Choose one saved local launch configuration.");
        var matches = configurations.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object && String(c, "name") == name).Take(2).ToArray();
        if (matches.Length != 1 || !AllowedLocalLaunch(matches[0], root) ||
            !await SameSourceAsync(root, request.Breakpoint, ct).ConfigureAwait(false))
            throw new TaskControlConflictException("Review a supported local launch and its saved breakpoint again.");
    }

    // The qualified adapter family has a small, explicit schema. Other adapters may add their own
    // reviewed schema here without changing the session/observation or agent authorization protocols.
    private static bool AllowedLocalLaunch(JsonElement c, string root)
    {
        var program = Relative(root, String(c, "program"));
        if (!Unique(c) || c.EnumerateObject().Any(p => !Fields.Contains(p.Name))
            || String(c, "request") != "launch" || String(c, "type") is not ("node" or "pwa-node")
            || !SafeSource(root, program) || Path.GetExtension(program)?.ToLowerInvariant() is not (".js" or ".cjs" or ".mjs")
            || c.TryGetProperty("console", out _) && String(c, "console") != "internalConsole"
            || new[] { "stopOnEntry", "sourceMaps", "autoAttachChildProcesses" }.Any(key => c.TryGetProperty(key, out var flag) && flag.ValueKind != JsonValueKind.False)
            || c.TryGetProperty("skipFiles", out var skip) && (skip.ValueKind != JsonValueKind.Array || skip.GetArrayLength() != 1
                || skip.EnumerateArray().Any(s => s.ValueKind != JsonValueKind.String || s.GetString() != "<node_internals>/**"))) return false;
        if (!c.TryGetProperty("cwd", out _)) return true;
        var relative = Relative(root, String(c, "cwd"));
        if (relative == ".") return true;
        return relative is not null && RepositoryFileEvidence.PathExclusion(relative + "/file") is null
            && Directory.Exists(Path.Combine(root, relative)) && RepositoryFileEvidence.AncestorExclusion(root, relative + "/file") is null;
    }

    private static string? Relative(string root, string? path)
    {
        if (path is not { Length: > 0 and <= 512 } || path.Any(char.IsControl)) return null;
        const string folder = "${workspaceFolder}";
        if (path == folder) return ".";
        if (path.StartsWith(folder + "/", StringComparison.Ordinal) || path.StartsWith(folder + "\\", StringComparison.Ordinal))
            path = Path.Combine(root, path[(folder.Length + 1)..]);
        if (path.Contains("${") || !Path.IsPathFullyQualified(path)) return null;
        return Path.GetRelativePath(root, path).Replace('\\', '/');
    }
    private static bool Unique(JsonElement obj) => obj.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == obj.EnumerateObject().Count();
    private static string? String(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
