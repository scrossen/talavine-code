using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace SwarmCore.Abstractions.Processes;

/// <summary>One synchronous Windows pseudoconsole with independent pipe workers and an atomically assigned job.</summary>
public sealed class WindowsPseudoConsole : IDisposable
{
    private readonly object _gate = new();
    private readonly Channel<Input> _input = Channel.CreateBounded<Input>(new BoundedChannelOptions(16) { SingleReader = true });
    private readonly SafeFileHandle _thread;
    private readonly ChildProcessLifetimeContainment _containment;
    private readonly Task _writer, _reader;
    private nint _console;
    private bool _closing;
    public bool OutputIncomplete { get; private set; }
    public Process Process { get; }
    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)
        && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    private sealed record Input(byte[] Bytes, CancellationToken Cancellation, TaskCompletionSource Written);

    private WindowsPseudoConsole(nint console, Process process, SafeFileHandle thread, ChildProcessLifetimeContainment containment,
        FileStream input, Task reader)
    {
        (_console, Process, _thread, _containment, _reader) = (console, process, thread, containment, reader);
        _writer = Task.Factory.StartNew(() => WriteInput(input), default, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public static void CheckSize(int columns, int rows)
    {
        if (columns is < 2 or > 500 || rows is < 2 or > 300)
            throw new ArgumentOutOfRangeException(nameof(columns), "Terminal size must be 2–500 columns by 2–300 rows.");
    }

    public static WindowsPseudoConsole CreateSuspended(ProcessStartInfo start, string workloadKey, int columns, int rows,
        Action<byte[], int> output, ILogger? logger = null)
    {
        if (!IsSupported)
            throw new PlatformNotSupportedException("Interactive terminals require Windows x64 with pseudoconsole support.");
        CheckSize(columns, rows);
        if (!Path.IsPathFullyQualified(start.FileName) || !Path.IsPathFullyQualified(start.WorkingDirectory))
            throw new ArgumentException("The executable and working folder must have absolute paths.");
        var workload = ChildProcessLifetimeContainment.NormalizeWorkloadKey(workloadKey);
        var job = ChildProcessLifetimeContainment.CreateKillOnCloseJob();
        nint console = 0;
        FileStream? input = null, read = null;
        SafeFileHandle? thread = null;
        Process? process = null;
        ChildProcessLifetimeContainment? containment = null;
        Task? reader = null;
        try
        {
            Check(CreatePipe(out var inputRead, out var inputWrite, 0, 0));
            using var serverInput = inputRead;
            input = new FileStream(inputWrite, FileAccess.Write, 1, false);
            Check(CreatePipe(out var outputRead, out var outputWrite, 0, 0));
            using var serverOutput = outputWrite;
            read = new FileStream(outputRead, FileAccess.Read, 1, false);
            var stream = read;
            // Drain even during failed creation and ClosePseudoConsole. Closing HPCON can synchronously emit final output.
            reader = Task.Factory.StartNew(() =>
            {
                using (stream)
                {
                    var bytes = new byte[8192];
                    int count;
                    while ((count = stream.Read(bytes)) != 0) output(bytes, count);
                }
            }, default, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Marshal.ThrowExceptionForHR(CreatePseudoConsole(Size(columns, rows), serverInput, serverOutput, 0, out console));
            var child = WindowsSuspendedProcess.Create(job, start, console);
            using var processHandle = new SafeFileHandle(child.Process, true);
            thread = new SafeFileHandle(child.Thread, true);
            process = Process.GetProcessById(child.ProcessId);
            containment = ChildProcessLifetimeContainment.Register(process, workload, job, logger, start.FileName);
            return new WindowsPseudoConsole(console, process, thread, containment, input, reader);
        }
        catch
        {
            containment?.Dispose();
            job.Dispose();
            process?.Dispose();
            thread?.Dispose();
            input?.Dispose();
            if (console != 0) ClosePseudoConsole(console);
            if (reader is not null) reader.GetAwaiter().GetResult();
            else read?.Dispose();
            throw;
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing || _thread.IsClosed, this);
            Check(WindowsSuspendedProcess.ResumeThread(_thread) != uint.MaxValue);
            _thread.Dispose();
        }
    }

    public Task WriteAsync(byte[] bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (bytes.Length is 0 or > 16384) throw new ArgumentOutOfRangeException(nameof(bytes));
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_input.Writer.TryWrite(new(bytes.ToArray(), ct, written)))
            throw new InvalidOperationException("Terminal input is full or this session has closed.");
        return written.Task;
    }

    private void WriteInput(FileStream stream)
    {
        using (stream)
        {
            try
            {
                while (_input.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                    while (_input.Reader.TryRead(out var input))
                    {
                        if (input.Cancellation.IsCancellationRequested) { input.Written.TrySetCanceled(input.Cancellation); continue; }
                        try { stream.Write(input.Bytes); input.Written.TrySetResult(); }
                        catch (IOException ex) { input.Written.TrySetException(ex); return; }
                    }
            }
            finally
            {
                _input.Writer.TryComplete();
                while (_input.Reader.TryRead(out var remaining))
                    remaining.Written.TrySetException(new InvalidOperationException("The terminal closed before accepting input."));
            }
        }
    }

    public void Resize(int columns, int rows)
    {
        CheckSize(columns, rows);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            Marshal.ThrowExceptionForHR(ResizePseudoConsole(_console, Size(columns, rows)));
        }
    }

    public void Dispose()
    {
        nint console;
        lock (_gate)
        {
            console = _console;
            if (console == 0) return;
            _closing = true;
            _input.Writer.TryComplete();
            // If termination or verification fails, all handles stay owned and a later attempt can retry.
            _containment.Dispose();
            _console = 0;
        }
        _thread.Dispose();
        ClosePseudoConsole(console);
        try { Task.WhenAll(_reader, _writer).GetAwaiter().GetResult(); }
        catch (Exception) { OutputIncomplete = true; }
        finally { Process.Dispose(); }
    }

    private static int Size(int columns, int rows) => columns | (rows << 16); // COORD, two 16-bit values
    private static void Check(bool success) { if (!success) throw new Win32Exception(Marshal.GetLastWin32Error()); }

    [DllImport("kernel32", SetLastError = true)] private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint attributes, int size);
    [DllImport("kernel32")] private static extern int CreatePseudoConsole(int size, SafeFileHandle input, SafeFileHandle output, int flags, out nint console);
    [DllImport("kernel32")] private static extern int ResizePseudoConsole(nint console, int size);
    [DllImport("kernel32")] private static extern void ClosePseudoConsole(nint console);
}
