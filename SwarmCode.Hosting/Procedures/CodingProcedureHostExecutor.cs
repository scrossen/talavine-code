using System.Diagnostics;
using System.Text;
using SwarmCore.Abstractions.Security;
using SwarmCore.Coding.Procedures;

namespace SwarmCode.Hosting.Procedures;

/// <summary>
/// Host-owned, workspace-confined subprocess executor for <see cref="CodingLearnedProcedureService"/>.
/// Runs one verified command step with rolling-tail output capture, credential scrubbing,
/// exact exit-code propagation, stdin EOF, cooperative timeout, and clean process-tree teardown.
/// </summary>
public static class CodingProcedureHostExecutor
{
    private const int MaxTailChars = 16_384;
    private static readonly TimeSpan DrainGracePeriod = TimeSpan.FromSeconds(2);

    public static async Task<CodingProcedureStepOutcome> ExecuteAsync(
        CodingProcedureStepSpec resolvedStep,
        string resolvedWorkingDirectory,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var process = TryStartShell(resolvedStep.Command, resolvedWorkingDirectory, out var startError);
        if (process is null)
        {
            sw.Stop();
            var msg = startError ?? "Failed to start shell process.";
            return new CodingProcedureStepOutcome(
                resolvedStep.Command, resolvedStep.WorkingDirectory, -1, false, msg, sw.Elapsed, false, msg);
        }

        using var ownedProcess = process;
        try { ownedProcess.StandardInput.Close(); } catch (Exception) { }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(resolvedStep.TimeoutSeconds, 5, 600));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var stdoutBuf = new RollingTailBuffer(MaxTailChars);
        var stderrBuf = new RollingTailBuffer(MaxTailChars);
        var stdoutTask = DrainRollingTailAsync(ownedProcess.StandardOutput, stdoutBuf, timeoutCts.Token);
        var stderrTask = DrainRollingTailAsync(ownedProcess.StandardError, stderrBuf, timeoutCts.Token);

