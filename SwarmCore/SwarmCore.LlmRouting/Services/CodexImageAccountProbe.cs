using System.Diagnostics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using SwarmCore.Abstractions.LlmRouting;
using SwarmCore.LlmRouting.Providers;

namespace SwarmCore.LlmRouting.Services;

/// <summary>
/// Bounded identity-only use of an already signed-in official CLI. The host supplies current profile/route
/// authority and an owned prepared working directory. No thread, model, MCP, resource or tool RPC is sent.
/// Normal CLI authentication recovery may update its opaque credentials; this code never reads them.
/// </summary>
public sealed class CodexImageAccountProbe(ISubscriptionCliProcessRunner runner)
{
    private readonly string _executableHash = CodexImageJobLaunchPolicy.QualifiedExecutableSha256;
    private readonly Action _machinePolicy = ProbeFiles.RequireMachinePolicy;
    internal CodexImageAccountProbe(ISubscriptionCliProcessRunner runner, string fixtureExecutableHash, Action fixtureMachinePolicy)
        : this(runner) { _executableHash = fixtureExecutableHash; _machinePolicy = fixtureMachinePolicy; }

    public async Task<CodexImageAccountFacts> InspectAsync(string executable, string cliHome, string ownedDirectory,
        Func<CancellationToken, Task> requireCurrentAuthority, Action requireLocalAuthority, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(requireCurrentAuthority); ArgumentNullException.ThrowIfNull(requireLocalAuthority);
        ct.ThrowIfCancellationRequested();
        requireLocalAuthority();
        await requireCurrentAuthority(ct).ConfigureAwait(false);
        using var files = await Task.Run(() => ProbeFiles.Acquire(executable, cliHome, ownedDirectory, _executableHash, _machinePolicy), ct).ConfigureAwait(false);
        var os = new Dictionary<string, string?>();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "ProgramFiles", "ProgramFiles(x86)", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE" })
            os[name] = Environment.GetEnvironmentVariable(name);
        os["ProgramData"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var environment = CodexImageJobLaunchPolicy.EnvironmentSnapshot(cliHome, ownedDirectory, os);
        var protocol = SubscriptionCliImageHostProtocol.Inspect(requireCurrentAuthority);
        var request = new SubscriptionCliProcessRequest(executable,
            CodexImageJobLaunchPolicy.Arguments(CodexImageJobLaunchMode.InspectAccount), null, ownedDirectory,
            TimeSpan.FromSeconds(60), ProviderName: SubscriptionCliCatalog.CodexCliProvider,
            Operation: SubscriptionCliProcessOperation.AccountMetadata, Priority: SubscriptionCliProcessPriority.Foreground)
        {
            ImageHostProtocol = protocol, ChildEnvironmentSnapshot = environment,
            ValidateFinalLaunch = info =>
            {
                ct.ThrowIfCancellationRequested();
                requireLocalAuthority();
                files.RequireCurrent();
                CodexImageJobLaunchPolicy.ValidatePreparedLaunch(info, executable, cliHome, ownedDirectory,
                    CodexImageJobLaunchMode.InspectAccount, environment);
            }
        };
        var result = await runner.RunAsync(request, ct).ConfigureAwait(false);
        await requireCurrentAuthority(ct).ConfigureAwait(false);
        files.RequireCurrent();
        requireLocalAuthority();
        if (result.ExitCode != 0 || result.OutputWasTruncated || !protocol.JoinAccepted || protocol.Account is not { } identity)
            throw new InvalidOperationException("The selected CLI account could not be checked. No model job was started.");
        ct.ThrowIfCancellationRequested();
        return new(identity, protocol.AccountPlanType);
    }

    // This is a narrowly scoped Windows qualification adapter, not a generic user-config loader.
    // A generation job additionally needs its controlled-home/config/cloud/MCP admission and output adapter.
    internal sealed class ProbeFiles : IDisposable
    {
        private readonly List<(FileStream File, string Path)> _handles = new();
        private readonly Dictionary<string, SafeFileHandle> _directories = new(StringComparer.OrdinalIgnoreCase);
        private readonly string _home, _working;
        private readonly Action _machinePolicy;
        private bool _disposed;
        private ProbeFiles(string home, string working, Action machinePolicy) { _home = home; _working = working; _machinePolicy = machinePolicy; }

        internal static ProbeFiles Acquire(string executable, string home, string working, string executableHash, Action machinePolicy)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("This account probe needs an equivalent platform admission adapter.");
            foreach (var path in new[] { executable, home, working })
                if (!Path.IsPathFullyQualified(path)) throw new UnauthorizedAccessException("Only exact host-resolved absolute CLI paths are admitted.");
            var lease = new ProbeFiles(Path.GetFullPath(home), Path.GetFullPath(working), machinePolicy);
            try
            {
                lease.RequireCurrent();
                foreach (var path in new[] { home, working, Path.GetDirectoryName(executable)! }) lease.HoldAncestors(path);
                var binary = lease.Hold(executable);
                if (Convert.ToHexStringLower(SHA256.HashData(binary)) != executableHash)
                    throw new UnauthorizedAccessException("The installed CLI differs from the qualified executable.");
                // Merely hold the existing non-secret user configuration. Do not copy/hash/read arbitrary values.
                if (File.Exists(Path.Combine(home, "config.toml"))) lease.Hold(Path.Combine(home, "config.toml"));
                else throw new UnauthorizedAccessException("The canonical CLI has no existing configuration to hold during this probe.");
                foreach (var config in new[] { Path.Combine(working, "config.toml"), Path.Combine(working, ".codex", "config.toml") })
                {
                    var handle = lease.Hold(config);
                    if (handle.Length != 0) throw new UnauthorizedAccessException("The owned account-probe project configuration must be empty.");
                }
                lease.RequireCurrent();
                return lease;
            }
            catch { lease.Dispose(); throw; }
        }

        internal void RequireCurrent()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            RejectLinks(_home); RejectLinks(_working);
            var auth = Path.Combine(_home, "auth.json");
            if (File.Exists(auth)) RejectLinks(auth); // Opaque keyring/file choice belongs to the existing CLI. Never open/hash/copy auth bytes.
            foreach (var (file, path) in _handles) RequireHandle(file.SafeFileHandle, path, directory: false);
            foreach (var (path, handle) in _directories) RequireHandle(handle, path, directory: true);
            _machinePolicy();
        }

