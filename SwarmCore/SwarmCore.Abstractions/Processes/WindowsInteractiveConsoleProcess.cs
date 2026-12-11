using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace SwarmCore.Abstractions.Processes;

/// <summary>
/// Launches an interactive Windows console child in its own console with fresh
/// <c>CONIN$</c>/<c>CONOUT$</c> standard handles. When a GUI or debugger-hosted
/// parent process runs with redirected standard streams, <see cref="Process.Start()"/>
/// leaves those pipes attached to the child console, causing interactive TUI
/// CLIs such as <c>agy.exe</c> to open a blank window and block on stdin.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsInteractiveConsoleProcess
{
    private const uint CreateSuspended = 0x00000004u;
    private const uint CreateNewConsole = 0x00000010u;
    private const uint CreateUnicodeEnvironment = 0x00000400u;
    private const int StartfUseShowWindow = 0x00000001;
    private const int StartfUseStdHandles = 0x00000100;
    private const short SwShowNormal = 1;

    internal static bool ShouldUseDetachedConsoleLaunch(
        ProcessStartInfo startInfo,
        bool isWindows,
        bool allowVisibleWindow)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        return isWindows
               && allowVisibleWindow
               && !startInfo.UseShellExecute
               && !startInfo.CreateNoWindow
               && !startInfo.RedirectStandardInput
               && !startInfo.RedirectStandardOutput
               && !startInfo.RedirectStandardError;
    }

    internal static string BuildCommandLine(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentException.ThrowIfNullOrWhiteSpace(startInfo.FileName);

        var fileName = startInfo.FileName.Trim();
        var quotedExecutable = fileName.Length >= 2 && fileName[0] == '"' && fileName[^1] == '"'
            ? fileName
            : $"\"{fileName}\"";

        if (startInfo.ArgumentList.Count > 0)
        {
            return $"{quotedExecutable} {string.Join(" ", startInfo.ArgumentList.Select(QuoteArgument))}";
        }

        if (!string.IsNullOrEmpty(startInfo.Arguments))
        {
            return $"{quotedExecutable} {startInfo.Arguments}";
        }

        return quotedExecutable;
    }

    internal static string BuildEnvironmentBlock(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        return string.Join(
                   '\0',
                   startInfo.Environment
                       .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                       .Where(pair => pair.Value is not null)
                       .Select(pair => $"{pair.Key}={pair.Value}"))
               + "\0\0";
    }

    internal static Process Start(
        ProcessStartInfo startInfo,
        Action<Process>? beforeResume = null,
        short showWindow = SwShowNormal)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentException.ThrowIfNullOrWhiteSpace(startInfo.FileName);

        var startup = new StartupInfo
        {
            Size = Marshal.SizeOf<StartupInfo>(),
            Flags = StartfUseShowWindow | StartfUseStdHandles,
            Show = showWindow,
            StdInput = 0,
            StdOutput = 0,
            StdError = 0,
        };

        var applicationName = Path.IsPathRooted(startInfo.FileName) && File.Exists(startInfo.FileName)
            ? startInfo.FileName
            : null;
        var commandLine = new StringBuilder(BuildCommandLine(startInfo));
        var environment = BuildEnvironmentBlock(startInfo);
        var workingDirectory = string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
            ? null
            : startInfo.WorkingDirectory;

        if (!CreateProcessW(
                applicationName,
                commandLine,
                0,
                0,
                inheritHandles: false,
                CreateNewConsole | CreateUnicodeEnvironment | CreateSuspended,
                environment,
                workingDirectory,
                ref startup,
                out var child))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        Process? process = null;
        try
        {
            process = Process.GetProcessById(child.ProcessId);
            beforeResume?.Invoke(process);
            if (ResumeThread(child.Thread) == unchecked((uint)-1))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return process;
        }
        catch
        {
            if (child.Process != 0)
            {
                try { _ = TerminateProcess(child.Process, 1); } catch { }
            }

            process?.Dispose();
            throw;
        }
        finally
        {
            if (child.Thread != 0) _ = CloseHandle(child.Thread);
            if (child.Process != 0) _ = CloseHandle(child.Process);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, ConsoleWidth, ConsoleHeight, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedData, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(
        string? image,
        StringBuilder command,
        nint processSecurity,
        nint threadSecurity,
        bool inheritHandles,
        uint flags,
        string environment,
        string? directory,
        ref StartupInfo info,
        out ProcessInformation child);

    [DllImport("kernel32", SetLastError = true)]
    private static extern uint ResumeThread(nint thread);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool TerminateProcess(nint process, uint exitCode);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);
}