        try
        {
            await ownedProcess.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            await AwaitDrainWithGraceAsync(stdoutTask, stderrTask, timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();

            var combined = CombineAndScrub(stdoutBuf.Snapshot(), stderrBuf.Snapshot());
            var passed = ownedProcess.ExitCode == resolvedStep.ExpectedExitCode;
            return new CodingProcedureStepOutcome(
                resolvedStep.Command,
                resolvedStep.WorkingDirectory,
                ownedProcess.ExitCode,
                TimedOut: false,
                OutputSnippet: combined,
                Elapsed: sw.Elapsed,
                Passed: passed,
                FailureMessage: passed ? null : $"Exited with code {ownedProcess.ExitCode}.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKillTree(ownedProcess);
            await SuppressDrainAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            sw.Stop();
            var partial = CombineAndScrub(stdoutBuf.Snapshot(), stderrBuf.Snapshot());
            var snippet = string.IsNullOrWhiteSpace(partial)
                ? $"Timed out after {resolvedStep.TimeoutSeconds}s."
                : $"Timed out after {resolvedStep.TimeoutSeconds}s.\n{partial}";
            return new CodingProcedureStepOutcome(
                resolvedStep.Command,
                resolvedStep.WorkingDirectory,
                -2,
                TimedOut: true,
                OutputSnippet: snippet,
                Elapsed: sw.Elapsed,
                Passed: false,
                FailureMessage: $"Timed out after {resolvedStep.TimeoutSeconds}s.");
        }
        catch (OperationCanceledException)
        {
            TryKillTree(ownedProcess);
            await SuppressDrainAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }
    }

    private static Process? TryStartShell(string command, string workingDirectory, out string? error)
    {
        error = null;
        var candidates = OperatingSystem.IsWindows()
            ? new[] { "pwsh", "powershell" }
            : new[] { "/bin/sh" };

        Exception? lastError = null;
        foreach (var shell in candidates)
        {
            var psi = BuildShellStartInfo(shell, command, workingDirectory);
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
            psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            var proc = new Process { StartInfo = psi };
            try
            {
                if (proc.Start()) return proc;
                proc.Dispose();
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                proc.Dispose();
                lastError = ex;
            }
            catch (Exception ex)
            {
                proc.Dispose();
                error = $"Could not start shell process: {ex.Message}";
                return null;
            }
        }

        error = lastError is not null
            ? $"Could not start shell process: {lastError.Message}"
            : "Failed to start shell process.";
        return null;
    }

    private static ProcessStartInfo BuildShellStartInfo(string shell, string command, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = shell,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (OperatingSystem.IsWindows())
        {
            psi.ArgumentList.Add("-NoLogo");
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            // Preserve both native $LASTEXITCODE and PowerShell cmdlet/unknown-command $? status,
            // force UTF-8 output, and use newlines so a trailing comment cannot swallow the epilogue.
            var wrapped =
                "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)\n" +
                "$global:LASTEXITCODE = 0\n" +
                $"{command}\n" +
                "$__ok = $?\n" +
                "if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE } " +
                "elseif (-not $__ok) { exit 1 } else { exit 0 }";
            psi.ArgumentList.Add(wrapped);
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }

        return psi;
    }

    private static async Task DrainRollingTailAsync(StreamReader reader, RollingTailBuffer buffer, CancellationToken ct)
    {
        var buf = new char[2048];
        while (true)
        {
            var read = await reader.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (read == 0) break;
            buffer.Append(buf.AsSpan(0, read));
        }
    }

    private static async Task AwaitDrainWithGraceAsync(Task stdoutTask, Task stderrTask, CancellationToken ct)
    {
        var both = Task.WhenAll(stdoutTask, stderrTask);
        using var graceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        graceCts.CancelAfter(DrainGracePeriod);
        try
        {
            await both.WaitAsync(graceCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A detached grandchild inherited stdout/stderr; return with the captured tail rather than hanging until full timeout.
            _ = both.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private static async Task SuppressDrainAsync(Task stdoutTask, Task stderrTask)
    {
        var both = Task.WhenAll(stdoutTask, stderrTask);
        try
        {
            await both.WaitAsync(TimeSpan.FromMilliseconds(350)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            _ = both.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private static string CombineAndScrub(string stdout, string stderr)
    {
        var raw = string.IsNullOrWhiteSpace(stderr)
            ? stdout.Trim()
            : string.IsNullOrWhiteSpace(stdout)
                ? stderr.Trim()
                : $"{stdout.Trim()}\n--- stderr ---\n{stderr.Trim()}";
        if (raw.Length > MaxTailChars) raw = raw[^MaxTailChars..];
        return CredentialPatterns.Scrub(raw, "[redacted]");
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception) { }
    }

    /// <summary>Thread-safe bounded rolling tail buffer retaining the most recent characters of a stream.</summary>
    private sealed class RollingTailBuffer(int capacity)
    {
        private readonly object _gate = new();
        private readonly char[] _ring = new char[capacity];
        private int _head;
        private int _count;

        public void Append(ReadOnlySpan<char> chars)
        {
            lock (_gate)
            {
                if (chars.Length >= capacity)
                {
                    chars[^capacity..].CopyTo(_ring);
                    _head = 0;
                    _count = capacity;
                    return;
                }

                var writePos = (_head + _count) % capacity;
                var firstChunk = Math.Min(chars.Length, capacity - writePos);
                chars[..firstChunk].CopyTo(_ring.AsSpan(writePos, firstChunk));
                var remaining = chars.Length - firstChunk;
                if (remaining > 0)
                    chars[firstChunk..].CopyTo(_ring.AsSpan(0, remaining));

                var total = _count + chars.Length;
                if (total > capacity)
                {
                    _head = (_head + (total - capacity)) % capacity;
                    _count = capacity;
                }
                else
                {
                    _count = total;
                }
            }
        }

        public string Snapshot()
        {
            lock (_gate)
            {
                if (_count == 0) return string.Empty;
                var result = new char[_count];
                var first = Math.Min(_count, capacity - _head);
                Array.Copy(_ring, _head, result, 0, first);
                if (first < _count)
                    Array.Copy(_ring, 0, result, first, _count - first);
                return new string(result);
            }
        }
    }
}