        internal void RequireControlledConfiguration()
        {
            RequireCurrent();
            var expected = Encoding.UTF8.GetBytes(CodexImageJobLaunchPolicy.Configuration);
            var config = _handles.Single(x => Path.GetFullPath(x.Path).Equals(Path.Combine(_home, "config.toml"), StringComparison.OrdinalIgnoreCase)).File;
            if (config.Length != expected.Length) throw new UnauthorizedAccessException("The controlled CLI configuration changed.");
            var actual = new byte[expected.Length]; config.Position = 0; config.ReadExactly(actual); config.Position = 0;
            if (!actual.AsSpan().SequenceEqual(expected)) throw new UnauthorizedAccessException("The controlled CLI configuration changed.");
        }

        internal void HoldOwnedDirectory(string path) { RequireCurrent(); HoldAncestors(path); RequireCurrent(); }

        internal static void RequireMachinePolicy()
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            foreach (var file in new[] { "config.toml", "requirements.toml" })
                if (File.Exists(Path.Combine(programData, "OpenAI", "Codex", file)))
                    throw new UnauthorizedAccessException("This machine has additional CLI policy that needs qualification before this probe.");
            using var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\OpenAI\Codex", writable: false);
            if (policy?.GetValueNames().Length > 0)
                throw new UnauthorizedAccessException("This machine has additional managed CLI policy that needs qualification.");
        }

        private FileStream Hold(string path)
        {
            HoldAncestors(Path.GetDirectoryName(Path.GetFullPath(path))!);
            RejectLinks(path);
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try { RequireHandle(stream.SafeFileHandle, path, directory: false); _handles.Add((stream, path)); return stream; }
            catch { stream.Dispose(); throw; }
        }
        private void HoldAncestors(string path)
        {
            for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                if (_directories.ContainsKey(current)) continue;
                RejectLinks(current);
                var handle = CreateFileW(current, 0x80, 3, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
                if (handle.IsInvalid) { handle.Dispose(); throw new IOException("The account-probe directory could not be held."); }
                try { RequireHandle(handle, current, directory: true); _directories.Add(current, handle); }
                catch { handle.Dispose(); throw; }
            }
        }
        private static void RequireHandle(SafeFileHandle handle, string expected, bool directory)
        {
            var name = new StringBuilder(32768); var length = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, 0);
            if (length is 0 || length >= name.Capacity || !GetFileInformationByHandle(handle, out var info)
                || (info.Attributes & 0x400) != 0 || directory && (info.Attributes & 0x10) == 0
                || !directory && (info.Links != 1 || (info.Attributes & 0x10) != 0))
                throw new UnauthorizedAccessException("The account-probe file has no exact regular handle identity.");
            var actual = name.ToString();
            if (actual.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) actual = @"\\" + actual[8..];
            else if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual[4..];
            if (!Path.GetFullPath(actual).Equals(Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("The account-probe file or its parent changed location.");
        }
        private static void RejectLinks(string path)
        {
            for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new UnauthorizedAccessException("The exact CLI admission cannot cross filesystem links.");
        }
        public void Dispose()
        {
            if (_disposed) return; _disposed = true;
            foreach (var (handle, _) in _handles.AsEnumerable().Reverse()) handle.Dispose();
            foreach (var handle in _directories.Values.Reverse()) handle.Dispose();
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Information
        {
            public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out Information info);
    }
}

public sealed record CodexImageAccountFacts(CodexImageAccountIdentity Identity, string? PlanType);
