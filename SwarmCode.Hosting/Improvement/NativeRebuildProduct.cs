namespace SwarmCode.Hosting.Improvement;

/// <summary>Trusted host build identity; never read from model/tool input or a customer goal.</summary>
public sealed record NativeRebuildProduct(string Project, string BundleName, string ExecutableName, string BuildScript,
    string HomeEnvironmentVariable, string ArtifactsEnvironmentVariable, string WindowsApp)
{
    public static NativeRebuildProduct Code { get; } = new("SwarmCode.App", "Talavine Code.app", "SwarmCode.App",
        "build-swarmcode-macos.sh", "SWARMCODE_HOME", "SWARMCODE_ARTIFACTS_PATH", "SwarmCode");

    internal void Validate()
    {
        foreach (var name in new[] { Project, BundleName, ExecutableName, BuildScript, WindowsApp })
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_' or ' ')))
                throw new ArgumentException("Native rebuild identity must use simple path components.");
        foreach (var name in new[] { HomeEnvironmentVariable, ArtifactsEnvironmentVariable })
            if (string.IsNullOrEmpty(name) || !char.IsAsciiLetter(name[0]) || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                throw new ArgumentException("Native rebuild environment names must be identifiers.");
    }
}
