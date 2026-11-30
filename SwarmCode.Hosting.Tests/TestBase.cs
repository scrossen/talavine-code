namespace SwarmCode.Hosting.Tests;

public abstract class TempDirTest : IDisposable
{
    // Keep the exact ownership path for guarded cleanup. Sandbox expectations use its physical spelling.
    protected string OwnedScratch { get; } = Talavine.TestSupport.TestTempRoot.CreateDirectory("hosting");
    protected string Tmp { get; }
    protected SwarmCodeDataPaths Paths { get; }

    protected TempDirTest()
    {
        Tmp = SwarmCore.Missions.SandboxPathResolver.ResolvePhysicalPath(OwnedScratch);
        Directory.CreateDirectory(Tmp);
        Paths = new SwarmCodeDataPaths(Path.Combine(Tmp, "data"));
    }

    public virtual void Dispose()
    {
        if (!Talavine.TestSupport.TestTempRoot.DeleteDirectory(OwnedScratch))
            throw new IOException($"Hosting fixture did not release its scratch files: {Tmp}");
        GC.SuppressFinalize(this);
    }
}
