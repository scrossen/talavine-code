using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SwarmCore.Abstractions.Processes;

internal static class WindowsSuspendedProcess
{
    internal static ProcessInformation Create(SafeFileHandle job, ProcessStartInfo start, nint console = 0, nint input = 0, nint output = 0)
    {
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 2, 0, ref size);
        var list = Marshal.AllocHGlobal(checked((nint)size));
        var jobList = Marshal.AllocHGlobal(nint.Size);
        var handles = Marshal.AllocHGlobal(2 * nint.Size);
        bool initialized = false;
        try
        {
            Check(InitializeProcThreadAttributeList(list, 2, 0, ref size));
            initialized = true;
            Marshal.WriteIntPtr(jobList, job.DangerousGetHandle());
            if (console != 0)
                Check(UpdateProcThreadAttribute(list, 0, 0x00020016, console, (nuint)nint.Size, 0, 0)); // PSEUDOCONSOLE
            else
            {
                Marshal.WriteIntPtr(handles, input);
                Marshal.WriteIntPtr(handles, nint.Size, output);
                Check(UpdateProcThreadAttribute(list, 0, 0x00020002, handles, (nuint)(2 * nint.Size), 0, 0)); // HANDLE_LIST
            }
            Check(UpdateProcThreadAttribute(list, 0, 0x0002000D, jobList, (nuint)nint.Size, 0, 0)); // JOB_LIST
            // Null standard handles with STARTF_USESTDHANDLES select the attached console,
            // including when the host itself has redirected stdin/stdout (CLI and test hosts).
            // For non-ConPTY launches, also set STARTF_USESHOWWINDOW with SW_HIDE alongside CREATE_NO_WINDOW.
            var startup = new StartupInfoEx { Size = Marshal.SizeOf<StartupInfoEx>(), Flags = console == 0 ? 0x101 : 0x100, Show = 0, Attributes = list, StdInput = input, StdOutput = output, StdError = output };
            var environment = string.Join('\0', start.Environment.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Where(p => p.Value is not null).Select(p => p.Key + "=" + p.Value)) + "\0\0";
            var arguments = start.ArgumentList.Count == 0 ? start.Arguments : string.Join(" ", start.ArgumentList.Select(QuoteArgument));
            var line = new StringBuilder($"\"{start.FileName}\" {arguments}");
            // EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT | CREATE_SUSPENDED
            Check(CreateProcessW(start.FileName, line, 0, 0, console == 0, 0x00080404u | (console == 0 ? 0x08000000u : 0u), environment,
                start.WorkingDirectory, ref startup, out var child));
            return child;
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(jobList);
            Marshal.FreeHGlobal(handles);
            Marshal.FreeHGlobal(list);
            GC.KeepAlive(job);
        }
    }

    // CRT/.NET argv decoding treats a run of backslashes specially only before a quote or the closing delimiter.
    private static string QuoteArgument(string value)
    {
        var result = new StringBuilder().Append('"');
        var slashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\') { slashes++; continue; }
            result.Append('\\', ch == '"' ? slashes * 2 + 1 : slashes);
            result.Append(ch);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    private static void Check(bool success) { if (!success) throw new Win32Exception(Marshal.GetLastWin32Error()); }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, ConsoleWidth, ConsoleHeight, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedData, StdInput, StdOutput, StdError, Attributes;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInformation { public nint Process, Thread; public int ProcessId, ThreadId; }
    [DllImport("kernel32", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nuint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size, nint oldValue, nint returned);
    [DllImport("kernel32")] private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string image, StringBuilder command, nint processSecurity, nint threadSecurity,
        bool inheritHandles, uint flags, string environment, string directory, ref StartupInfoEx info, out ProcessInformation child);
    [DllImport("kernel32", SetLastError = true)] internal static extern uint ResumeThread(SafeFileHandle thread);
}
