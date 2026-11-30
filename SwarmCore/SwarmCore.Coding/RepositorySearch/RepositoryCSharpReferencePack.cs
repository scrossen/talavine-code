using Microsoft.CodeAnalysis;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Coding.Ide;

namespace SwarmCore.Coding.RepositorySearch;

internal sealed record RepositoryCSharpReferencePack(string Fingerprint, IReadOnlyList<string> Assemblies)
{
    public static RepositoryCSharpReferencePack Open(string framework, Version target, RepositoryIndexSource source)
    {
        foreach (var root in DotnetRoots().Distinct(StringComparer.Ordinal))
        {
            var packs = new DirectoryInfo(Path.Combine(root, "packs", "Microsoft.NETCore.App.Ref"));
            if (!packs.Exists) continue;
            var versions = packs.EnumerateDirectories().Where(folder =>
                Version.TryParse(folder.Name, out var version) && version.Major == target.Major && version.Minor == target.Minor)
                .OrderByDescending(folder => Version.Parse(folder.Name));
            foreach (var version in versions)
            {
                var path = Path.Combine(version.FullName, "ref", framework);
                if (!Directory.Exists(path)) continue;
                var physical = PhysicalPathIdentity.Resolve(path);
                if (EditorPathPolicy.IsUnder(physical, source.CheckoutRoot)) continue;
                var assemblies = new DirectoryInfo(physical).EnumerateFiles("*.dll").Take(257)
                    .OrderBy(file => file.Name, StringComparer.Ordinal).ToArray();
                if (assemblies.Length > 256 || !assemblies.Any(file => file.Name == "System.Runtime.dll")
                    || assemblies.Any(file => file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    || assemblies.Sum(file => file.Length) > 48L * 1024 * 1024) continue;
                var stamp = string.Join('\0', assemblies.Select(file => $"{file.Name}:{file.Length}:{file.LastWriteTimeUtc.Ticks}"));
                return new(RepositoryGitInventory.Hash(physical + "\0" + stamp),
                    assemblies.Select(file => file.FullName).ToArray());
            }
        }
        throw new InvalidOperationException($"Install a stable .NET reference pack for {framework} to search this project.");
    }

    public IEnumerable<MetadataReference> ReadMetadata() => Assemblies.Select(path => MetadataReference.CreateFromFile(path));

    private static IEnumerable<string> DotnetRoots()
    {
        // Products with a bundled runtime still use installed reference packs, never their runtime DLLs.
        if (typeof(object).Assembly.Location is { Length: > 0 } runtime
            && new FileInfo(runtime).Directory is { Parent.Name: "Microsoft.NETCore.App", Parent.Parent.Name: "shared" } version
            && version.Parent!.Parent!.Parent is { } frameworkRoot)
            yield return frameworkRoot.FullName;
        if (DotnetRuntimeEnvironment.RootDirectory is { } configured) yield return configured;
        if (OperatingSystem.IsWindows())
        {
            if (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) is { Length: > 0 } programs)
                yield return Path.Combine(programs, "dotnet");
        }
        else
        {
            yield return "/usr/share/dotnet";
            yield return "/usr/local/share/dotnet";
        }
    }
}
