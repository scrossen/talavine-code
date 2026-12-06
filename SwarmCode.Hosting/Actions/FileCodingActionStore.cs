namespace SwarmCode.Hosting.Actions;

/// <summary>
/// Talavine Code adapter over the shared <see cref="SwarmCore.Coding.Actions.FileCodingActionStore"/>,
/// pinning <see cref="SwarmCodeDataPaths"/> and seeding the default <c>build-run-test</c> action.
/// </summary>
public sealed class FileCodingActionStore : SwarmCore.Coding.Actions.FileCodingActionStore
{
    public FileCodingActionStore(SwarmCodeDataPaths paths)
        : base(paths.RootDirectory, seedBuiltInBuildRunTest: true) { }

    public FileCodingActionStore(string dataRootDirectory)
        : base(dataRootDirectory, seedBuiltInBuildRunTest: true) { }
}
