using System.Text;
using SwarmCore.Missions;

namespace SwarmCore.Coding.RepositorySearch;

internal sealed record RepositoryCSharpFrame(RepositorySymbolRevision Revision, RepositoryCSharpCompilation.Settings Settings,
    IReadOnlyList<RepositoryFileEvidence.Capture> Sources)
{
    private const int MaxProjectFiles = 256;
    private const long MaxProjectBytes = 16L * 1024 * 1024;
    private const int MaxProjectXmlBytes = 128 * 1024;
    private const int MaxProjects = 100;
    private const int MaxDirectoryEntries = 12_000;
    private static readonly string[] UnsupportedProjectInputs =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Build.rsp", "Directory.Packages.props", "global.json"];

    internal static async Task<RepositoryCSharpProjects> ReadProjectsAsync(CodingWorkspace workspace, string? cacheRoot,
        Func<CancellationToken, Task>? validateTask, CancellationToken ct)
    {
        var source = await ReadSourceAsync(workspace, validateTask, ct).ConfigureAwait(false);
        var inventory = await RepositoryGitInventory.ReadAsync(source, cacheRoot, ct).ConfigureAwait(false);
        var projects = inventory.Entries.Where(entry => entry.Value is null && IsProject(entry.Key))
            .OrderBy(entry => entry.Key, StringComparer.Ordinal).Take(MaxProjects + 1).Select(entry => entry.Key).ToArray();
        if (await ReadSourceAsync(workspace, validateTask, ct).ConfigureAwait(false) != source) throw Changed();
        return new(projects.Take(MaxProjects).ToArray(), projects.Length > MaxProjects);
    }

    internal static async Task<RepositoryCSharpFrame> CaptureAsync(CodingWorkspace workspace, string projectPath, string? cacheRoot,
        Func<CancellationToken, Task>? validateTask, bool includeText, CancellationToken ct)
    {
        if (!IsProject(projectPath) || RepositoryFileEvidence.PathExclusion(projectPath) is not null)
            throw new InvalidOperationException("Choose a C# project within this working folder.");
        var source = await ReadSourceAsync(workspace, validateTask, ct).ConfigureAwait(false);
        var inventory = await RepositoryGitInventory.ReadAsync(source, cacheRoot, ct).ConfigureAwait(false);
        if (!inventory.Includes(projectPath))
            throw new InvalidOperationException("The selected C# project is missing or excluded. Refresh projects and choose again.");
        var projectFile = Path.GetFullPath(projectPath, source.WorkingRoot);
        CheckProjectInputs(projectFile);
        var project = await RepositoryFileEvidence.ReadAsync(source.WorkingRoot, projectPath, MaxProjectXmlBytes,
            MaxProjectXmlBytes, ct, includeText: true).ConfigureAwait(false);
        if (project.File is null || project.Text is null)
            throw new InvalidOperationException("The C# project file is unreadable or exceeds 128 KB.");
        var settings = RepositoryCSharpCompilation.ReadSettings(project.Text, source);
        var directory = Path.GetDirectoryName(projectFile)!;
        var paths = ReadSourcePaths(directory, source.WorkingRoot, inventory, ct);
        var inputs = new List<RepositoryFileEvidence.Capture>(paths.Count);
        var fingerprint = new StringBuilder().Append("csharp-nav-2\0").Append(inventory.Hash).Append('\0')
            .Append(projectPath).Append('\0').Append(project.File.Sha256).Append('\0').Append(settings.References.Fingerprint).Append('\0');
        var bytesLeft = MaxProjectBytes;
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            var evidence = await RepositoryFileEvidence.ReadAsync(source.WorkingRoot, path,
                RepositoryFileIndex.MaxFileBytes, bytesLeft, ct, includeText).ConfigureAwait(false);
            bytesLeft -= evidence.BytesRead;
            if (evidence.Exclusion is RepositoryFileExclusion.Limit)
                throw new InvalidOperationException("This project exceeds the 16 MB C# analysis limit. Choose a smaller project.");
            if (evidence.File is null)
                throw new InvalidOperationException($"C# source is unavailable, unreadable, or over 512 KB: {path}.");
            fingerprint.Append(path).Append('\0').Append(evidence.File.Sha256).Append('\0');
            inputs.Add(evidence);
        }
        CheckProjectInputs(projectFile);
        if ((!includeText && (await RepositoryGitInventory.ReadAsync(source, cacheRoot, ct).ConfigureAwait(false)).Hash != inventory.Hash)
            || !paths.SequenceEqual(ReadSourcePaths(directory, source.WorkingRoot, inventory, ct), StringComparer.Ordinal)
            || await ReadSourceAsync(workspace, validateTask, ct).ConfigureAwait(false) != source) throw Changed();
        return new(new(source, projectPath, RepositoryGitInventory.Hash(fingerprint.ToString())), settings, inputs);
    }

    private static bool IsProject(string path) => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
    private static bool IsSource(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
    private static bool IsGeneratedSource(string path) => path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> ReadSourcePaths(string projectDirectory, string workingRoot,
        RepositoryGitInventory.Inventory inventory, CancellationToken ct)
    {
        var directories = new Stack<string>();
        directories.Push(projectDirectory);
        var paths = new List<string>();
        var entries = 0;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        while (directories.TryPop(out var folder))
        {
            if (!string.Equals(folder, SandboxPathResolver.ResolvePhysicalPath(folder), comparison)) throw Changed();
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (++entries > MaxDirectoryEntries) throw new InvalidOperationException("The C# project contains too many filesystem entries to check.");
                var relative = Path.GetRelativePath(workingRoot, entry.FullName).Replace('\\', '/');
                if (entry.Attributes.HasFlag(FileAttributes.Directory))
                {
                    // The standalone SDK default glob skips the project's bin/obj and dot-directories at any depth.
                    if (entry.Name.StartsWith('.') || (folder == projectDirectory && entry.Name is "bin" or "obj")) continue;
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || inventory.Entries.ContainsKey(relative + "/")
                        || RepositoryFileEvidence.PathExclusion(relative + "/source.cs") is not null
                        || Path.Exists(Path.Combine(entry.FullName, ".git")))
                        throw UncheckedInput(relative);
                    directories.Push(entry.FullName);
                }
                else if (IsSource(entry.Name))
                {
                    if (IsGeneratedSource(entry.Name) || !inventory.Includes(relative) || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw UncheckedInput(relative);
                    paths.Add(relative);
                    if (paths.Count > MaxProjectFiles)
                        throw new InvalidOperationException($"This project exceeds {MaxProjectFiles} saved C# files. Choose a smaller project.");
                }
            }
        }
        paths.Sort(StringComparer.Ordinal);
        return paths;
    }

    private static InvalidOperationException UncheckedInput(string relative)
        => new($"C# analysis cannot check all project sources. An excluded or linked input may affect binding: {relative}.");

    private static void CheckProjectInputs(string projectFile)
    {
        for (var folder = Path.GetDirectoryName(projectFile); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            foreach (var name in UnsupportedProjectInputs)
                if (FileOrDirectoryExists(Path.Combine(folder, name)))
                    throw new InvalidOperationException($"This project inherits {name}. C# search supports projects with standalone build settings.");
        }
        if (FileOrDirectoryExists(projectFile + ".user"))
            throw new InvalidOperationException("This project has a .csproj.user file. C# search supports projects with standalone build settings.");
    }

    private static bool FileOrDirectoryExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static async Task<RepositoryIndexSource> ReadSourceAsync(CodingWorkspace workspace,
        Func<CancellationToken, Task>? validateTask, CancellationToken ct)
    {
        if (validateTask is not null) await validateTask(ct).ConfigureAwait(false);
        return await RepositoryGitInventory.ReadSourceAsync(workspace, ct).ConfigureAwait(false);
    }

    internal static InvalidOperationException Changed() => new("The checkout, project or saved C# source changed. Search again.");
}
