using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Supervision;
using SwarmCode.Hosting.Tests;
using SwarmCore.Coding.Scheduling;
using Talavine.TestSupport;

namespace SwarmCode.App.Tests;

public sealed class ScheduledRecoveryTests
{
    [Fact]
    public async Task RecoveryRunsOnceAfterOwnershipAndASecondHostCannotRecoverOrStartAnotherClock()
    {
        await using var scratch = TestTempDirectory.Create("scheduled-recovery-lifecycle");
        var paths = new SwarmCodeDataPaths(Path.Combine(scratch.Path, "profile"));
        await File.WriteAllTextAsync(paths.UserConfigPath, """
            {"Coding":{"SelfImprovement":{"Enabled":false},"Schedules":{"StartupDelay":"00:00:00","PollInterval":"00:00:00.02"}}}
            """);
        var firstHost = new RecoveryHost(paths);
        var secondHost = new RecoveryHost(paths);
        var first = Create(firstHost);
        var firstDisposed = false;
        AppState? second = null;
        try
        {
            await firstHost.Recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(firstHost.RecoveryOwnedProfile);
            Assert.Equal(1, firstHost.Recoveries);
            second = Create(secondHost);
            Assert.False(second.SupervisorRuntime.OwnsProfile);
            await first.DisposeAsync();
            firstDisposed = true;
            var store = new JsonFileCodingScheduleStore(paths.SchedulesDirectory);
            await store.CreateAsync(new()
            {
                Id = "ownership-regression", Title = "Fixture", Prompt = "Fixture only; no model is registered.", RepositoryRoot = scratch.Path,
                Recurrence = ScheduleRecurrence.Every(5), CreatedUtc = DateTime.UtcNow.AddHours(-1),
                Run = new() { NextRunUtc = DateTime.UtcNow.AddMinutes(-1) },
            });
            // PollInterval has a one-second floor. A wrongly started second clock has a real due occurrence to claim.
            await Task.Delay(TimeSpan.FromMilliseconds(1500));
            Assert.Equal(0, secondHost.Recoveries);
            Assert.Equal(0, secondHost.Starts);
            Assert.Equal(ScheduleRunOutcome.None, (await store.GetAsync("ownership-regression"))!.Run.LastOutcome);
        }
        finally
        {
            if (second is not null) await second.DisposeAsync();
            if (!firstDisposed) await first.DisposeAsync();
        }

        AppState Create(RecoveryHost host) => new(paths, new(paths), new(paths), new(paths), NullLoggerFactory.Instance,
            new EncryptedTestKeyStore(), scheduledRunHostFactory: (fallback, workspaces) => host);
    }

    private sealed class RecoveryHost(SwarmCodeDataPaths paths) : IScheduledRunHost, IScheduledRunRecoveryHost
    {
        public int Recoveries, Starts;
        public bool RecoveryOwnedProfile;
        public TaskCompletionSource Recovered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task RecoverAsync(CodingScheduler scheduler, CancellationToken ct)
        {
            Interlocked.Increment(ref Recoveries);
            using var competingOwner = new SupervisionStore(paths).TryOwn("host");
            RecoveryOwnedProfile = competingOwner is null;
            Recovered.TrySetResult();
            return Task.CompletedTask;
        }
        public Task<ScheduledRunHandle> StartRunAsync(ScheduledRunRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Starts);
            return Task.FromResult(new ScheduledRunHandle("fixture", Task.FromResult(new ScheduledRunResult(ScheduleRunOutcome.Succeeded))));
        }
    }
}
