namespace SwarmCode.Hosting.Actions;

/// <summary>
/// Talavine Code adapter over the shared <see cref="SwarmCore.Coding.Actions.FileCodingActionStore"/>,
/// pinning <see cref="SwarmCodeDataPaths"/> and seeding the default <c>build-run-test</c> Crystal.
/// </summary>
public sealed class FileCodingActionStore : SwarmCore.Coding.Actions.FileCodingActionStore
{
    public FileCodingActionStore(SwarmCodeDataPaths paths, string? portableGlobalCrystalsDirectory = null)
        : base(paths.RootDirectory, seedBuiltInBuildRunTest: true, portableGlobalCrystalsDirectory: portableGlobalCrystalsDirectory) { }

    public FileCodingActionStore(string dataRootDirectory, string? portableGlobalCrystalsDirectory = null)
        : base(dataRootDirectory, seedBuiltInBuildRunTest: true, portableGlobalCrystalsDirectory: portableGlobalCrystalsDirectory) { }
}
