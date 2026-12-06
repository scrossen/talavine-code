using System.Threading.Channels;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Native;

namespace SwarmCore.Coding.Tests;

public sealed class NativeProcessHeartbeatMonitorTests
{
    [Fact]
    public void ParseUnixPsOutput_walks_descendant_tree_and_selects_deepest_active_subprocess()
    {
        const string psOutput = """
            41547 21561 19:08 0:14.22 /Users/dev/.gemini/bin/agy --output-format stream-json
            55215 41547 10:40 0:00.12 bash scripts/release-install-macos.sh talavine
            68055 55215 04:46 0:00.08 bash Installer/macOS/sign-and-notarize.sh /repo/Talavine.app com.SwarmMarshal.SwarmMarshal
            74908 68055 02:34 0:03.40 /Applications/Xcode.app/Contents/Developer/usr/bin/notarytool submit /tmp/Talavine-notary.zip --password super-secret --wait
            99999     1 01:00 0:00.50 /usr/bin/unrelated --secret nope
            """;

        var snapshot = NativeProcessHeartbeatMonitor.ParseUnixPsOutput(psOutput, rootPid: 41547);

        Assert.NotNull(snapshot);
        Assert.True(snapshot!.RootAlive);
        Assert.Equal(3, snapshot.Descendants.Count);
        Assert.DoesNotContain(snapshot.Descendants, d => d.Pid == 99999);

        var active = NativeProcessHeartbeatMonitor.SelectActiveDescendant(snapshot.Descendants, 41547);
        Assert.NotNull(active);
        Assert.Equal(74908, active!.Pid);

        var label = NativeProcessHeartbeatMonitor.SummarizeCommand(active.CommandLine);
        Assert.Equal("notarytool submit", label);
        Assert.DoesNotContain("super-secret", label);
        Assert.DoesNotContain("Talavine-notary.zip", label);
    }

    [Theory]
    [InlineData("bash scripts/release-install-macos.sh talavine", "release-install-macos.sh")]
    [InlineData("xcrun notarytool submit /tmp/x.zip --keychain-profile my-prof --wait", "notarytool submit")]
    [InlineData("/repo/.dotnet/dotnet /repo/.dotnet/sdk/11.0.100/MSBuild.dll /nodemode:1", "MSBuild")]
    [InlineData("/repo/.dotnet/dotnet /repo/.dotnet/sdk/11.0.100/dotnet.dll build Talavine.App.csproj", "dotnet build")]
    [InlineData("/usr/bin/codesign --force --options runtime --sign \"Developer ID\" /tmp/App.app", "codesign")]
    [InlineData("python3 Installer/macOS/prepare-local-ready-to-run.py /tmp/App.app", "prepare-local-ready-to-run.py")]
    [InlineData("git fetch origin --prune", "git fetch")]
    public void SummarizeCommand_extracts_clean_secret_free_labels(string rawCommand, string expected)
    {
        Assert.Equal(expected, NativeProcessHeartbeatMonitor.SummarizeCommand(rawCommand));
    }

    [Fact]
    public async Task ProbeOnceAsync_emits_thinking_heartbeat_only_after_quiet_threshold_and_tracks_cpu_and_stalls()
    {
        var channel = Channel.CreateUnbounded<TurnEvent>();
        var now = new DateTimeOffset(2026, 12, 3, 6, 0, 0, TimeSpan.Zero);
        var snapshot = new NativeProcessTreeSnapshot(
            RootAlive: true,
            RootCpuTime: TimeSpan.FromSeconds(5),
            Descendants:
            [
                new NativeProcessNode(55215, 41547, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(2), "bash scripts/release-install-macos.sh talavine"),
                new NativeProcessNode(74908, 55215, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(154), "/Applications/Xcode.app/Contents/Developer/usr/bin/notarytool submit /tmp/x.zip --wait"),
            ]);
        var probe = new FakeProbe(() => snapshot);

        using var monitor = new NativeProcessHeartbeatMonitor(
            rootPid: 41547,
            turnId: "turn-1",
            writer: channel.Writer,
            probe: probe,
            parentCt: CancellationToken.None,
            quietThreshold: TimeSpan.FromSeconds(10),
            probeInterval: TimeSpan.FromHours(1), // driven manually via ProbeOnceAsync
            stallWarningThreshold: TimeSpan.FromMinutes(5),
            clock: () => now);

        // Before quiet threshold: no heartbeat emitted.
        now = now.AddSeconds(5);
        Assert.Null(await monitor.ProbeOnceAsync(CancellationToken.None));
        Assert.False(channel.Reader.TryRead(out _));

        // After quiet threshold: emits Thinking with the active subprocess.
        now = now.AddSeconds(10);
        var first = await monitor.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal("Still working · running notarytool submit (2m 34s) — process alive", first);
        Assert.True(channel.Reader.TryRead(out var evt1));
        Assert.Equal(first, Assert.IsType<Thinking>(evt1).Summary);

        // When CPU advances on the next check, reports CPU active.
        now = now.AddSeconds(10);
        snapshot = snapshot with
        {
            Descendants =
            [
                new NativeProcessNode(55215, 41547, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(2), "bash scripts/release-install-macos.sh talavine"),
                new NativeProcessNode(74908, 55215, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(164), "/Applications/Xcode.app/Contents/Developer/usr/bin/notarytool submit /tmp/x.zip --wait"),
            ],
        };
        var second = await monitor.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal("Still working · running notarytool submit (2m 44s) — CPU active", second);
        Assert.True(channel.Reader.TryRead(out _));

        // Real CLI stdout activity resets the quiet window.
        monitor.RecordActivity();
        now = now.AddSeconds(5);
        Assert.Null(await monitor.ProbeOnceAsync(CancellationToken.None));

        // Long quiet period with no child processes and no CPU change warns clearly.
        snapshot = new NativeProcessTreeSnapshot(RootAlive: true, RootCpuTime: TimeSpan.FromSeconds(5), Descendants: []);
        now = now.AddMinutes(6);
        var stalled = await monitor.ProbeOnceAsync(CancellationToken.None);
        Assert.NotNull(stalled);
        Assert.Contains("No output or CPU activity", stalled);
        Assert.Contains("may be stalled", stalled);
    }

    private sealed class FakeProbe(Func<NativeProcessTreeSnapshot?> next) : INativeProcessTreeProbe
    {
        public Task<NativeProcessTreeSnapshot?> CaptureAsync(int rootPid, CancellationToken ct) => Task.FromResult(next());
    }
}
