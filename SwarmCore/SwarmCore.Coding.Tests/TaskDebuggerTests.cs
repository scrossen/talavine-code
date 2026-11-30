using System.Security.Cryptography;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.Catalog;
using SwarmCore.Agent.Runtime;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.TaskControl;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed class TaskDebuggerTests : IDisposable
{
    private readonly TestTempDirectory _scratch = TestTempDirectory.Create("debugger-owner");
    private readonly ManualClock _clock = new();
    private readonly TaskControlBinding _binding;
    private readonly TaskDebugBegin _begin;
    private readonly TaskDebuggerSession _session;
    private Func<CancellationToken, Task> _owner = _ => Task.CompletedTask;
    private Func<CancellationToken, Task<bool>> _grant = _ => Task.FromResult(true);
    private const string Config = """{"configurations":[{"name":"Local","type":"node","request":"launch","program":"${workspaceFolder}/target.js"}]}""";
    public TaskDebuggerTests()
    {
        var root = PhysicalPathIdentity.Resolve(_scratch.Path);
        _binding = new("profile", "task", root, "binding", Guid.NewGuid());
        Directory.CreateDirectory(_scratch.Combine(".vscode"));
        var sha = Save(".vscode/launch.json", Config);
        var point = new TaskDebugBreakpoint("target.js", 1, Save("target.js", "const test = 7;"));
        _begin = new(2, "debug.begin", _binding, 0, "Local", sha, point);
        _session = new(_binding, token => _owner(token), token => _grant(token), _clock);
    }
    public void Dispose() { _session.Close(); _scratch.Dispose(); }
    private string Save(string path, string text)
    {
        var full = _scratch.Combine(path);
        File.WriteAllText(full, text);
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(full)));
    }
    private sealed class ManualClock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Seconds);
    }
    private async Task<TaskDebugEvent> Start()
    {
        var launch = await _session.BeginAsync(_begin, default);
        var started = new TaskDebugEvent(2, "debug.event", _binding, launch.Epoch, launch.LaunchId, "target", 1, "started");
        Assert.Equal("running", (await _session.ObserveAsync(started, default)).State);
        return started;
    }
    private static TaskDebugEvent Pause(TaskDebugEvent e) => e with { Sequence = 2, Kind = "paused", Reason = "breakpoint",
        Frames = [new("target.js", 1, 1)], Diagnostics = [new("target.js", 1, "warning")] };
    private Task<TaskDebugObservation> Inspect(bool allowed = true) => _session.InspectAsync(_binding, () => allowed, default);

    [Theory]
    [InlineData("task")]
    [InlineData("profile")]
    [InlineData("owner")]
    [InlineData("checkout")]
    [InlineData("binding")]
    public async Task Foreign_binding_never_reaches_the_owner(string field)
    {
        var other = field switch
        {
            "task" => _binding with { TaskId = "other" }, "profile" => _binding with { ProfileId = "other" },
            "owner" => _binding with { OwnerGeneration = Guid.NewGuid() }, "checkout" => _binding with { Checkout = _scratch.Combine("other") },
            _ => _binding with { BindingId = "other" }
        };
        _owner = _ => throw new Xunit.Sdk.XunitException("Foreign binding reached host authority.");
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.BeginAsync(_begin with { Binding = other }, default));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.InspectAsync(other, () => true, default));
    }

    [Fact]
    public async Task Revocation_during_final_owner_check_retires_this_pause_until_new_evidence()
    {
        var started = await Start();
        var pause = Pause(started);
        await _session.ObserveAsync(pause, default);
        var validations = 0;
        _owner = _ =>
        {
            if (++validations == 2) _grant = _ => Task.FromResult(false);
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Inspect());
        _grant = _ => Task.FromResult(true);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => Inspect());
        await _session.ObserveAsync(started with { Sequence = 3, Kind = "continued" }, default);
        await _session.ObserveAsync(pause with { Sequence = 4 }, default);
        Assert.Equal(4, (await Inspect()).Sequence);
    }

    [Fact]
    public async Task Unclaimed_or_uncertain_launch_cannot_be_replayed()
    {
        var claimed = await _session.BeginAsync(_begin, default);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.BeginAsync(_begin, default));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => Inspect());
        var lost = new TaskDebugEvent(2, "debug.event", _binding, claimed.Epoch, claimed.LaunchId, null, 1, "uncertain");
        Assert.Equal("uncertain", (await _session.ObserveAsync(lost, default)).State);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.ObserveAsync(lost with { Kind = "started", SessionId = "late", Sequence = 2 }, default));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.BeginAsync(_begin, default));
        var next = await _session.BeginAsync(_begin with { Epoch = claimed.Epoch }, default);
        Assert.NotEqual(claimed.LaunchId, next.LaunchId);
    }

    [Fact]
    public async Task Resume_wins_over_deferred_pause_and_running_heartbeat_never_renews_old_stack()
    {
        var started = await Start();
        var pause = Pause(started);
        await _session.ObserveAsync(pause, default);
        Assert.Single((await Inspect()).Frames);
        var runningHeartbeat = started with { Sequence = 4, Kind = "heartbeat" };
        await _session.ObserveAsync(runningHeartbeat, default);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.ObserveAsync(started with { Kind = "continued", Sequence = 3 }, default));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.ObserveAsync(runningHeartbeat with { Sequence = 5, PausedSequence = 2 }, default));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => Inspect());
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int validations = 0;
        _owner = _ => { if (Interlocked.Increment(ref validations) != 2) return Task.CompletedTask; arrived.SetResult(); return release.Task; };
        var pending = _session.ObserveAsync(pause with { Sequence = 6 }, default);
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await _session.ObserveAsync(started with { Sequence = 7, Kind = "continued" }, default);
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<TaskControlConflictException>(() => pending);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => Inspect());
    }

    [Fact]
    public async Task Exact_source_freshness_and_permission_are_checked_at_inspection()
    {
        var started = await Start();
        var pause = Pause(started);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.ObserveAsync(pause with { SessionId = "other" }, default));
        await _session.ObserveAsync(pause, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Inspect(false));
        _clock.Seconds = 6;
        await Assert.ThrowsAsync<TaskControlConflictException>(() => Inspect());
        await _session.ObserveAsync(started with { Kind = "heartbeat", Sequence = 3, PausedSequence = 2 }, default);
        var snapshot = await Inspect();
        Assert.Equal(2, snapshot.Sequence);
        Assert.Equal(TimeSpan.FromSeconds(6), snapshot.LastConfirmedAt - snapshot.ObservedAt);
        Save("target.js", "const test = 8;");
        await Assert.ThrowsAsync<TaskControlConflictException>(() => Inspect());
        Save("target.js", "const test = 7;");
        await Assert.ThrowsAsync<TaskControlConflictException>(() => Inspect());
    }

    [Fact]
    public async Task Slow_host_validation_cannot_make_a_delayed_heartbeat_fresh()
    {
        var started = await Start();
        await _session.ObserveAsync(Pause(started), default);
        _owner = _ => { _clock.Seconds = 8; return Task.CompletedTask; };
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.ObserveAsync(started with
            { Kind = "heartbeat", Sequence = 3, PausedSequence = 2 }, default));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => Inspect());
    }

    [Theory]
    [InlineData("sensitive")]
    [InlineData("outside")]
    [InlineData("count")]
    [InlineData("reason")]
    [InlineData("diagnostic")]
    [InlineData("location")]
    public async Task Invalid_projection_is_discarded_without_retaining_untrusted_fields(string kind)
    {
        var started = await Start();
        var pause = Pause(started);
        Save(".env", "private");
        var invalid = kind switch
        {
            "sensitive" => pause with { Frames = [..pause.Frames!, new(".env", 1, 1)] },
            "outside" => pause with { Frames = [..pause.Frames!, new("../other", 1, 1)] },
            "count" => pause with { Frames = Enumerable.Repeat(pause.Frames![0], 9).ToArray() },
            "reason" => pause with { Reason = "private" },
            "diagnostic" => pause with { Diagnostics = [new("target.js", 1, "raw diagnostic")] },
            _ => pause with { Frames = [new("target.js", 2, 1)] }
        };
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.ObserveAsync(invalid, default));
        var status = await _session.StatusAsync(_binding, default);
        Assert.Empty(status.Frames);
        Assert.Empty(status.Diagnostics);
    }

    [Fact]
    public async Task Expiry_and_owner_revocation_retire_old_observations()
    {
        var started = await Start();
        await _session.ObserveAsync(Pause(started), default);
        _clock.Seconds = 16;
        Assert.Equal("expired", (await _session.StatusAsync(_binding, default)).State);
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.ObserveAsync(started with { Sequence = 3, Kind = "heartbeat" }, default));
        _owner = _ => throw new TaskControlConflictException("Revoked.");
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.StatusAsync(_binding, default));
        _owner = _ => Task.CompletedTask;
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.BeginAsync(_begin with { Epoch = started.Epoch }, default));
    }

    [Fact]
    public async Task Reviewed_file_hash_and_qualified_static_launch_contract_are_enforced_by_core()
    {
        var dynamic = Save(".vscode/launch.json", Config.Replace("\"type\":\"node\"", "\"type\":\"node\",\"preLaunchTask\":\"hook\""));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.BeginAsync(_begin, default));
        await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.BeginAsync(_begin with { ConfigurationHash = dynamic }, default));
        Assert.Equal("idle", (await _session.StatusAsync(_binding, default)).State);
    }

    private sealed class Lookup(TaskControlBinding binding, TaskDebuggerSession session) : ITaskDebuggerAgentHost
    {
        public TaskControlBinding Expected { get; set; } = binding;
        public Task<TaskDebuggerAccess?> ResolveAsync(string id, string root, CancellationToken ct) => Task.FromResult<TaskDebuggerAccess?>(new(Expected, session));
    }
    [Theory]
    [InlineData("absolute", true)]
    [InlineData("false-flags", true)]
    [InlineData("source-maps", false)]
    [InlineData("stop-on-entry", false)]
    [InlineData("relative", false)]
    [InlineData("non-js", false)]
    public async Task Only_static_qualified_Node_configuration_fields_are_admitted(string variant, bool admitted)
    {
        Save("target.txt", "example");
        var program = variant switch
        {
            "absolute" => _scratch.Combine("target.js"), "relative" => "target.js",
            "non-js" => "${workspaceFolder}/target.txt", _ => "${workspaceFolder}/target.js"
        };
        var config = System.Text.Json.JsonSerializer.Serialize(new { configurations = new[] { new { name = "Local", type = "node",
            request = "launch", program, cwd = "${workspaceFolder}", autoAttachChildProcesses = false,
            stopOnEntry = variant == "stop-on-entry", sourceMaps = variant == "source-maps" } } });
        var request = _begin with { ConfigurationHash = Save(".vscode/launch.json", config) };
        if (admitted) Assert.NotEqual(Guid.Empty, (await _session.BeginAsync(request, default)).LaunchId);
        else await Assert.ThrowsAsync<TaskControlConflictException>(() => _session.BeginAsync(request, default));
    }
    [Fact]
    public async Task Tool_checks_current_profile_policy_workspace_and_attempt_even_with_permissive_host()
    {
        var started = await Start();
        await _session.ObserveAsync(Pause(started), default);
        var turns = new AsyncLocalCurrentTurnContextAccessor();
        var policies = new ActiveCodingPermissions();
        var workspaces = new ActiveCodingWorkspaces();
        var lookup = new Lookup(_binding, _session);
        var descriptor = TaskDebuggerTool.Create(lookup, turns, policies, workspaces);
        var turn = new CurrentTurnContext("task", Guid.NewGuid(), Guid.NewGuid()) { WorkspaceRoot = _binding.Checkout,
            AdmittedToolIds = new HashSet<string> { TaskDebuggerTool.Id } };
        var prior = turns.Current;
        try
        {
            turns.Current = turn;
            using var workspace = workspaces.Enter("task", new() { RepositoryRoot = _binding.Checkout });
            using var grant = policies.Enter("task", CodingPermissionPolicy.AutoNoRules);
            Task<object?> Invoke() => descriptor.Invoke(new TaskDebuggerTool.Input(), default);
            Assert.IsType<TaskDebugObservation>(await Invoke());
            lookup.Expected = _binding with { OwnerGeneration = Guid.NewGuid() };
            await Assert.ThrowsAsync<TaskControlConflictException>(Invoke);
            lookup.Expected = _binding;
            turns.Current = turn with { AdmittedToolIds = new HashSet<string>() };
            await Assert.ThrowsAsync<ToolCallNotDispatchedException>(Invoke);
            turns.Current = turn with { WorkspaceRoot = Path.GetDirectoryName(_binding.Checkout) };
            await Assert.ThrowsAsync<ToolCallNotDispatchedException>(Invoke);
            turns.Current = turn;
            using var deny = policies.Enter("task", new() { Deny = ["debugger.*"] });
            await Assert.ThrowsAsync<ToolCallNotDispatchedException>(Invoke);
        }
        finally { turns.Current = prior; }
    }
}
