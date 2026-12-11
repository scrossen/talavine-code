using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace SwarmCore.Abstractions.Processes;

/// <summary>
/// A suspended Darwin (macOS / Mac Catalyst) command spawned via <c>posix_spawn</c>
/// in its own process group (<c>POSIX_SPAWN_SETPGROUP</c>, <c>pgid == pid</c>) and
/// held suspended (<c>POSIX_SPAWN_START_SUSPENDED</c>) until <see cref="Resume"/> sends
/// <c>SIGCONT</c>. Stdin receives immediate EOF and stdout/stderr share a private merged pipe.
/// Stopping sends <c>SIGKILL</c> to the entire process group (<c>-pid</c>) and waits until
/// the group is proven empty (<c>ESRCH</c>) before releasing the exact ownership marker.
/// </summary>
[SupportedOSPlatform("macos")]
[SupportedOSPlatform("maccatalyst")]
public sealed class DarwinRedirectedCommand : IContainedRedirectedCommand
{
    private readonly int _pid;
    private readonly Process _diagnosticsProcess;
    private readonly ChildProcessLifetimeContainment _containment;
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _resumed;
    private int _disposed;

    public Stream Output { get; }

    public int ExitCode => _exit.Task.IsCompleted
        ? _exit.Task.Result
        : throw new InvalidOperationException("The child process has not exited yet.");

    private DarwinRedirectedCommand(int pid, Process diagnosticsProcess, ChildProcessLifetimeContainment containment, Stream output)
    {
        _pid = pid;
        _diagnosticsProcess = diagnosticsProcess;
        _containment = containment;
        Output = output;

        var waiter = new Thread(WaitForChildExit)
        {
            IsBackground = true,
            Name = $"darwin-cmd-wait-{pid}",
        };
        waiter.Start();
    }

