using System.Security.Cryptography;
using System.Text;
using SwarmCore.Coding.RepositorySearch;
using SwarmCore.Missions;

namespace SwarmCore.Coding.Commands;

/// <summary>Reads the selected project directory only. Discovery never loads a project or starts a process.</summary>
public sealed partial class ProjectCommandDiscovery
{
    private const int MetadataLimit = 128 * 1024;
    private const int EntryLimit = 4096;
    private const int FileLimit = 32;
    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public Task<ProjectCommandDiscoveryResult> DiscoverAsync(string checkoutRoot, string relativeDirectory = ".",
        CancellationToken ct = default) => Task.Run(() => DiscoverCoreAsync(checkoutRoot, relativeDirectory, ct), ct);

    /// <summary>Finds the reviewed source candidate again before loading, saving or running its definition.</summary>
    public async Task<ProjectCommandCandidate> RequireCurrentCandidateAsync(string checkoutRoot, ProjectCommandCandidate expected,
        CancellationToken ct = default)
    {
        var discovered = await DiscoverAsync(checkoutRoot, expected.RelativeDirectory, ct).ConfigureAwait(false);
        return discovered.Candidates.SingleOrDefault(candidate => candidate.Id == expected.Id
            && candidate.MetadataFingerprint == expected.MetadataFingerprint)
            ?? throw new InvalidOperationException("Project metadata changed. Find commands again and review the current definition.");
    }

    private static async Task<ProjectCommandDiscoveryResult> DiscoverCoreAsync(string checkoutRoot, string relativeDirectory, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(checkoutRoot))
            return Unavailable(".", "Select a checkout with a full local folder path.");
        var selection = relativeDirectory.Replace('\\', '/');
        if (selection != "." && !IsSafeRelative(selection))
            return Unavailable(".", "Select a folder inside the task checkout.");

        string root;
        string directory;
        var files = new List<string>();
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(checkoutRoot));
            directory = Path.GetFullPath(selection, root);
            if (!IsExactDirectory(root, selection, directory))
                return Unavailable(selection, "The selected folder is missing, linked, or in a separate checkout.");

            var seen = 0;
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (++seen > EntryLimit)
                    return Unavailable(selection, "This folder has too many entries to inspect. Select a project folder.");
                var name = Path.GetFileName(entry);
                if (!IsMetadataFile(name)) continue;
                files.Add(name);
                if (files.Count > FileLimit)
                    return Unavailable(selection, "This folder has too many project files. Select a smaller project folder.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Unavailable(selection, "Could not inspect the selected project folder.");
        }

        var candidates = new List<ProjectCommandCandidate>();
        var issues = new List<ProjectCommandDiscoveryIssue>();
        var fingerprintInputs = new List<string> { "project-commands-v1", selection };
        foreach (var name in files.Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (!IsSafeRelative(name))
            {
                fingerprintInputs.Add("unsupported-file-name");
                issues.Add(new(selection, "A project file has an unsupported name."));
                continue;
            }

            var sourcePath = selection == "." ? name : selection + "/" + name;
            fingerprintInputs.Add(sourcePath);
            var capture = await RepositoryFileEvidence.ReadAsync(directory, name, MetadataLimit, MetadataLimit, ct,
                includeText: true).ConfigureAwait(false);
            if (capture.File is null || capture.Text is null)
            {
                fingerprintInputs.Add(capture.Exclusion?.ToString() ?? "unreadable");
                var message = capture.Exclusion switch
                {
                    RepositoryFileExclusion.Linked => "Linked metadata files are skipped.",
                    RepositoryFileExclusion.TooLarge => "This metadata file exceeds the 128 KB discovery limit.",
                    RepositoryFileExclusion.Binary => "This metadata file must be UTF-8 text.",
                    _ => "Could not read this project metadata file."
                };
                issues.Add(new(sourcePath, message));
                continue;
            }

            fingerprintInputs.Add(capture.File.Sha256);
            var source = new MetadataSource(sourcePath, selection, candidates, issues);
            if (IsName(name, "package.json")) DiscoverNode(source, capture.Text);
            else if (IsName(name, "pyproject.toml")) DiscoverPython(source, capture.Text);
            else if (IsSolutionFile(name)) DiscoverDotNetSolution(source, capture.Text, name);
            else DiscoverDotNet(source, capture.Text, name);
        }

        if (!IsExactDirectory(root, selection, directory))
            return Unavailable(selection, "The selected checkout changed during discovery. Try again.");
        if (files.Count == 0)
            issues.Add(new(selection, "No supported project files were found in this folder."));
        foreach (var group in candidates.GroupBy(candidate => candidate.Purpose).Where(group => group.Count() > 1))
            issues.Add(new(selection, $"More than one {group.Key.ToString().ToLowerInvariant()} command was found. Choose a project command."));

        var fingerprint = Hash(fingerprintInputs);
        return new(selection,
            candidates.OrderBy(candidate => candidate.Purpose).Select(candidate => candidate with { MetadataFingerprint = fingerprint }).ToArray(),
            issues.ToArray(), fingerprint);
    }

    private static bool IsSafeRelative(string path) =>
        path.Length is > 0 and <= 512 && !Path.IsPathRooted(path) && !path.Any(char.IsControl)
        && !path.Contains(':') && !path.Contains('\\') && !path.Contains('\uFFFD')
        && path.Split('/').All(part => part.Length > 0 && !part.EndsWith('.') && !char.IsWhiteSpace(part[^1])
            && !part.Equals(".git", StringComparison.OrdinalIgnoreCase));

    private static bool IsExactDirectory(string root, string selection, string directory)
    {
        try
        {
            if (!Directory.Exists(directory) || !Path.TrimEndingDirectorySeparator(SandboxPathResolver.ResolvePhysicalPath(directory))
                .Equals(directory, PathComparison)) return false;
            if (selection == ".") return true;
            var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            return directory.StartsWith(prefix, PathComparison)
                && RepositoryFileEvidence.AncestorExclusion(root, selection + "/metadata") is null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsName(string name, string expected) => name.Equals(expected, PathComparison);

    private static bool IsSolutionFile(string name) =>
        Path.GetExtension(name).Equals(".sln", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(name).Equals(".slnx", StringComparison.OrdinalIgnoreCase);

    private static bool IsMetadataFile(string name) => IsName(name, "package.json") || IsName(name, "pyproject.toml")
        || Path.GetExtension(name).Equals(".csproj", StringComparison.OrdinalIgnoreCase)
        || IsSolutionFile(name);

    private static string Hash(IEnumerable<string> fields) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', fields))));

    private static ProjectCommandDiscoveryResult Unavailable(string selection, string issue) =>
        new(selection, [], [new(selection, issue)], Hash(["project-commands-v1", selection, issue]));

    private sealed class MetadataSource(string path, string directory, List<ProjectCommandCandidate> candidates,
        List<ProjectCommandDiscoveryIssue> issues)
    {
        public void Issue(string message) => issues.Add(new(path, message));

        public void Add(ProjectCommandPurpose purpose, string key, string displayName, string reason,
            string executable, IReadOnlyList<string> arguments,
            ProjectCommandExpectedEvidence evidence = ProjectCommandExpectedEvidence.ProcessExit)
        {
            var id = Hash(["project-command-v1", path, purpose.ToString(), key]);
            var timeout = purpose == ProjectCommandPurpose.Run ? TimeSpan.FromMinutes(30) : TimeSpan.FromMinutes(10);
            candidates.Add(new(id, purpose, displayName, path, reason, executable, arguments, directory, timeout, evidence, ""));
        }
    }
}
