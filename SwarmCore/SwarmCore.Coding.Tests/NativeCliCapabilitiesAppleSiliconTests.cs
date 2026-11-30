using SwarmCore.Coding.Native;
using SwarmCore.Testing;
using Xunit;

namespace SwarmCore.Coding.Tests;

/// <summary>
/// An Intel-only Mach-O is refused by the shared launcher with <see cref="PlatformNotSupportedException"/>; the
/// capability probe must treat that as "flag not supported", not let it escape to the caller.
/// </summary>
public sealed class NativeCliCapabilitiesAppleSiliconTests
{
    private static string WriteExecutable(string directory, string name, byte[] content)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, content);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    // MH_MAGIC_64 (little-endian) followed by CPU_TYPE_X86_64.
    private static readonly byte[] X86MachO = [0xCF, 0xFA, 0xED, 0xFE, 0x07, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0, 0, 0];

    [AppleSiliconFact]
    public void An_intel_only_macho_is_reported_unsupported_instead_of_throwing()
    {
        var directory = Directory.CreateTempSubdirectory("native-cli-x86-").FullName;
        try
        {
            var x86 = WriteExecutable(directory, "cli-x86", X86MachO);
            var script = WriteExecutable(directory, "cli-script", "#!/bin/sh\necho '--restricted'\n"u8.ToArray());

            Assert.False(NativeCliCapabilities.Supports(x86, "--restricted"));
            // A working POSIX script candidate is still probed normally after the x86 one fails.
            Assert.True(NativeCliCapabilities.Supports(script, "--restricted"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// A CLI that never answers <c>--help</c> makes the probe wait out its timeout, kill the child, and give up with
    /// "not supported" — abandoning its own stdout/stderr reads without awaiting them. Those reads were started
    /// against the pipes the probe's own "using" disposes on its way out, so the kill races that disposal: a read
    /// that loses faults later, after the probe already returned, and with nothing left awaiting it the fault used
    /// to reach the process as an unobserved task exception instead of staying inside this call.
    /// </summary>
    [PosixFact]
    public void A_cli_that_never_exits_never_leaves_an_unobserved_task_exception()
    {
        var directory = Directory.CreateTempSubdirectory("native-cli-hang-").FullName;
        try
        {
            // Chatty, not silent: a read loop that never completes a chunk can't lose a race to a disposal
            // that happens between chunks, so the child keeps writing for as long as it lives.
            var script = WriteExecutable(directory, "cli-hang",
                "#!/bin/sh\nwhile true; do printf 'chatter-chatter-chatter'; done\n"u8.ToArray());

            Exception? unobserved = null;
            void OnUnobserved(object? _, UnobservedTaskExceptionEventArgs e)
            {
                unobserved = e.Exception.Flatten().InnerException;
                e.SetObserved();
            }
            TaskScheduler.UnobservedTaskException += OnUnobserved;
            try
            {
                // The race is timing-dependent (it depends on exactly when the kill's effect and the probe's own
                // stream disposal land relative to the read loop), so repeat several short-timeout attempts.
                for (var attempt = 0; attempt < 15 && unobserved is null; attempt++)
                {
                    NativeCliCapabilities.Reset();
                    NativeCliCapabilities.ProbeTimeoutOverride = TimeSpan.FromMilliseconds(5 + attempt % 7);
                    Assert.False(NativeCliCapabilities.Supports(script, "--restricted"));
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                    GC.WaitForPendingFinalizers();
                }
            }
            finally
            {
                NativeCliCapabilities.ProbeTimeoutOverride = null;
                TaskScheduler.UnobservedTaskException -= OnUnobserved;
            }
            Assert.Null(unobserved);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