    public static DarwinRedirectedCommand Create(ProcessStartInfo start, string workload, ILogger logger)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsMacCatalyst())
            throw new PlatformNotSupportedException("This host cannot contain task commands.");
        if (!Path.IsPathFullyQualified(start.FileName) || !Path.IsPathFullyQualified(start.WorkingDirectory))
            throw new ArgumentException("The command executable and working directory must be absolute.");

        var key = ChildProcessLifetimeContainment.NormalizeWorkloadKey(workload);
        var argv = BuildArgv(start);
        var envp = BuildEnvironment(start);

        int[]? stdinPipe = null;
        int[]? outputPipe = null;
        var fileActions = IntPtr.Zero;
        var attributes = IntPtr.Zero;
        int pid = 0;
        Process? diagnostics = null;
        ChildProcessLifetimeContainment? containment = null;
        Stream? parentOutput = null;

        try
        {
            stdinPipe = CreatePipe();
            outputPipe = CreatePipe();

            ThrowIfPosixError(posix_spawn_file_actions_init(ref fileActions), "posix_spawn_file_actions_init");
            ThrowIfPosixError(posix_spawnattr_init(ref attributes), "posix_spawnattr_init");

            uint allSignals = ~0u;
            uint noSignals = 0u;
            ThrowIfPosixError(posix_spawnattr_setsigdefault(ref attributes, ref allSignals), "posix_spawnattr_setsigdefault");
            ThrowIfPosixError(posix_spawnattr_setsigmask(ref attributes, ref noSignals), "posix_spawnattr_setsigmask");
            ThrowIfPosixError(posix_spawnattr_setpgroup(ref attributes, 0), "posix_spawnattr_setpgroup");
            ThrowIfPosixError(
                posix_spawnattr_setflags(
                    ref attributes,
                    PosixSpawnSetPgroup
                    | PosixSpawnSetSigDef
                    | PosixSpawnSetSigMask
                    | PosixSpawnStartSuspended
                    | PosixSpawnCloexecDefault),
                "posix_spawnattr_setflags");

            // Closed stdin (write end closed immediately after spawn) and merged stdout+stderr pipe.
            ThrowIfPosixError(posix_spawn_file_actions_adddup2(ref fileActions, stdinPipe[0], 0), "posix_spawn_file_actions_adddup2(stdin)");
            ThrowIfPosixError(posix_spawn_file_actions_adddup2(ref fileActions, outputPipe[1], 1), "posix_spawn_file_actions_adddup2(stdout)");
            ThrowIfPosixError(posix_spawn_file_actions_adddup2(ref fileActions, outputPipe[1], 2), "posix_spawn_file_actions_adddup2(stderr)");
            ThrowIfPosixError(posix_spawn_file_actions_addchdir_np(ref fileActions, start.WorkingDirectory), "posix_spawn_file_actions_addchdir_np");

            using var nativeArgv = new NativeStringArray(argv);
            using var nativeEnv = new NativeStringArray(envp);

            var spawnResult = posix_spawn(
                out pid,
                start.FileName,
                ref fileActions,
                ref attributes,
                nativeArgv.ArrayPointer,
                nativeEnv.ArrayPointer);
            if (spawnResult != 0)
            {
                throw new InvalidOperationException(
                    $"posix_spawn failed for {start.FileName} with error {spawnResult}: {DescribePosixError(spawnResult)}");
            }

            // Close child ends + stdin write end (so child sees immediate EOF on stdin).
            CloseQuietly(stdinPipe[0]);
            CloseQuietly(stdinPipe[1]);
            stdinPipe = null;
            CloseQuietly(outputPipe[1]);
            var readFd = outputPipe[0];
            outputPipe = null;

            parentOutput = new AnonymousPipeClientStream(
                PipeDirection.In,
                new SafePipeHandle(new IntPtr(readFd), ownsHandle: true));

            diagnostics = Process.GetProcessById(pid);
            containment = ChildProcessLifetimeContainment.Register(
                diagnostics,
                key,
                windowsJob: null,
                logger,
                suspendedImage: start.FileName,
                unixProcessGroupId: pid);

            return new DarwinRedirectedCommand(pid, diagnostics, containment, parentOutput);
        }
        catch
        {
            if (pid > 0)
            {
                _ = kill(-pid, Sigkill);
                _ = kill(pid, Sigkill);
                _ = waitpid(pid, out _, 0);
            }
            containment?.Dispose();
            diagnostics?.Dispose();
            parentOutput?.Dispose();
            ClosePipeQuietly(stdinPipe);
            ClosePipeQuietly(outputPipe);
            throw;
        }
        finally
        {
            if (fileActions != IntPtr.Zero) posix_spawn_file_actions_destroy(ref fileActions);
            if (attributes != IntPtr.Zero) posix_spawnattr_destroy(ref attributes);
        }
    }

    public void Resume()
    {
        if (Interlocked.Exchange(ref _resumed, 1) != 0) return;
        if (kill(_pid, Sigcont) != 0)
        {
            var err = Marshal.GetLastPInvokeError();
            throw new InvalidOperationException($"Could not resume command PID {_pid}: {DescribePosixError(err)}");
        }
    }

    public Task WaitForExitAsync(CancellationToken ct = default)
        => ct.CanBeCanceled ? _exit.Task.WaitAsync(ct) : _exit.Task;

    public void StopTree()
    {
        // Terminate the entire process group atomically. If the process was never resumed,
        // SIGKILL still terminates a stopped Darwin process immediately.
        _ = kill(-_pid, Sigkill);
        _ = kill(_pid, Sigkill);

        // Wait for the leader to be reaped by our waiter thread.
        if (!_exit.Task.Wait(TimeSpan.FromSeconds(1)))
            throw new TimeoutException("Still waiting for this command process to exit.");

        // Confirm no descendants remain in the process group before releasing the ownership marker.
        _containment.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { StopTree(); } catch { /* best effort in Dispose; StopTree is already awaited in caller's bounded loop */ }
        _diagnosticsProcess.Dispose();
        Output.Dispose();
    }

    private void WaitForChildExit()
    {
        while (true)
        {
            var waited = waitpid(_pid, out var status, 0);
            if (waited == -1)
            {
                if (Marshal.GetLastPInvokeError() == Eintr) continue;
                _exit.TrySetResult(-1);
                return;
            }
            // POSIX wait status decoding: normal exit vs signal termination.
            var code = (status & 0x7f) == 0
                ? (status >> 8) & 0xff
                : 128 + (status & 0x7f);
            _exit.TrySetResult(code);
            return;
        }
    }

    private static List<string> BuildArgv(ProcessStartInfo start)
    {
        var argv = new List<string>(1 + start.ArgumentList.Count) { start.FileName };
        foreach (var arg in start.ArgumentList) argv.Add(arg);
        return argv;
    }

    private static List<string> BuildEnvironment(ProcessStartInfo start)
    {
        var env = new List<string>();
        foreach (var pair in start.Environment)
        {
            if (pair.Key is null || pair.Value is null) continue;
            env.Add($"{pair.Key}={pair.Value}");
        }
        return env;
    }

    private static int[] CreatePipe()
    {
        var fds = new int[2];
        if (SystemNativePipe(fds, PipeCloseOnExec) != 0)
            throw new InvalidOperationException($"pipe() failed with errno {Marshal.GetLastPInvokeError()}");
        return fds;
    }

    private static void ClosePipeQuietly(int[]? fds)
    {
        if (fds is null) return;
        CloseQuietly(fds[0]);
        CloseQuietly(fds[1]);
    }

    private static void CloseQuietly(int fd)
    {
        if (fd >= 0) _ = close(fd);
    }

    private static void ThrowIfPosixError(int result, string operation)
    {
        if (result != 0)
            throw new InvalidOperationException($"{operation} failed with error {result}: {DescribePosixError(result)}");
    }

    private static string DescribePosixError(int error)
    {
        var message = strerror(error);
        return message == IntPtr.Zero ? "unknown error" : Marshal.PtrToStringUTF8(message) ?? "unknown error";
    }

    private sealed class NativeStringArray : IDisposable
    {
        private readonly List<IntPtr> _allocations = [];

        public NativeStringArray(IReadOnlyList<string> values)
        {
            ArrayPointer = Marshal.AllocHGlobal(IntPtr.Size * (values.Count + 1));
            _allocations.Add(ArrayPointer);
            for (var i = 0; i < values.Count; i++)
            {
                var bytes = Encoding.UTF8.GetBytes(values[i]);
                var ptr = Marshal.AllocHGlobal(bytes.Length + 1);
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
                Marshal.WriteByte(ptr, bytes.Length, 0);
                _allocations.Add(ptr);
                Marshal.WriteIntPtr(ArrayPointer, i * IntPtr.Size, ptr);
            }
            Marshal.WriteIntPtr(ArrayPointer, values.Count * IntPtr.Size, IntPtr.Zero);
        }

        public IntPtr ArrayPointer { get; }

        public void Dispose()
        {
            foreach (var ptr in _allocations) Marshal.FreeHGlobal(ptr);
        }
    }

    private const short PosixSpawnSetPgroup = 0x0002;
    private const short PosixSpawnSetSigDef = 0x0004;
    private const short PosixSpawnSetSigMask = 0x0008;
    private const short PosixSpawnStartSuspended = 0x0080;
    private const short PosixSpawnCloexecDefault = 0x4000;
    private const int Sigkill = 9;
    private const int Sigcont = 19;
    private const int Eintr = 4;
    private const int PipeCloseOnExec = 0x0010;

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_spawn(
        out int pid,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ref IntPtr fileActions,
        ref IntPtr attrp,
        IntPtr argv,
        IntPtr envp);

    [DllImport("libc")]
    private static extern int posix_spawn_file_actions_init(ref IntPtr fileActions);

    [DllImport("libc")]
    private static extern int posix_spawn_file_actions_destroy(ref IntPtr fileActions);

    [DllImport("libc")]
    private static extern int posix_spawn_file_actions_adddup2(ref IntPtr fileActions, int fd, int newFd);

    [DllImport("libc")]
    private static extern int posix_spawn_file_actions_addchdir_np(
        ref IntPtr fileActions,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("libc")]
    private static extern int posix_spawnattr_init(ref IntPtr attr);

    [DllImport("libc")]
    private static extern int posix_spawnattr_destroy(ref IntPtr attr);

    [DllImport("libc")]
    private static extern int posix_spawnattr_setflags(ref IntPtr attr, short flags);

    [DllImport("libc")]
    private static extern int posix_spawnattr_setpgroup(ref IntPtr attr, int pgroup);

    [DllImport("libc")]
    private static extern int posix_spawnattr_setsigdefault(ref IntPtr attr, ref uint sigset);

    [DllImport("libc")]
    private static extern int posix_spawnattr_setsigmask(ref IntPtr attr, ref uint sigset);

    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Pipe", SetLastError = true)]
    private static extern int SystemNativePipe([Out] int[] descriptors, int flags);

    [DllImport("libc")]
    private static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    [DllImport("libc", SetLastError = true)]
    private static extern int waitpid(int pid, out int status, int options);

    [DllImport("libc")]
    private static extern IntPtr strerror(int errnum);
}
