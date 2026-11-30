using Microsoft.Extensions.Configuration;
using SwarmCore.Missions;

namespace SwarmCode.Hosting;

/// <summary>
/// Where a Talavine Code worker's own scratch lives. Prefix roots are owned wholesale: the profile's scratch folder and this
/// host's test temp (`SwarmCode:OwnedScratch:Roots` adds more). Under the claim roots, the workspace's TestResults and .build
/// folders (`SwarmCode:OwnedScratch:ClaimRoots` adds more), only a folder the goal claimed first counts as its own, so evidence,
/// copied profiles and other sessions' worktrees stay out of reach.
/// </summary>
public sealed class SwarmCodeOwnedScratchRoots(ISandboxPathResolver sandbox, SwarmCodeDataPaths paths, IConfiguration? configuration = null) : IOwnedScratchRoots
{
    public IReadOnlyList<string> PrefixRoots =>
    [
        Path.Combine(paths.RootDirectory, "scratch"),
        Path.Combine(Path.GetTempPath(), "talavine-tests"),
        .. Configured("SwarmCode:OwnedScratch:Roots"),
    ];

    public IReadOnlyList<string> ClaimRoots =>
    [
        Path.Combine(sandbox.Root, "TestResults"),
        Path.Combine(sandbox.Root, ".build"),
        .. Configured("SwarmCode:OwnedScratch:ClaimRoots"),
    ];

    // A configured root must be rooted, at least three levels deep, and must not be (or contain) the home folder, the profile or the workspace:
    // any of those would own everything beneath it.
    private IEnumerable<string> Configured(string key)
    {
        var forbidden = new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), paths.RootDirectory, sandbox.Root }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar)).ToArray();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var value in configuration?.GetSection(key).GetChildren().Select(child => child.Value) ?? [])
        {
            if (string.IsNullOrWhiteSpace(value) || !Path.IsPathRooted(value)) continue;
            var full = Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar);
            if (full.Count(c => c == Path.DirectorySeparatorChar) < 3) continue;
            if (forbidden.Any(f => string.Equals(full, f, comparison) || f.StartsWith(full + Path.DirectorySeparatorChar, comparison))) continue;
            yield return full;
        }
    }
}
