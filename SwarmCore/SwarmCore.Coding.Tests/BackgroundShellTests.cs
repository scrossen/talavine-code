using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SwarmCore.Agent.Abstractions;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Tools.BackgroundShell;
using SwarmCore.Missions;
using SwarmCore.Services.Abstractions;
using Xunit;

namespace SwarmCore.Coding.Tests;

public sealed class BackgroundShellTests : IDisposable
{
    private readonly string _root = SandboxPathResolver.ResolvePhysicalPath(Directory.CreateTempSubdirectory("bgshell-").FullName);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* a killed child may still hold a handle briefly */ }
    }

    private static BackgroundShellManager Manager(BackgroundShellOptions? options = null, ICredentialStore? credentials = null)
    {
        var o = options ?? new BackgroundShellOptions();
        return new BackgroundShellManager(() => o, () => credentials);
    }

    /// <summary>Platform-shell sleep without relying on PATH tools beyond the system directory.</summary>
    private static string Sleep(int seconds) => OperatingSystem.IsWindows()
        ? $"\"{Path.Combine(Environment.SystemDirectory, "PING.EXE")}\" -n {seconds + 1} 127.0.0.1 >nul"
        : $"sleep {seconds}";

    private static string Then => OperatingSystem.IsWindows() ? " & " : "; ";

    [Theory]
    [InlineData(0, false, "Review and save the command")]
    [InlineData(1, true, "metadata or working folder changed")]
    public async Task Project_executor_refuses_unreviewed_revision_before_admission_or_credential_lookup(
        long revision, bool requiresSave, string reason)
    {
        var work = new RuntimeWorkAdmission();
        using var manager = new BackgroundShellManager(() => throw new Exception("Command capacity was accessed."),
            () => throw new Exception("Credentials were requested."), work: work);
        var binding = new TaskCommandBinding("task", Guid.NewGuid(), _root, DateTime.UtcNow, _root, null, null, "directory");
        var candidate = new ProjectCommandCandidate("test", ProjectCommandPurpose.Test, "Test", "package.json", "Declared test",
            "npm", ["run", "test"], ".", TimeSpan.FromMinutes(1), ProjectCommandExpectedEvidence.ProcessExit, "metadata");
        var definition = TaskProjectCommandDefinition.From(candidate) with { EnvironmentReferences = ["FIXTURE_KEY"] };
        var reviewed = new TaskProjectCommandRevision(candidate, revision, definition)
            { RequiresSave = requiresSave, Scope = "scope", DirectoryIdentity = "directory" };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartProjectAsync(binding, reviewed,
            _ => throw new Exception("Dispatch started."), _ => throw new Exception("Worker resumed."),
            _ => throw new Exception("Report published."), null, _root, default));
        Assert.Contains(reason, error.Message);
        Assert.Equal(0, work.Revision);
        Assert.Empty(manager.ListForTask(binding.TaskId));
    }

    [SwarmCore.Testing.WindowsFact]
    public async Task Project_executor_derives_the_saved_working_folder_for_an_alternate_host()
    {
        using var manager = Manager();
        var (binding, reviewed) = await ReviewedCommandAsync();
        var shell = await manager.StartProjectAsync(binding, reviewed, _ => Task.CompletedTask, resume => resume(),
            _ => throw new Exception("Report published."), null, _root, default);
        var workingFolder = Path.Combine(binding.WorkingDirectory, "app");
        Assert.Equal(workingFolder, shell.WorkingDirectory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        BackgroundShellInfo finished;
        do
        {
            finished = Assert.Single(manager.ListForTask(binding.TaskId));
            if (finished.IsRunning) await Task.Delay(20, timeout.Token);
        } while (finished.IsRunning);
        Assert.Equal(0, finished.ExitCode);
        Assert.Equal("approved", File.ReadAllText(Path.Combine(workingFolder, "pwd-proof.txt")).Trim());
        Assert.False(File.Exists(Path.Combine(binding.WorkingDirectory, "pwd-proof.txt")));
    }

    [SwarmCore.Testing.WindowsTheory]
    [InlineData("checkout", "working folder changed")]
    [InlineData("command directory", "working folder changed")]
    [InlineData("metadata", "Project metadata changed")]
    public async Task Project_executor_refuses_stale_checkout_or_candidate_before_admission(string change, string reason)
    {
        var work = new RuntimeWorkAdmission();
        using var manager = new BackgroundShellManager(() => throw new Exception("Command capacity was accessed."),
            () => throw new Exception("Credentials were requested."), work: work);
        var (binding, reviewed) = await ReviewedCommandAsync();
        var root = binding.WorkingDirectory;
        var folder = Path.Combine(root, "app");
        var metadata = Path.Combine(root, "package.json");
        switch (change)
        {
            case "checkout":
                Directory.Move(root, root + "-original");
                Directory.CreateDirectory(folder);
                File.Copy(Path.Combine(root + "-original", "package.json"), metadata);
                break;
            case "command directory":
                Directory.Move(folder, folder + "-original");
                Directory.CreateDirectory(folder);
                break;
            case "metadata":
                await File.WriteAllTextAsync(metadata, """{"scripts":{"build":"changed"}}""");
                break;
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartProjectAsync(binding, reviewed,
            _ => Task.CompletedTask, _ => throw new Exception("Worker resumed."), _ => throw new Exception("Report published."),
            null, _root, default));
        Assert.Contains(reason, error.Message);
        Assert.Equal(0, work.Revision);
        Assert.Empty(manager.ListForTask(binding.TaskId));
        Assert.False(File.Exists(Path.Combine(folder, "pwd-proof.txt")));
    }

    [SwarmCore.Testing.WindowsTheory]
    [InlineData(false, "working folder changed")]
    [InlineData(true, "Project metadata changed")]
    public async Task Project_executor_rechecks_checkout_and_candidate_at_owned_resume(bool editMetadata, string reason)
    {
        using var manager = Manager();
        var (binding, reviewed) = await ReviewedCommandAsync();
        var folder = Path.Combine(binding.WorkingDirectory, "app");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartProjectAsync(binding, reviewed,
            _ => Task.CompletedTask, resume =>
            {
                if (editMetadata)
                    File.WriteAllText(Path.Combine(binding.WorkingDirectory, "package.json"), """{"scripts":{"build":"changed"}}""");
                else
                    File.WriteAllText(Path.Combine(folder, ".git"), "gitdir: changed");
                resume();
            }, _ => throw new Exception("Report published."), null, _root, default));
        Assert.Contains(reason, error.Message);
        Assert.Empty(manager.ListForTask(binding.TaskId));
        Assert.False(File.Exists(Path.Combine(folder, "pwd-proof.txt")));
    }

    private async Task<(TaskCommandBinding Binding, TaskProjectCommandRevision Reviewed)> ReviewedCommandAsync()
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, "checkout")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "command-input.txt"), "approved\r\n");
        await File.WriteAllTextAsync(Path.Combine(root, "command-input.txt"), "wrong folder\r\n");
        await File.WriteAllTextAsync(Path.Combine(root, "package.json"), """{"scripts":{"build":"declared"}}""");
        var candidate = Assert.Single((await new ProjectCommandDiscovery().DiscoverAsync(root)).Candidates);
        var definition = TaskProjectCommandDefinition.From(candidate) with
        {
            RelativeDirectory = "app",
            Executable = Path.Combine(Environment.SystemDirectory, "sort.exe"),
            Arguments = ["command-input.txt", "/O", "pwd-proof.txt"],
        };
        var binding = new TaskCommandBinding("task", Guid.NewGuid(), root, DateTime.UtcNow, root, null, null,
            Ide.TaskCreationIdentity.Capture(root));
        var saved = new SavedTaskProjectCommand(1, candidate.MetadataFingerprint,
            Ide.TaskCreationIdentity.Capture(Path.Combine(root, "app")), definition);
        return (binding, TaskProjectCommandRevision.Observe(candidate, "scope", saved, root));
    }

    [Fact]
    public void Structured_dotnet_uses_the_configured_host_and_final_child_path()
    {
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var chosen = Directory.CreateDirectory(Path.Combine(_root, "chosen")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        File.WriteAllText(Path.Combine(chosen, name), "");
        File.WriteAllText(Path.Combine(other, name), "");
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = _root };
        info.Environment["DOTNET_HOST_PATH"] = Path.Combine(chosen, name);
        info.Environment["PATH"] = other;
        BackgroundShellManager.ConfigureProjectExecutable(info, ["test"]);
        Assert.Equal(Path.Combine(chosen, name), info.FileName);
        Assert.Equal(chosen + Path.PathSeparator + other, info.Environment["PATH"]);
        Assert.Equal(["test"], info.ArgumentList);
    }

    private string BlockedDescendant(string marker, string release)
    {
        var script = Path.Combine(_root, Guid.NewGuid().ToString("N") + (OperatingSystem.IsWindows() ? ".cmd" : ".sh"));
        var contents = OperatingSystem.IsWindows()
            ? $"@echo off\r\necho child-ready\r\n:wait\r\nif exist \"{release}\" goto write\r\n{Sleep(1)}\r\ngoto wait\r\n:write\r\necho late>\"{marker}\"\r\n"
            : $"echo child-ready\nwhile [ ! -f \"{release}\" ]; do sleep 0.05; done\necho late > \"{marker}\"\n";
        File.WriteAllText(script, contents);
        return OperatingSystem.IsWindows() ? $"cmd.exe /d /c call \"{script}\"" : $"/bin/sh \"{script}\"";
    }

    [Fact]
    public async Task Descendant_fixture_writes_only_after_its_release_signal()
    {
        using var manager = Manager();
        var marker = Path.Combine(_root, "control.txt");
        var release = Path.Combine(_root, "release-control.txt");
        var shell = await manager.StartAsync("conv", BlockedDescendant(marker, release), _root);
        Assert.True((await manager.ReadAsync("conv", shell.Id, "child-ready", 20)).PatternMatched);
        Assert.False(File.Exists(marker));
        await File.WriteAllTextAsync(release, "go");
        var result = await manager.ReadAsync("conv", shell.Id, null, 20);
        Assert.Equal(BackgroundShellStatus.Exited, result.Shell.Status);
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task Start_returns_at_once_while_a_long_command_keeps_running()
    {
        using var manager = Manager();
        var watch = Stopwatch.StartNew();
        var shell = await manager.StartAsync("conv", "echo started" + Then + Sleep(30), _root, "server");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(BackgroundShellStatus.Running, shell.Status);
        Assert.Equal("server", shell.Name);

        var read = await manager.ReadAsync("conv", shell.Id, "started", 20);
        Assert.True(read.PatternMatched);
        Assert.Contains("started", read.Output);
        Assert.True(read.Shell.IsRunning);
        Assert.Equal(BackgroundShellStatus.Stopped, manager.Stop("conv", shell.Id).Status);
    }

    [Fact]
    public async Task Output_reads_are_incremental_and_report_the_exit_code()
    {
        using var manager = Manager();
        var command = OperatingSystem.IsWindows()
            ? "echo one & echo two 1>&2 & " + Sleep(2) + " & echo three & exit /b 3"
            : "echo one; echo two 1>&2; " + Sleep(2) + "; echo three; exit 3";
        var shell = await manager.StartAsync("conv", command, _root);

        // stdout and stderr are pumped independently; wait for both before taking the first read.
        var first = await manager.ReadAsync("conv", shell.Id, "(?s)(?:one.*two|two.*one)", 20);
        Assert.Contains("one", first.Output);
        Assert.Contains("two", first.Output); // stderr is merged

        var rest = await manager.ReadAsync("conv", shell.Id, null, 30); // timeout alone waits for the exit
        Assert.DoesNotContain("one", rest.Output);
        Assert.Contains("three", rest.Output);
        Assert.Equal(BackgroundShellStatus.Exited, rest.Shell.Status);
        Assert.Equal(3, rest.Shell.ExitCode);
        Assert.False(rest.TimedOut);

        var empty = await manager.ReadAsync("conv", shell.Id);
        Assert.Equal("", empty.Output);
    }

    [SwarmCore.Testing.PosixFact]
    public async Task Pattern_wait_matches_across_separately_delivered_output()
    {
        using var manager = Manager();
        var shell = await manager.StartAsync("conv",
            "echo first; while [ ! -f release ]; do sleep 0.02; done; echo second; sleep 30", _root);
        var deadline = Stopwatch.StartNew();
        while (!manager.Peek("conv", shell.Id).Contains("first") && deadline.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(10);
        Assert.Contains("first", manager.Peek("conv", shell.Id));

        // ReadAsync scans the first chunk before awaiting the next output signal.
        var pending = manager.ReadAsync("conv", shell.Id, "(?s)first.*second", 2);
        Assert.False(pending.IsCompleted);
        File.WriteAllText(Path.Combine(_root, "release"), "go");
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.PatternMatched);
        Assert.False(result.TimedOut);
        Assert.True(result.Shell.IsRunning);
        Assert.Contains("first", result.Output);
        Assert.Contains("second", result.Output);
    }

    [Fact]
    public async Task Waiting_for_a_pattern_that_never_appears_returns_after_the_timeout()
    {
        using var manager = Manager();
        var shell = await manager.StartAsync("conv", "echo booting" + Then + Sleep(30), _root);
        var watch = Stopwatch.StartNew();
        var read = await manager.ReadAsync("conv", shell.Id, "never-printed", 1);
        Assert.False(read.PatternMatched);
        Assert.True(read.TimedOut);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<ArgumentException>(() => manager.ReadAsync("conv", shell.Id, "(", 1));
        manager.Stop("conv", shell.Id);
    }

    [Fact]
    public async Task Waits_are_capped_by_the_options()
    {
        using var manager = Manager(new BackgroundShellOptions { MaxWaitSeconds = 1 });
        var shell = await manager.StartAsync("conv", Sleep(30), _root);
        var watch = Stopwatch.StartNew();
        var read = await manager.ReadAsync("conv", shell.Id, null, 600);
        Assert.True(read.TimedOut);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        manager.Stop("conv", shell.Id);
    }

    [Fact]
    public async Task Stop_kills_the_whole_process_tree()
    {
        using var manager = Manager();
        var marker = Path.Combine(_root, "marker.txt");
        var release = Path.Combine(_root, "release-stop.txt");
        // A signal after Stop prevents a busy test host from spending the old
        // three-second delay before it even calls Stop. Wait for the descendant,
        // not the parent, so the assertion actually exercises the whole tree.
        var shell = await manager.StartAsync("conv", BlockedDescendant(marker, release), _root);
        Assert.True((await manager.ReadAsync("conv", shell.Id, "child-ready", 20)).PatternMatched);

        Assert.Equal(BackgroundShellStatus.Stopped, manager.Stop("conv", shell.Id).Status);
        await File.WriteAllTextAsync(release, "go");
        await Task.Delay(TimeSpan.FromSeconds(6));
        Assert.False(File.Exists(marker));
        Assert.Equal(BackgroundShellStatus.Stopped, manager.List("conv").Single().Status);
    }

    [Fact]
    public async Task A_conversation_sees_and_stops_only_its_own_shells()
    {
        using var manager = Manager();
        var mine = await manager.StartAsync("alice", Sleep(30), _root);
        var theirs = await manager.StartAsync("bob", Sleep(30), _root);

        Assert.Equal([mine.Id], manager.List("alice").Select(s => s.Id));
        Assert.Throws<InvalidOperationException>(() => manager.Stop("alice", theirs.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ReadAsync("alice", theirs.Id));
        Assert.Throws<InvalidOperationException>(() => manager.Peek("alice", theirs.Id));
        Assert.True(manager.List("bob").Single().IsRunning);
        Assert.Throws<InvalidOperationException>(() => manager.List(""));

        // Session deletion stops and forgets only that conversation's shells.
        Assert.Equal(1, manager.StopAll("alice"));
        Assert.Empty(manager.List("alice"));
        Assert.True(manager.List("bob").Single().IsRunning);
        manager.Stop("bob", theirs.Id);
    }

    [Fact]
    public async Task Agent_operations_cannot_read_or_control_human_commands_even_with_the_id()
    {
        using var manager = Manager(credentials: new Credentials { ["fixture"] = "disposable-sentinel" });
        var human = await manager.StartUserAsync("one", "echo {{secret:fixture}}" + Then + Sleep(60), _root, _ => Task.CompletedTask);
        var agent = await manager.StartAsync("one", "echo agent-output" + Then + Sleep(60), _root);
        Assert.Equal(BackgroundShellKind.User, human.Kind);
        Assert.Equal(BackgroundShellKind.Agent, agent.Kind);
        Assert.Equal(agent.Id, Assert.Single(manager.List("one")).Id);
        Assert.Equal(2, manager.ListForTask("one").Count);
        Assert.Throws<InvalidOperationException>(() => manager.Peek("one", human.Id));
        Assert.Throws<InvalidOperationException>(() => manager.Forget("one", human.Id));
        Assert.Throws<InvalidOperationException>(() => manager.Stop("one", human.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ReadAsync("one", human.Id));
        Assert.Throws<InvalidOperationException>(() => manager.StopForTask("two", human.Id));
        var timeout = Stopwatch.StartNew();
        while ((!manager.Peek("one", agent.Id).Contains("agent-output") ||
            !(await manager.InspectForTaskAsync("one", human.Id, null)).Output.Contains("{{secret:fixture}}")) && timeout.Elapsed < TimeSpan.FromSeconds(10))
            await Task.Delay(20);
        var output = await manager.InspectForTaskAsync("one", human.Id, "SECRET:FIXTURE");
        Assert.Equal(1, output.MatchCount);
        Assert.DoesNotContain("disposable-sentinel", output.Output);
        Assert.Equal(1, (await manager.InspectForTaskAsync("one", agent.Id, "AGENT-output")).MatchCount);
        Assert.Contains("agent-output", (await manager.ReadAsync("one", agent.Id)).Output);
        Assert.Equal(1, manager.StopAll("one"));
        Assert.True(Assert.Single(manager.ListForTask("one")).IsRunning);
        Assert.Equal(BackgroundShellStatus.Stopped, manager.StopForTask("one", human.Id).Status);
        Assert.True(manager.ForgetForTask("one", human.Id));
    }

    [SwarmCore.Testing.WindowsFact]
    public async Task Replaced_checkout_after_preflight_never_executes_in_the_replacement()
    {
        using var manager = Manager();
        var root = Directory.CreateDirectory(Path.Combine(_root, "checkout")).FullName;
        var original = Ide.TaskCreationIdentity.Capture(root);
        var checks = 0;
        Task Check(CancellationToken ct)
        {
            if (Ide.TaskCreationIdentity.Capture(root) != original) throw new InvalidOperationException("Checkout replaced.");
            if (++checks == 1)
            {
                // The last successful identity check has returned its observation; another process
                // moves the directory before CreateProcess consumes the working-directory path.
                Directory.Move(root, root + "-old");
                Directory.CreateDirectory(root);
            }
            return Task.CompletedTask;
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.StartUserAsync("one", "echo wrong>wrong.txt", root, Check));
        Assert.Equal("Checkout replaced.", error.Message);
        Assert.Empty(manager.ListForTask("one"));
        Assert.False(File.Exists(Path.Combine(root, "wrong.txt")));
    }

    [Fact]
    public void Literal_search_crosses_contiguous_ring_boundary_but_never_omitted_output()
    {
        var buffer = new ShellOutputBuffer(3, 3);
        buffer.Append("abcdef");
        Assert.Equal(1, ShellOutputBuffer.Inspect(buffer.Capture(), 6, "CD").MatchCount);
        buffer.Append("def");
        var output = ShellOutputBuffer.Inspect(buffer.Capture(), 6, "cd");
        Assert.Equal(0, output.MatchCount);
        Assert.Equal(3, output.RetentionOmittedCharacters);
        Assert.Equal(0, output.OmittedCharacters);
        Assert.StartsWith("abc", output.Output);
        Assert.EndsWith("def", output.Output);
        Assert.Equal(1, ShellOutputBuffer.Inspect(buffer.Capture(), 2, "ABC").MatchCount);
        Assert.Equal(4, ShellOutputBuffer.Inspect(buffer.Capture(), 2, ".*").OmittedCharacters);
        Assert.Equal(0, ShellOutputBuffer.Inspect(buffer.Capture(), 2, ".*").MatchCount);
    }

    [Fact]
    public void Search_shows_literal_hits_in_retained_text_outside_the_default_view()
    {
        var buffer = new ShellOutputBuffer(1000, 1000);
        buffer.Append(new string('a', 480) + "first-[hit]" + new string('b', 2000) + "second-[HIT]" + new string('c', 480));
        var captured = buffer.Capture();
        Assert.DoesNotContain("hit", ShellOutputBuffer.Inspect(captured, 300, null).Output, StringComparison.OrdinalIgnoreCase);
        var results = ShellOutputBuffer.Inspect(captured, 300, "[Hit]");
        Assert.Equal(2, results.MatchCount);
        Assert.StartsWith("[hit]", results.Output);
        Assert.Contains("second-[HIT]", results.Output);
        Assert.Equal(buffer.Written - 2000, results.RetentionOmittedCharacters);
        Assert.Equal(2000 - (5 + 64) - (64 + 5 + 64), results.OmittedCharacters);
    }

    [Fact]
    public void Search_opens_on_the_first_match_even_when_a_tall_log_fits_the_character_limit()
    {
        var buffer = new ShellOutputBuffer(2048, 2048);
        var before = string.Concat(Enumerable.Repeat("short\n", 200));
        buffer.Append(before + "found: details\n");
        var view = ShellOutputBuffer.Inspect(buffer.Capture(), 4096, "FOUND");
        Assert.StartsWith("found: details", view.Output);
        Assert.Equal(1, view.MatchCount);
        Assert.Equal(before.Length, view.OmittedCharacters);
        Assert.Equal(0, view.RetentionOmittedCharacters);
    }

    [Fact]
    public async Task Limits_apply_per_conversation_and_in_total()
    {
        using var manager = Manager(new BackgroundShellOptions { MaxRunningPerConversation = 1, MaxRunningTotal = 2, RetainFinishedPerConversation = 1 });
        var a = await manager.StartAsync("a", Sleep(30), _root);
        var perConversation = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartAsync("a", Sleep(30), _root));
        Assert.Contains("shell.background.stop", perConversation.Message);
        await manager.StartAsync("b", Sleep(30), _root);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartAsync("c", Sleep(30), _root));

        // A stopped shell frees its slot; finished shells beyond the retention are forgotten.
        manager.Stop("a", a.Id);
        var a2 = await manager.StartAsync("a", "echo quick", _root);
        await manager.ReadAsync("a", a2.Id, null, 20);
        await manager.StartAsync("a", Sleep(30), _root);
        Assert.Equal(2, manager.List("a").Count); // one running + one retained finished
        Assert.DoesNotContain(manager.List("a"), s => s.Id == a.Id);
        Assert.Equal(2, manager.RunningCount);
    }

    [Fact]
    public async Task Secret_references_are_expanded_at_launch_and_scrubbed_from_output()
    {
        var store = new Credentials { ["api-token"] = "s3cr3t-value-123" };
        using var manager = Manager(credentials: store);
        var shell = await manager.StartAsync("conv", "echo token={{secret:api-token}}", _root);
        var read = await manager.ReadAsync("conv", shell.Id, null, 20);
        Assert.Contains("token={{secret:api-token}}", read.Output);
        Assert.DoesNotContain("s3cr3t-value-123", read.Output);
        Assert.DoesNotContain("s3cr3t-value-123", manager.Peek("conv", shell.Id));
        Assert.Contains("{{secret:api-token}}", read.Shell.Command);

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartAsync("conv", "echo {{secret:nope}}", _root));
        Assert.Contains("api-token", missing.Message);
    }

    [Fact]
    public async Task Long_output_keeps_head_and_tail_within_the_buffer()
    {
        using var manager = Manager(new BackgroundShellOptions { HeadCharacters = 64, TailCharacters = 256, MaxReadCharacters = 1024 });
        var command = OperatingSystem.IsWindows()
            ? "for /L %i in (1,1,400) do @echo line%i"
            : "i=1; while [ $i -le 400 ]; do echo line$i; i=$((i+1)); done";
        var shell = await manager.StartAsync("conv", command, _root);
        var read = await manager.ReadAsync("conv", shell.Id, null, 30);
        Assert.StartsWith("line1", read.Output.TrimStart());
        Assert.Contains("line400", read.Output);
        Assert.Contains("characters omitted", read.Output);
        Assert.True(read.OmittedCharacters > 0);
        Assert.True(read.Output.Length < 1024);
    }

    [Fact]
    public async Task Disposing_the_manager_kills_every_shell()
    {
        var manager = Manager();
        var marker = Path.Combine(_root, "disposed.txt");
        var release = Path.Combine(_root, "release-dispose.txt");
        var a = await manager.StartAsync("a", BlockedDescendant(marker, release), _root);
        await manager.StartAsync("b", Sleep(30), _root);
        Assert.True((await manager.ReadAsync("a", a.Id, "child-ready", 20)).PatternMatched);
        Assert.Equal(2, manager.RunningCount);

        await manager.DisposeAsync();
        await File.WriteAllTextAsync(release, "go");
        Assert.Equal(0, manager.RunningCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => manager.StartAsync("a", "echo no", _root));
        await Task.Delay(TimeSpan.FromSeconds(6));
        Assert.False(File.Exists(marker));
    }
    [Fact]
    public void Output_buffer_reports_dropped_middle_output()
    {
        var buffer = new ShellOutputBuffer(4, 8);
        buffer.Append("abcdefghijklmnopqrstuvwxyz");
        Assert.Equal(26, buffer.Written);
        var all = buffer.Read(0, 1000, out var omitted);
        Assert.StartsWith("abcd", all);
        Assert.EndsWith("stuvwxyz", all);
        Assert.Equal(26 - 4 - 8, omitted);
        Assert.Equal("yz", buffer.Read(24, 1000, out omitted));
        Assert.Equal(0, omitted);
    }

    [Fact]
    public async Task Tools_act_for_the_trusted_owner_and_fence_the_working_directory()
    {
        using var manager = Manager();
        string? owner = "conv";
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        var tools = BackgroundShellTools.Create(manager, () => owner, cwd => BackgroundShellTools.ResolveUnder(_root, cwd));
        var start = tools.Single(t => t.ToolId == BackgroundShellTools.StartToolId);
        var output = tools.Single(t => t.ToolId == BackgroundShellTools.OutputToolId);
        var list = tools.Single(t => t.ToolId == BackgroundShellTools.ListToolId);

        var started = (BackgroundShellResult)(await start.Invoke(new BackgroundShellStartInput { Command = OperatingSystem.IsWindows() ? "cd" : "pwd", Cwd = "sub" }, default))!;
        Assert.True(started.Success, started.Message);
        var read = (BackgroundShellResult)(await output.Invoke(new BackgroundShellOutputInput { Id = started.Shells[0].Id, TimeoutSeconds = 20 }, default))!;
        Assert.Contains("sub", read.Output);

        var escaped = (BackgroundShellResult)(await start.Invoke(new BackgroundShellStartInput { Command = "echo x", Cwd = ".." }, default))!;
        Assert.False(escaped.Success);

        owner = null;
        var noTurn = (BackgroundShellResult)(await list.Invoke(new BackgroundShellListInput(), default))!;
        Assert.False(noTurn.Success);
        Assert.DoesNotContain(BackgroundShellTools.StartToolId, CodingToolRegistrar.CodingToolIds);
    }

    [Fact]
    public async Task Opt_in_registration_publishes_the_tools_and_disposal_stops_shells()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSwarmCoreCodingHarness();
        services.Configure<SandboxOptions>(o => o.Root = _root);
        await using (var bare = services.BuildServiceProvider())
        {
            foreach (var hosted in bare.GetServices<IHostedService>()) await hosted.StartAsync(default);
            Assert.DoesNotContain(bare.GetRequiredService<ICapabilityCatalog>().All(), t => t.ToolId.StartsWith("shell.background.", StringComparison.Ordinal));
        }

        services.AddSwarmCoreBackgroundShell(o => o.MaxRunningTotal = 3);
        BackgroundShellManager manager;
        await using (var sp = services.BuildServiceProvider())
        {
            foreach (var hosted in sp.GetServices<IHostedService>()) await hosted.StartAsync(default);
            var catalog = sp.GetRequiredService<ICapabilityCatalog>();
            foreach (var id in BackgroundShellTools.AllToolIds) Assert.NotNull(catalog.All().FirstOrDefault(t => t.ToolId == id));
            manager = sp.GetRequiredService<BackgroundShellManager>();
            await manager.StartAsync("conv", Sleep(30), _root);
            Assert.Equal(1, manager.RunningCount);
        }
        Assert.Equal(0, manager.RunningCount);
    }

    [Fact]
    public async Task Native_bridge_serves_shells_for_the_launching_conversation_only()
    {
        // The real composition: catalog tools, the coding profile, and the host tool bridge serving them to native lanes.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSwarmCoreCoding(o => o.RepositoryRoot = _root);
        services.AddSwarmCoreBackgroundShell();
        Native.HostToolBridgeServiceCollectionExtensions.AddSwarmCoreHostToolBridge(services);
        await using var sp = services.BuildServiceProvider();
        foreach (var hosted in sp.GetServices<Microsoft.Extensions.Hosting.IHostedService>()) await hosted.StartAsync(default);
        var broker = sp.GetRequiredService<Native.HostToolBridgeBroker>();
        var active = sp.GetRequiredService<ActiveCodingWorkspaces>();
        using var rootTurn = active.Enter("root", new CodingWorkspace { RepositoryRoot = _root });
        using var otherTurn = active.Enter("other", new CodingWorkspace { RepositoryRoot = _root });
        static System.Text.Json.JsonElement Args(object value) => System.Text.Json.JsonSerializer.SerializeToElement(value);

        var root = new Native.HostToolBridgeProxy(broker.GetEndpoint(), "root", active.BridgeCapability("root"));
        var started = await root.CallAsync("shell_background_start", Args(new { command = "echo bridged", name = "bridge" }), default);
        Assert.False(started.IsError, started.Text);
        var manager = sp.GetRequiredService<BackgroundShellManager>();
        var shell = Assert.Single(manager.List("root"));
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_root)), Path.TrimEndingDirectorySeparator(shell.WorkingDirectory), ignoreCase: OperatingSystem.IsWindows());

        var output = await root.CallAsync("shell_background_output", Args(new { id = shell.Id, timeoutSeconds = 20 }), default);
        Assert.Contains("bridged", output.Text);

        // Another conversation cannot stop this conversation's shell.
        var other = new Native.HostToolBridgeProxy(broker.GetEndpoint(), "other", active.BridgeCapability("other"));
        Assert.True((await other.CallAsync("shell_background_stop", Args(new { id = shell.Id }), default)).IsError);
        Assert.Empty(manager.List("other"));

        // The working directory stays inside the conversation's workspace.
        Assert.True((await root.CallAsync("shell_background_start", Args(new { command = "echo x", cwd = ".." }), default)).IsError);
    }

    [Fact]
    public async Task Project_executor_runs_and_stops_contained_process_group_on_macos()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsMacCatalyst()) return;

        var ownership = new BackgroundShellOwnership(_root);
        using var manager = new BackgroundShellManager(() => new BackgroundShellOptions(), () => null, ownership: ownership);
        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "mac-proj")).FullName;
        await File.WriteAllTextAsync(Path.Combine(projectDir, "package.json"), """{"scripts":{"build":"echo ok"}}""");

        var discovery = new ProjectCommandDiscovery();
        var discovered = await discovery.DiscoverAsync(projectDir);
        var candidate = Assert.Single(discovered.Candidates);
        var binding = new TaskCommandBinding("mac-task", Guid.NewGuid(), projectDir, DateTime.UtcNow, projectDir, null, null,
            Ide.TaskCreationIdentity.Capture(projectDir));

        // 1. Run a real contained project command with literal arguments & verify merged stdout+stderr output.
        var echoDef = TaskProjectCommandDefinition.From(candidate) with
        {
            Executable = "/bin/sh",
            Arguments = ["-c", "echo stdout-ok; echo stderr-ok >&2; echo \"$1\" > arg.txt", "sh", "literal ; & $HOME"],
            RelativeDirectory = ".",
        };
        var echoRev = new TaskProjectCommandRevision(candidate, Revision: 1, echoDef)
        {
            Scope = "test",
            DirectoryIdentity = Ide.TaskCreationIdentity.Capture(projectDir),
        };
        var started = await manager.StartProjectAsync(binding, echoRev, _ => Task.CompletedTask, resume => resume(),
            _ => { }, null, _root, default);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        BackgroundShellInfo done;
        do
        {
            done = manager.ListForTask(binding.TaskId).Single(s => s.Id == started.Id);
            if (done.IsRunning) await Task.Delay(25, deadline.Token);
        } while (done.IsRunning);

        Assert.Equal(0, done.ExitCode);
        Assert.Equal("literal ; & $HOME", (await File.ReadAllTextAsync(Path.Combine(projectDir, "arg.txt"))).Trim());
        var inspected = await manager.InspectForTaskAsync(binding.TaskId, started.Id, null, deadline.Token);
        Assert.Contains("stdout-ok", inspected.Output);
        Assert.Contains("stderr-ok", inspected.Output);

        // 2. Stopping a contained project command terminates its entire process group (grandchild cannot write late.txt).
        var slowDef = TaskProjectCommandDefinition.From(candidate) with
        {
            Executable = "/bin/sh",
            Arguments = ["-c", "(sleep 3; echo late > late.txt) & echo ready > ready.txt; wait"],
            RelativeDirectory = ".",
        };
        var slowRev = new TaskProjectCommandRevision(candidate, Revision: 2, slowDef)
        {
            Scope = "test",
            DirectoryIdentity = Ide.TaskCreationIdentity.Capture(projectDir),
        };
        var slow = await manager.StartProjectAsync(binding, slowRev, _ => Task.CompletedTask, resume => resume(),
            _ => { }, null, _root, default);
        while (!File.Exists(Path.Combine(projectDir, "ready.txt"))) await Task.Delay(20, deadline.Token);
        var stopped = manager.StopForTask(binding.TaskId, slow.Id);
        Assert.Equal(BackgroundShellStatus.Stopped, stopped.Status);
        await Task.Delay(TimeSpan.FromSeconds(3.5), deadline.Token);
        Assert.False(File.Exists(Path.Combine(projectDir, "late.txt")));
    }

    private sealed class Credentials : Dictionary<string, string>, ICredentialStore
    {
        public Task SetAsync(string name, string secret, CancellationToken ct = default) { this[name] = secret; return Task.CompletedTask; }
        public Task<string?> GetAsync(string name, CancellationToken ct = default) => Task.FromResult(TryGetValue(name, out var v) ? v : null);
        public Task<bool> HasAsync(string name, CancellationToken ct = default) => Task.FromResult(ContainsKey(name));
        public Task DeleteAsync(string name, CancellationToken ct = default) { Remove(name); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> ListNamesAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(Keys.ToList());
    }
}
