using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using SwarmCore.Abstractions.Processes;

namespace SwarmCore.Coding.Tools.BackgroundShell;

public sealed class BackgroundShellOwnershipUnavailableException() : InvalidOperationException(
    "This host cannot verify that a background shell and its child processes stop with the task. Run a foreground shell command here.");

/// <summary>Exact child-process markers shared only by hosts serving this physical profile and task.</summary>
public sealed class BackgroundShellOwnership(string profile)
{
    public static bool IsProcessTreeContainmentSupported
        => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst();

    public static void RequireProcessTreeContainment(bool hasProcessTreeContainment)
    {
        if (!hasProcessTreeContainment) throw new BackgroundShellOwnershipUnavailableException();
    }

    internal string Key(string taskId) => "code-shell-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile + "\n" + taskId)));

    public async Task<bool> PreviousWorkersStoppedAsync(string taskId, ILogger logger, CancellationToken ct)
    {
        var sweep = await ChildProcessLifetimeContainment.ReapOrphansAsync(Key(taskId), logger, ct).ConfigureAwait(false);
        return sweep.Succeeded && sweep.LiveOwnerMarkers == 0 && sweep.UnverifiableMarkers == 0;
    }
}
