using Microsoft.Extensions.Logging;
using SwarmCode.Hosting.Goals;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;
using SwarmCore.Testing;

namespace SwarmCode.Hosting.Tests;

public sealed class GoalStoreAtomicPublicationTests : TempDirTest
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private string Inventory => Path.Combine(Paths.RootDirectory, "goals", "objectives.json");
    private FileCodingGoalStore Store(ILogger? logger = null) => new(Paths, logger: logger);
    private static ContinualObjectiveStart Start() => new()
    {
        Surface = "coding-goal", PartitionKey = CodingGoalOrchestrator.Partition, IdempotencyKey = "publication-test",
        ConversationId = "publication-test", ExecutorKey = CodingGoalOrchestrator.ExecutorKey,
        ObjectiveText = "Retain the exact observed result.", ObjectiveSummary = "Retain the exact observed result.",
        Authority = ContinualObjectiveAuthority.UserRequested("test")
    };

    [WindowsFact]
    public async Task ARealReaderWithoutDeleteSharingReproducesTheSingleMoveFailure()
    {
        var goal = await Store().CreateOrJoinAsync(Start(), Now);
        var temp = Inventory + ".probe";
        await File.WriteAllTextAsync(temp, "replacement");
        try
        {
            using var reader = new FileStream(Inventory, FileMode.Open, FileAccess.Read, FileShare.Read);
            var error = Record.Exception(() => File.Move(temp, Inventory, overwrite: true));
            Assert.NotNull(error);
            Assert.True(error is UnauthorizedAccessException || error is IOException io && (io.HResult & 0xffff) is 5 or 32 or 33);
            Assert.Equal(goal.Id, (await Store().GetAsync(goal.Id))!.Id);
        }
        finally { File.Delete(temp); }
    }

    [WindowsFact]
    public async Task TransientReaderReleasePublishesTheExactReceiptOnceWithoutRepeatingBodyAppend()
    {
        var logger = new RetryLogger(); var store = Store(logger);
        var goal = await store.CreateOrJoinAsync(Start(), Now);
        var lease = (await store.TryClaimAsync(goal.Id, goal.Version, "worker", Now, Now.AddMinutes(5)))!;
        var exact = "unique-observed-result:" + new string('q', 6000);
        using var blocker = new FileStream(Inventory, FileMode.Open, FileAccess.Read, FileShare.Read);
        logger.OnRetry = blocker.Dispose;
        var receipt = new ContinualToolReceipt(goal.Id, 1, 1, "read-1", "apps.find_tools",
            ContinualToolReceiptState.Completed, ContinualSideEffectClass.ReadOnly, "{}", exact, false, Now, Now);
        Assert.True(await store.UpsertReceiptAsync(goal.Id, lease.Token, receipt).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, logger.Retries);
        var saved = (await Store().GetAsync(goal.Id))!;
        var actual = Assert.Single(saved.Receipts);
        Assert.Equal(ContinualToolReceiptState.Completed, actual.State); Assert.Equal(exact, actual.Result);
        var log = await File.ReadAllTextAsync(Path.Combine(Paths.RootDirectory, "goals", "receipt-bodies", goal.Id.ToString("N") + ".log"));
        Assert.Equal(1, log.Split("unique-observed-result:", StringSplitOptions.None).Length - 1);
        AssertNoTemp();
    }

    [WindowsFact]
    public async Task PersistentReaderDenialPreservesOriginalBytesAndVersionAndAllowsLaterExplicitSave()
    {
        var store = Store(); var goal = await store.CreateOrJoinAsync(Start(), Now);
        var original = await File.ReadAllBytesAsync(Inventory);
        using (var blocker = new FileStream(Inventory, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = await Record.ExceptionAsync(() => store.ControlAsync(goal.Id, goal.Version, CodingGoalControl.Pause, Now));
            Assert.True(error is IOException or UnauthorizedAccessException);
            Assert.Equal(original, await File.ReadAllBytesAsync(Inventory)); AssertNoTemp();
        }
        Assert.Equal(goal.Version, (await Store().GetAsync(goal.Id))!.Version);
        Assert.True(await store.ControlAsync(goal.Id, goal.Version, CodingGoalControl.Pause, Now));
        Assert.Equal(ContinualObjectiveStatus.Paused, (await Store().GetAsync(goal.Id))!.Status);
    }

    [WindowsFact]
    public async Task ReadOnlyTargetIsNotMadeWritableAndTheOriginalSurvives()
    {
        var store = Store(); var goal = await store.CreateOrJoinAsync(Start(), Now);
        var original = await File.ReadAllBytesAsync(Inventory); var attributes = File.GetAttributes(Inventory);
        File.SetAttributes(Inventory, attributes | FileAttributes.ReadOnly);
        try
        {
            var error = await Record.ExceptionAsync(() => store.ControlAsync(goal.Id, goal.Version, CodingGoalControl.Pause, Now));
            Assert.True(error is IOException or UnauthorizedAccessException);
            Assert.True(File.GetAttributes(Inventory).HasFlag(FileAttributes.ReadOnly));
            Assert.Equal(original, await File.ReadAllBytesAsync(Inventory)); AssertNoTemp();
        }
        finally { File.SetAttributes(Inventory, attributes); }
    }

    [WindowsFact]
    public async Task CancellationDuringPublicationRetryPreservesOriginalAndCleansTheOwnedTemp()
    {
        var logger = new RetryLogger(); var store = Store(logger); var goal = await store.CreateOrJoinAsync(Start(), Now);
        var original = await File.ReadAllBytesAsync(Inventory); using var cancel = new CancellationTokenSource();
        using var blocker = new FileStream(Inventory, FileMode.Open, FileAccess.Read, FileShare.Read);
        logger.OnRetry = cancel.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ControlAsync(goal.Id, goal.Version, CodingGoalControl.Pause, Now, cancel.Token));
        Assert.Equal(1, logger.Retries); Assert.Equal(original, await File.ReadAllBytesAsync(Inventory)); AssertNoTemp();
    }

    [WindowsFact]
    public async Task CooperativeReaderSeesCompleteOldBytesWhileCurrentReaderSeesTheCommittedVersion()
    {
        var logger = new RetryLogger(); var store = Store(logger); var goal = await store.CreateOrJoinAsync(Start(), Now);
        var original = await File.ReadAllTextAsync(Inventory);
        using var reader = new StreamReader(new FileStream(Inventory, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        Assert.True(await store.ControlAsync(goal.Id, goal.Version, CodingGoalControl.Pause, Now));
        Assert.Equal(original, await reader.ReadToEndAsync()); Assert.Equal(0, logger.Retries);
        Assert.Equal(ContinualObjectiveStatus.Paused, (await Store().GetAsync(goal.Id))!.Status); AssertNoTemp();
    }

    [WindowsFact]
    public async Task AWaitingDeleteStillWinsAndStaleControlCannotResurrectTheGoal()
    {
        var logger = new RetryLogger(); var store = Store(logger); var goal = await store.CreateOrJoinAsync(Start(), Now);
        using var blocker = new FileStream(Inventory, FileMode.Open, FileAccess.Read, FileShare.Read);
        Task deletion = Task.CompletedTask;
        logger.OnRetry = () => { deletion = Store().DeleteConversationAsync(goal.ConversationId); blocker.Dispose(); };
        Assert.True(await store.ControlAsync(goal.Id, goal.Version, CodingGoalControl.Pause, Now));
        await deletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(await Store().GetAsync(goal.Id));
        Assert.False(await store.ControlAsync(goal.Id, goal.Version, CodingGoalControl.Resume, Now)); AssertNoTemp();
    }

    private void AssertNoTemp() => Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(Inventory)!, "objectives.json.*.tmp"));
    private sealed class RetryLogger : ILogger
    {
        public int Retries;
        public Action? OnRetry;
        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            if (id.Name != "GoalInventoryPublicationRetry") return;
            Interlocked.Increment(ref Retries); OnRetry?.Invoke();
        }
    }
}
