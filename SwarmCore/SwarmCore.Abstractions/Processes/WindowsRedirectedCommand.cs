using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace SwarmCore.Abstractions.Processes;

/// <summary>A suspended command in its kill-on-close job, with closed stdin and a private merged output pipe.</summary>
public sealed class WindowsRedirectedCommand : IDisposable
{
    private readonly SafeFileHandle _thread;
    private readonly ChildProcessLifetimeContainment _containment;
    public Process Process { get; }
    public Stream Output { get; }

    private WindowsRedirectedCommand(Process process, SafeFileHandle thread, ChildProcessLifetimeContainment containment, Stream output)
        => (Process, _thread, _containment, Output) = (process, thread, containment, output);

    public static WindowsRedirectedCommand Create(ProcessStartInfo start, string workload, ILogger logger)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("This host cannot contain task commands.");
        if (!Path.IsPathFullyQualified(start.FileName) || !Path.IsPathFullyQualified(start.WorkingDirectory))
            throw new ArgumentException("The command executable and working directory must be absolute.");
        var key = ChildProcessLifetimeContainment.NormalizeWorkloadKey(workload);
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        SafeFileHandle? job = null, thread = null;
        Process? process = null;
        try
        {
            job = ChildProcessLifetimeContainment.CreateKillOnCloseJob();
            var child = WindowsSuspendedProcess.Create(job, start, input: input.ClientSafePipeHandle.DangerousGetHandle(),
                output: output.ClientSafePipeHandle.DangerousGetHandle());
            using var processHandle = new SafeFileHandle(child.Process, true);
            thread = new SafeFileHandle(child.Thread, true);
            process = Process.GetProcessById(child.ProcessId);
            output.DisposeLocalCopyOfClientHandle();
            var containment = ChildProcessLifetimeContainment.Register(process, key, job, logger, start.FileName);
            return new(process, thread, containment, output);
        }
        catch
        {
            job?.Dispose();
            thread?.Dispose();
            process?.Dispose();
            output.Dispose();
            throw;
        }
    }

    public void Resume()
    {
        if (WindowsSuspendedProcess.ResumeThread(_thread) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
        _thread.Dispose();
    }

    public void StopTree() => _containment.Dispose();
    public void Dispose()
    {
        StopTree();
        _thread.Dispose();
        Process.Dispose();
        Output.Dispose();
    }
}
