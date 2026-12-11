using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using SwarmCore.Agent.Runtime;

namespace SwarmCore.Coding.Native;

public sealed record NativeProcessNode(
    int Pid,
    int ParentPid,
    TimeSpan CpuTime,
    TimeSpan Elapsed,
    string CommandLine);

public sealed record NativeProcessTreeSnapshot(
    bool RootAlive,
    TimeSpan RootCpuTime,
    IReadOnlyList<NativeProcessNode> Descendants);

public interface INativeProcessTreeProbe
{
    Task<NativeProcessTreeSnapshot?> CaptureAsync(int rootPid, CancellationToken ct);
}

/// <summary>
/// Periodically inspects a running native CLI worker's OS process tree whenever the CLI's stdout
/// stream has been quiet (for example during a long build, signing pass, or Apple notarization wait)
/// and emits concise, secret-free <see cref="Thinking"/> heartbeat events so the UI can show that
/// work is still alive and what step is currently running.
/// </summary>
public sealed partial class NativeProcessHeartbeatMonitor : IDisposable
{
    public static readonly TimeSpan DefaultQuietThreshold = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultProbeInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultStallWarningThreshold = TimeSpan.FromMinutes(5);

    private static readonly HashSet<string> WrapperExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "dash", "fish", "cmd", "cmd.exe", "pwsh", "pwsh.exe",
        "powershell", "powershell.exe", "env", "xcrun", "sudo", "nohup", "timeout",
    };

    private static readonly HashSet<string> TrivialLeafExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "sleep", "cat", "tee", "head", "tail", "tr", "sed", "awk", "cut", "wc", "sort", "uniq", "xargs", "true", "false",
    };

    private static readonly HashSet<string> SubcommandTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "dotnet", "git", "notarytool", "stapler", "npm", "npx", "pnpm", "yarn", "bun",
        "cargo", "rustup", "docker", "kubectl", "helm", "brew", "uv", "pip", "pip3",
        "az", "gh", "aws", "gcloud", "xcodebuild", "altool", "spctl", "security", "agvtool",
    };

    private static readonly HashSet<string> ScriptInterpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "dash", "pwsh", "pwsh.exe", "powershell", "powershell.exe",
        "python", "python3", "node", "ruby", "perl", "osascript",
    };

    private readonly int _rootPid;
    private readonly string _turnId;
    private readonly ChannelWriter<TurnEvent> _writer;
    private readonly INativeProcessTreeProbe _probe;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _quietThreshold;
    private readonly TimeSpan _probeInterval;
    private readonly TimeSpan _stallWarningThreshold;
    private readonly CancellationTokenSource _cts;
    private readonly Task _loop;

    private long _lastActivityUtcTicks;
    private TimeSpan? _previousTotalCpu;
    private string? _previousActiveLabel;
    private long _lastObservedProgressUtcTicks;
    private int _disposed;

    internal NativeProcessHeartbeatMonitor(
        int rootPid,
        string turnId,
        ChannelWriter<TurnEvent> writer,
        INativeProcessTreeProbe probe,
        CancellationToken parentCt,
        TimeSpan? quietThreshold = null,
        TimeSpan? probeInterval = null,
        TimeSpan? stallWarningThreshold = null,
        Func<DateTimeOffset>? clock = null)
    {
        _rootPid = rootPid;
        _turnId = turnId;
        _writer = writer;
        _probe = probe;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _quietThreshold = quietThreshold ?? DefaultQuietThreshold;
        _probeInterval = probeInterval ?? DefaultProbeInterval;
        _stallWarningThreshold = stallWarningThreshold ?? DefaultStallWarningThreshold;
        var now = _clock().UtcTicks;
        _lastActivityUtcTicks = now;
        _lastObservedProgressUtcTicks = now;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
        _loop = Task.Run(() => RunLoopAsync(_cts.Token), CancellationToken.None);
    }

    public static NativeProcessHeartbeatMonitor? Start(
        Process? diagnosticsProcess,
        string turnId,
        ChannelWriter<TurnEvent> writer,
        CancellationToken ct)
    {
        if (diagnosticsProcess is null) return null;
        int pid;
        try
        {
            if (diagnosticsProcess.HasExited) return null;
            pid = diagnosticsProcess.Id;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        if (pid <= 0) return null;

        INativeProcessTreeProbe probe = OperatingSystem.IsWindows()
            ? new WindowsProcessTreeProbe()
            : new UnixProcessTreeProbe();
        return new NativeProcessHeartbeatMonitor(pid, turnId, writer, probe, ct);
    }

    public void RecordActivity()
    {
        var now = _clock().UtcTicks;
        Interlocked.Exchange(ref _lastActivityUtcTicks, now);
        Interlocked.Exchange(ref _lastObservedProgressUtcTicks, now);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(_probeInterval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await ProbeOnceAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal teardown when the CLI exits or the turn is cancelled.
        }
        catch
        {
            // Heartbeat monitoring is strictly best-effort and must never fail a turn.
        }
    }

    internal async Task<string?> ProbeOnceAsync(CancellationToken ct)
    {
        var now = _clock();
        var lastActivity = new DateTimeOffset(Interlocked.Read(ref _lastActivityUtcTicks), TimeSpan.Zero);
        var quietFor = now - lastActivity;
        if (quietFor < _quietThreshold) return null;

        NativeProcessTreeSnapshot? snapshot;
        try
        {
            snapshot = await _probe.CaptureAsync(_rootPid, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }

        if (snapshot is null || !snapshot.RootAlive) return null;

        var totalCpu = snapshot.RootCpuTime;
        foreach (var node in snapshot.Descendants)
            totalCpu += node.CpuTime;

        var active = SelectActiveDescendant(snapshot.Descendants, _rootPid);
        var activeLabel = active is null ? null : SummarizeCommand(active.CommandLine);
        var cpuAdvanced = _previousTotalCpu.HasValue && (totalCpu - _previousTotalCpu.Value) >= TimeSpan.FromMilliseconds(50);
        var stepChanged = activeLabel is not null && !string.Equals(activeLabel, _previousActiveLabel, StringComparison.Ordinal);

        if (cpuAdvanced || stepChanged)
            Interlocked.Exchange(ref _lastObservedProgressUtcTicks, now.UtcTicks);

        _previousTotalCpu = totalCpu;
        _previousActiveLabel = activeLabel;

        var lastProgress = new DateTimeOffset(Interlocked.Read(ref _lastObservedProgressUtcTicks), TimeSpan.Zero);
        var idleSinceProgress = now - lastProgress;
        var summary = FormatSummary(active, activeLabel, quietFor, cpuAdvanced, idleSinceProgress, _stallWarningThreshold);

        if (Volatile.Read(ref _disposed) == 0 && !ct.IsCancellationRequested)
            _writer.TryWrite(new Thinking(_turnId, summary));

        return summary;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { /* best effort */ }
        var completed = false;
        try { completed = _loop.Wait(TimeSpan.FromMilliseconds(250)); } catch { completed = _loop.IsCompleted; }
        if (completed)
        {
            _cts.Dispose();
        }
        else
        {
            _ = _loop.ContinueWith(_ =>
            {
                try { _cts.Dispose(); } catch { /* best effort */ }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    internal static NativeProcessNode? SelectActiveDescendant(IReadOnlyList<NativeProcessNode> descendants, int rootPid)
    {
        if (descendants.Count == 0) return null;

        var depthByPid = new Dictionary<int, int> { [rootPid] = 0 };
        var byPid = new Dictionary<int, NativeProcessNode>();
        foreach (var node in descendants)
            byPid[node.Pid] = node;

        int ResolveDepth(int pid)
        {
            if (depthByPid.TryGetValue(pid, out var cached)) return cached;
            var chain = new List<int>();
            var current = pid;
            var depth = 1;
            while (byPid.TryGetValue(current, out var node) && !depthByPid.ContainsKey(current) && chain.Count < 32)
            {
                chain.Add(current);
                current = node.ParentPid;
                if (depthByPid.TryGetValue(current, out var baseDepth))
                {
                    depth = baseDepth + chain.Count;
                    break;
                }
            }
            for (var i = 0; i < chain.Count; i++)
                depthByPid[chain[i]] = Math.Max(1, depth - i);
            return depthByPid.GetValueOrDefault(pid, 1);
        }

        var parentPids = new HashSet<int>(descendants.Select(d => d.ParentPid));

        NativeProcessNode? best = null;
        var bestScore = int.MinValue;
        var bestCpu = TimeSpan.MinValue;
        var bestElapsed = TimeSpan.MinValue;

        foreach (var node in descendants)
        {
            var exe = ExtractExecutableBasename(node.CommandLine);
            if (string.IsNullOrEmpty(exe)) continue;
            var isLeaf = !parentPids.Contains(node.Pid);
            var isTrivial = TrivialLeafExecutables.Contains(exe);
            var isWrapper = WrapperExecutables.Contains(exe);
            var depth = ResolveDepth(node.Pid);

            var score = depth * 10
                + (isLeaf ? 25 : 0)
                - (isTrivial ? 80 : 0)
                - (isWrapper && !isLeaf ? 30 : 0);

            if (score > bestScore
                || (score == bestScore && node.CpuTime > bestCpu)
                || (score == bestScore && node.CpuTime == bestCpu && node.Elapsed > bestElapsed))
            {
                best = node;
                bestScore = score;
                bestCpu = node.CpuTime;
                bestElapsed = node.Elapsed;
            }
        }

        return best;
    }

    /// <summary>
    /// Converts a raw process command line into a concise, secret-free human label such as
    /// <c>notarytool submit</c>, <c>dotnet build</c>, <c>MSBuild</c>, or <c>release-install-macos.sh</c>.
    /// </summary>
    public static string SummarizeCommand(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return "background process";

        var tokens = TokenizeCommand(commandLine.Trim());
        if (tokens.Count == 0) return "background process";

        var index = 0;
        var exe = Path.GetFileName(StripQuotes(tokens[index]));
        if (string.IsNullOrWhiteSpace(exe)) return "background process";

        // Unwrap `xcrun <tool> ...` or `env ... <tool> ...`.
        if (exe.Equals("xcrun", StringComparison.OrdinalIgnoreCase))
        {
            index++;
            while (index < tokens.Count && tokens[index].StartsWith('-')) index++;
            if (index < tokens.Count)
            {
                exe = Path.GetFileName(StripQuotes(tokens[index]));
            }
        }
        else if (exe.Equals("env", StringComparison.OrdinalIgnoreCase))
        {
            index++;
            while (index < tokens.Count && (tokens[index].StartsWith('-') || tokens[index].Contains('='))) index++;
            if (index < tokens.Count)
            {
                exe = Path.GetFileName(StripQuotes(tokens[index]));
            }
        }

        // Script interpreters: surface the script filename (e.g. release-install-macos.sh), never arguments.
        if (ScriptInterpreters.Contains(exe))
        {
            var script = FindFirstScriptBasename(tokens, index + 1);
            return script ?? exe;
        }

        // Dotnet host invoking SDK driver or MSBuild directly.
        if (exe.Equals("dotnet", StringComparison.OrdinalIgnoreCase) || exe.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            for (var i = index + 1; i < tokens.Count; i++)
            {
                var t = StripQuotes(tokens[i]);
                if (t.StartsWith('-')) continue;
                var file = Path.GetFileName(t);
                if (file.Equals("MSBuild.dll", StringComparison.OrdinalIgnoreCase)) return "MSBuild";
                if (file.Equals("dotnet.dll", StringComparison.OrdinalIgnoreCase)) continue;
                if (SafeSubcommandRegex().IsMatch(t)) return $"dotnet {t}";
                break;
            }
            return "dotnet";
        }

        if (SubcommandTools.Contains(exe))
        {
            for (var i = index + 1; i < tokens.Count; i++)
            {
                var t = StripQuotes(tokens[i]);
                if (t.StartsWith('-')) continue;
                if (SafeSubcommandRegex().IsMatch(t))
                    return $"{exe} {t}";
                break;
            }
        }

        return exe;
    }

    internal static string FormatSummary(
        NativeProcessNode? active,
        string? activeLabel,
        TimeSpan quietFor,
        bool cpuAdvanced,
        TimeSpan idleSinceProgress,
        TimeSpan stallWarningThreshold)
    {
        if (active is not null && !string.IsNullOrWhiteSpace(activeLabel))
        {
            var duration = active.Elapsed >= TimeSpan.FromSeconds(1) ? active.Elapsed : quietFor;
            var signal = cpuAdvanced ? "CPU active" : "process alive";
            return $"Still working · running {activeLabel} ({FormatDuration(duration)}) — {signal}";
        }

        if (cpuAdvanced)
            return $"Still working · waiting on AI response (CPU active, {FormatDuration(quietFor)} since last update)";

        if (quietFor >= stallWarningThreshold && idleSinceProgress >= stallWarningThreshold)
            return $"No output or CPU activity for {FormatDuration(quietFor)} · process is alive but waiting or may be stalled";

        return $"Still working · waiting on AI response ({FormatDuration(quietFor)} since last update)";
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.FromSeconds(1)) return "1s";
        if (duration.TotalHours >= 1) return $"{(int)duration.TotalHours}h {duration.Minutes}m";
        if (duration.TotalMinutes >= 1) return $"{(int)duration.TotalMinutes}m {duration.Seconds}s";
        return $"{(int)duration.TotalSeconds}s";
    }

    internal static bool TryParsePsDuration(string raw, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var text = raw.Trim();
        var days = 0;
        var dash = text.IndexOf('-');
        if (dash > 0)
        {
            if (!int.TryParse(text[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out days))
                return false;
            text = text[(dash + 1)..];
        }

        var parts = text.Split(':');
        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                return false;
            result = TimeSpan.FromDays(days) + TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds);
            return true;
        }
        if (parts.Length == 3)
        {
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes)
                || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                return false;
            result = TimeSpan.FromDays(days) + TimeSpan.FromHours(hours) + TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds);
            return true;
        }
        return false;
    }

    internal static NativeProcessTreeSnapshot? ParseUnixPsOutput(string output, int rootPid)
    {
        var all = new List<NativeProcessNode>();
        var byPid = new Dictionary<int, NativeProcessNode>();
        var childrenByParent = new Dictionary<int, List<NativeProcessNode>>();

        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            var m = UnixPsLineRegex().Match(line);
            if (!m.Success) continue;

            if (!int.TryParse(m.Groups["pid"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)) continue;
            if (!int.TryParse(m.Groups["ppid"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ppid)) continue;
            TryParsePsDuration(m.Groups["etime"].Value, out var elapsed);
            TryParsePsDuration(m.Groups["time"].Value, out var cpu);
            var cmd = m.Groups["cmd"].Value.Trim();

            var node = new NativeProcessNode(pid, ppid, cpu, elapsed, cmd);
            all.Add(node);
            byPid[pid] = node;
            if (!childrenByParent.TryGetValue(ppid, out var list))
                childrenByParent[ppid] = list = [];
            list.Add(node);
        }

        if (!byPid.TryGetValue(rootPid, out var root))
            return new NativeProcessTreeSnapshot(false, TimeSpan.Zero, []);

        var descendants = new List<NativeProcessNode>();
        var visited = new HashSet<int> { rootPid };
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            if (!childrenByParent.TryGetValue(parent, out var children)) continue;
            foreach (var child in children)
            {
                if (!visited.Add(child.Pid)) continue;
                descendants.Add(child);
                queue.Enqueue(child.Pid);
            }
        }

        return new NativeProcessTreeSnapshot(true, root.CpuTime, descendants);
    }

    private static string ExtractExecutableBasename(string commandLine)
    {
        var tokens = TokenizeCommand(commandLine);
        if (tokens.Count == 0) return "";
        return Path.GetFileName(StripQuotes(tokens[0]));
    }

    private static string? FindFirstScriptBasename(List<string> tokens, int startIndex)
    {
        for (var i = startIndex; i < tokens.Count; i++)
        {
            var t = StripQuotes(tokens[i]);
            if (string.IsNullOrWhiteSpace(t) || t.StartsWith('-')) continue;
            var ext = Path.GetExtension(t);
            if (ext.Equals(".sh", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".ps1", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".py", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".js", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".mjs", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".cjs", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".ts", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".rb", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".csx", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFileName(t);
            }
        }
        return null;
    }

    /// <summary>
    /// Splits a command line while reconstructing common unquoted macOS paths containing spaces
    /// (for example <c>/Applications/Xcode.app/...</c> or <c>/Users/.../Application Support/...</c>)
    /// when the first token starts with <c>/</c>.
    /// </summary>
    private static List<string> TokenizeCommand(string commandLine)
    {
        var raw = new List<string>();
        var current = new System.Text.StringBuilder();
        char? quote = null;
        foreach (var ch in commandLine)
        {
            if (quote is not null)
            {
                if (ch == quote) quote = null;
                else current.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    raw.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.Length > 0) raw.Add(current.ToString());

        // Rejoin unquoted path tokens split on spaces (e.g. "/Users/foo/Library/Application" + "Support/...")
        // whenever a leading absolute path token continues into a subsequent slash-containing path segment.
        if (raw.Count >= 2 && raw[0].StartsWith('/'))
        {
            var merged = raw[0];
            var consumed = 1;
            while (consumed < raw.Count
                && !raw[consumed].StartsWith('-')
                && !raw[consumed].StartsWith('/')
                && (merged.EndsWith("Application", StringComparison.Ordinal) || raw[consumed].Contains('/')))
            {
                merged = merged + " " + raw[consumed];
                consumed++;
                if (merged.Contains(".app/Contents/", StringComparison.Ordinal)
                    && !merged.EndsWith("Application", StringComparison.Ordinal)
                    && !raw.ElementAtOrDefault(consumed)?.Contains('/') == true)
                {
                    break;
                }
            }
            if (consumed > 1)
            {
                var result = new List<string>(raw.Count - consumed + 1) { merged };
                for (var i = consumed; i < raw.Count; i++) result.Add(raw[i]);
                return result;
            }
        }

        return raw;
    }

    private static string StripQuotes(string token) => token.Trim('"', '\'');

    [GeneratedRegex(@"^(?<pid>\d+)\s+(?<ppid>\d+)\s+(?<etime>\S+)\s+(?<time>\S+)\s+(?<cmd>.+)$")]
    private static partial Regex UnixPsLineRegex();

    [GeneratedRegex(@"^[a-z][a-z0-9_-]{1,24}$")]
    private static partial Regex SafeSubcommandRegex();

    private sealed class UnixProcessTreeProbe : INativeProcessTreeProbe
    {
        public async Task<NativeProcessTreeSnapshot?> CaptureAsync(int rootPid, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

            var psi = new ProcessStartInfo
            {
                FileName = "/bin/ps",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-eo");
            psi.ArgumentList.Add("pid=,ppid=,etime=,time=,command=");

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            var outputTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errorTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                var output = await outputTask.ConfigureAwait(false);
                _ = await errorTask.ConfigureAwait(false);
                if (proc.ExitCode != 0) return null;
                return ParseUnixPsOutput(output, rootPid);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
                try { await Task.WhenAll(outputTask, errorTask).WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false); } catch { /* observed */ }
                if (ct.IsCancellationRequested) throw;
                return null;
            }
        }
    }

    private sealed class WindowsProcessTreeProbe : INativeProcessTreeProbe
    {
        private const uint Th32csSnapProcess = 0x00000002;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public nint th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Process32FirstW(nint hSnapshot, ref ProcessEntry32W lppe);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Process32NextW(nint hSnapshot, ref ProcessEntry32W lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(nint hObject);

        public Task<NativeProcessTreeSnapshot?> CaptureAsync(int rootPid, CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return Task.FromResult<NativeProcessTreeSnapshot?>(null);

            var childrenByParent = new Dictionary<int, List<(int Pid, string Exe)>>();
            var rootFound = false;

            var handle = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (handle == nint.Zero || handle == new nint(-1))
                return Task.FromResult<NativeProcessTreeSnapshot?>(null);

            try
            {
                var entry = new ProcessEntry32W { dwSize = (uint)Marshal.SizeOf<ProcessEntry32W>() };
                if (Process32FirstW(handle, ref entry))
                {
                    do
                    {
                        var pid = (int)entry.th32ProcessID;
                        var ppid = (int)entry.th32ParentProcessID;
                        if (pid == rootPid) rootFound = true;
                        if (!childrenByParent.TryGetValue(ppid, out var list))
                            childrenByParent[ppid] = list = [];
                        list.Add((pid, entry.szExeFile ?? ""));
                    }
                    while (Process32NextW(handle, ref entry));
                }
            }
            finally
            {
                CloseHandle(handle);
            }

            if (!rootFound)
                return Task.FromResult<NativeProcessTreeSnapshot?>(new NativeProcessTreeSnapshot(false, TimeSpan.Zero, []));

            var (rootCpu, _) = TryReadProcessMetrics(rootPid);
            var descendants = new List<NativeProcessNode>();
            var visited = new HashSet<int> { rootPid };
            var queue = new Queue<int>();
            queue.Enqueue(rootPid);
            while (queue.Count > 0)
            {
                var parent = queue.Dequeue();
                if (!childrenByParent.TryGetValue(parent, out var children)) continue;
                foreach (var (pid, exe) in children)
                {
                    if (!visited.Add(pid)) continue;
                    var (cpu, elapsed) = TryReadProcessMetrics(pid);
                    descendants.Add(new NativeProcessNode(pid, parent, cpu, elapsed, exe));
                    queue.Enqueue(pid);
                }
            }

            return Task.FromResult<NativeProcessTreeSnapshot?>(new NativeProcessTreeSnapshot(true, rootCpu, descendants));
        }

        private static (TimeSpan Cpu, TimeSpan Elapsed) TryReadProcessMetrics(int pid)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited) return (TimeSpan.Zero, TimeSpan.Zero);
                var cpu = p.TotalProcessorTime;
                var elapsed = DateTime.UtcNow - p.StartTime.ToUniversalTime();
                if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
                return (cpu, elapsed);
            }
            catch
            {
                return (TimeSpan.Zero, TimeSpan.Zero);
            }
        }
    }
}
