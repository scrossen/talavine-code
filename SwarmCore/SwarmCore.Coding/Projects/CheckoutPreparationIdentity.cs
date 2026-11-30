using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.Procedures;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.RepositorySearch;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.LlmRouting.Services;

namespace SwarmCore.Coding.Projects;

public static class CheckoutPreparationIdentity
{
    internal static string Hash(object input) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input)));

    public static AgentProcedureKey Key(string profile, TaskCommandBinding binding, string relativeDirectory) =>
        new(profile, "checkout-preparation", Hash(new { binding.TaskId, binding.CreatedUtc, binding.WorkingDirectory,
            binding.DirectoryIdentity, binding.Worktree, Directory = OperatingSystem.IsWindows() ? relativeDirectory.Replace('\\','/').ToUpperInvariant() : relativeDirectory }));

    private static readonly string[] ToolchainFiles = ["global.json", "Directory.Build.props", "Directory.Build.targets",
        "Directory.Packages.props", "packages.lock.json", "NuGet.Config", "package-lock.json", "npm-shrinkwrap.json",
        "pnpm-lock.yaml", "yarn.lock", "bun.lock", "pylock.toml", "uv.lock", "poetry.lock", "requirements.txt",
        ".python-version", ".node-version", ".nvmrc", ".tool-versions", ".npmrc", "pyvenv.cfg"];

    public static async Task<string> CompatibilityAsync(TaskCommandBinding binding, ProjectCommandDiscoveryResult discovery,
        IReadOnlyList<TaskProjectCommandRevision> saved, string authority, CancellationToken ct)
    {
        var fields = new List<object> { "setup-commands-v1", discovery.MetadataFingerprint, authority };
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var dirs = new HashSet<string>(comparison);
        var tools = new HashSet<string>(comparison);
        long metadataBudget = 24 * 1024 * 1024;
        long executableBudget = 512L * 1024 * 1024;
        foreach (var item in saved.Where(CheckoutPreparation.Eligible).OrderBy(c => c.Candidate.Id, StringComparer.Ordinal))
        {
            var cwd = item.RequireCurrentDirectory(binding);
            fields.Add(new { item.Scope, item.Candidate.Id, item.DirectoryIdentity, item.Definition });
            for (var dir = cwd; dirs.Add(dir) && dir != binding.WorkingDirectory; dir = Path.GetDirectoryName(dir)!)
                if (Path.GetDirectoryName(dir) is null) throw new InvalidOperationException("The command directory changed.");
            var start = new ProcessStartInfo(item.Definition.Executable) { WorkingDirectory = cwd };
            var resolved = BackgroundShellManager.ResolveProjectExecutable(start);
            if (WindowsBatchLaunch.IsBatchFile(resolved)) throw new InvalidOperationException("Review a direct executable for checkout preparation.");
            var file = PhysicalPathIdentity.Resolve(resolved);
            var firstTool = tools.Add(file);
            if (firstTool) await AddToolAsync(file).ConfigureAwait(false);
            if (item.Candidate.Purpose == ProjectCommandPurpose.Build && Path.GetFileNameWithoutExtension(file).Equals("node", StringComparison.OrdinalIgnoreCase))
            {
                var script = Path.GetRelativePath(cwd, Path.GetFullPath(item.Definition.Arguments.Single(), cwd)).Replace('\\', '/');
                await AddMetadataAsync(cwd, script).ConfigureAwait(false);
            }
            if (firstTool && Path.GetFileNameWithoutExtension(file).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                var sdk = Path.Combine(Path.GetDirectoryName(file)!, "sdk");
                if (Directory.Exists(sdk))
                {
                    var versions = Directory.EnumerateDirectories(sdk).Take(65).ToArray();
                    if (versions.Length > 64) throw new InvalidOperationException("The SDK inventory exceeds the setup limit.");
                    foreach (var version in versions.Order(StringComparer.Ordinal))
                    {
                        var engine = Path.Combine(version, "MSBuild.dll");
                        fields.Add(version);
                        if (File.Exists(engine)) await AddToolAsync(engine).ConfigureAwait(false);
                    }
                }
            }
        }
        foreach (var dir in dirs.Order(StringComparer.Ordinal))
            foreach (var name in ToolchainFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(Path.Combine(dir, name))) continue;
                await AddMetadataAsync(dir, name).ConfigureAwait(false);
            }
        return Hash(fields);

        async Task AddToolAsync(string file)
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
            if (stream.Length > 256L * 1024 * 1024 || (executableBudget -= stream.Length) < 0)
                throw new InvalidOperationException("The selected tools exceed the setup identity limit.");
            fields.Add(new { file, hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)) });
        }
        async Task AddMetadataAsync(string dir, string name)
        {
            var capture = await RepositoryFileEvidence.ReadAsync(dir, name, 4 * 1024 * 1024, metadataBudget, ct, includeText: false).ConfigureAwait(false);
            metadataBudget -= capture.BytesRead;
            fields.Add(new { dir, name, hash = capture.File?.Sha256 ?? throw new InvalidOperationException("A reviewed project or toolchain file is unavailable or exceeds the setup limit.") });
        }
    }
}
