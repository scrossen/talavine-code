using Microsoft.Extensions.Logging;

namespace SwarmCore.Coding;

public static class CodingTaskWorkerRecovery
{
    public static Task<bool> StoppedAsync(string repositoryRoot, string taskId, ILogger logger, CancellationToken ct)
        => Native.NativeLaneSupport.EnsurePreviousWorkerStoppedAsync(repositoryRoot, taskId, logger, ct);
}
