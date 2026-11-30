using System.Runtime.InteropServices;
using System.Text;

namespace SwarmCore.Abstractions.Processes;

/// <summary>Reads Darwin executable paths without materializing managed ProcessInfo
/// records. A vanished or inaccessible process contributes no discovery candidate.</summary>
public static class DarwinProcessPaths
{
    public static IReadOnlyList<string> Read()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsMacCatalyst())
            throw new PlatformNotSupportedException("Darwin process discovery requires macOS.");
        var required = proc_listpids(1, 0, null, 0); // PROC_ALL_PIDS, byte count.
        if (required <= 0) return [];
        int[] pids;
        int filled;
        do
        {
            pids = new int[checked(required / sizeof(int) + 1)];
            filled = proc_listpids(1, 0, pids, checked(pids.Length * sizeof(int)));
            if (filled <= 0) return [];
            required = checked(pids.Length * sizeof(int) * 2);
        } while (filled >= pids.Length * sizeof(int));

        var paths = new List<string>();
        var buffer = new byte[4096]; // Darwin PROC_PIDPATHINFO_MAXSIZE.
        for (var index = 0; index < filled / sizeof(int); index++)
        {
            if (pids[index] <= 0) continue;
            Array.Clear(buffer);
            var length = proc_pidpath(pids[index], buffer, (uint)buffer.Length);
            if (length <= 0 || length >= buffer.Length) continue;
            var end = Array.IndexOf(buffer, (byte)0, 0, length);
            paths.Add(Encoding.UTF8.GetString(buffer, 0, end < 0 ? length : end));
        }
        return paths;
    }

    [DllImport("/usr/lib/libproc.dylib")]
    private static extern int proc_listpids(uint type, uint typeInfo, [Out] int[]? buffer, int bufferSize);

    [DllImport("/usr/lib/libproc.dylib")]
    private static extern int proc_pidpath(int pid, [Out] byte[] buffer, uint bufferSize);
}
