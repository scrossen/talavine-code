using SwarmCore.Abstractions.Budgets;

namespace SwarmCode.Hosting.Tests;

public sealed class TaskModelBudgetTests : TempDirTest
{
    private static TaskModelQuote Quote(decimal price, string model = "first") => new("fixture", model, "reviewed-test-tariff", price);

    [Theory]
    [InlineData("remaining")]
    [InlineData("fully-held")]
    [InlineData("removed")]
    public async Task User_fork_publishes_independent_allowance_and_can_dispatch_and_delete(string scenario)
    {
        var catalog = new WorkspaceSessionCatalog(Paths);
        var source = await catalog.CreateAsync(Tmp);
        var allowance = scenario == "fully-held" ? 1m : 3m;
        await catalog.SetBudgetAsync(source.Id, source.Id, 0, allowance);
        if (scenario == "removed") await catalog.SetBudgetAsync(source.Id, source.Id, 1, null);
        else await catalog.AdmitChargeAsync(source.Id, Guid.NewGuid(), Quote(1), default);
        var before = await catalog.ReadBudgetAsync(source.Id);
        var service = new ConversationForkService(catalog, new(Paths), new FileConversationStore(Paths), new(Paths), new(Paths));
        var fork = await service.ForkAsync(source.Id);
        var reopened = new WorkspaceSessionCatalog(Paths);
        var account = await reopened.ReadBudgetAsync(fork.Id);
        Assert.Equal(fork.Id, account.RootTaskId);
        Assert.Equal(before.RemainingUsd, account.LimitUsd);
        Assert.Equal(0, account.CommittedUsd + account.HeldUsd);
        var attempt = await reopened.AdmitChargeAsync(fork.Id, Guid.NewGuid(), Quote(0), default);
        if (scenario == "removed") Assert.Null(attempt);
        else
        {
            Assert.NotNull(attempt);
            Assert.Null((await reopened.ObserveAsync(fork.Id))!.InitialForkBudgetUsd);
            await reopened.ReleaseUnspentAsync(attempt, default);
        }
        await reopened.DeleteAsync(fork.Id);
        Assert.Null(await reopened.ObserveAsync(fork.Id));
        var after = await reopened.ReadBudgetAsync(source.Id);
        Assert.Equal(before.RemainingUsd, after.RemainingUsd);
        Assert.Equal(before.HeldUsd, after.HeldUsd);
        Assert.Equal(before.Revision, after.Revision);
    }

    [Fact]
    public async Task Separate_process_death_keeps_dispatched_child_charge_against_root()
    {
        var budgets = new WorkspaceSessionCatalog(Paths);
        var root = await budgets.CreateAsync(Tmp);
        var child = await budgets.CreateAsync(Tmp, parentSessionId: root.Id);
        await budgets.SetBudgetAsync(root.Id, root.Id, 0, 2);
        var dotnet = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(),
            "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var start = new System.Diagnostics.ProcessStartInfo(dotnet)
            { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var arg in new[] { "exec", "--runtimeconfig", Path.Combine(AppContext.BaseDirectory, "SwarmCode.Hosting.Tests.runtimeconfig.json"),
            "--depsfile", Path.Combine(AppContext.BaseDirectory, "SwarmCode.Hosting.Tests.deps.json"),
            typeof(AppRuntimeFixture.Program).Assembly.Location, "task-budget-dispatch", Paths.RootDirectory, child.Id })
            start.ArgumentList.Add(arg);
        using var worker = System.Diagnostics.Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            Assert.True(Guid.TryParseExact(await worker.StandardOutput.ReadLineAsync(timeout.Token), "N", out _));
            Assert.Equal(1, (await budgets.ReadBudgetAsync(root.Id)).HeldUsd);
            worker.Kill(entireProcessTree: true);
            await worker.WaitForExitAsync(timeout.Token);
            var restarted = new WorkspaceSessionCatalog(Paths);
            Assert.Contains("reconciliation", (await restarted.ReadBudgetAsync(root.Id)).HoldReason);
            await Assert.ThrowsAsync<MissionBudgetExceededException>(() => restarted.AdmitChargeAsync(root.Id, Guid.NewGuid(), Quote(.1m), default));
        }
        finally { if (!worker.HasExited) { worker.Kill(entireProcessTree: true); await worker.WaitForExitAsync(); } }
    }

    [Fact]
    public async Task Root_and_parallel_children_share_one_reservation_across_instances_and_route_changes()
    {
        var a = new WorkspaceSessionCatalog(Paths);
        var b = new WorkspaceSessionCatalog(Paths);
        var root = await a.CreateAsync(Tmp);
        var child = await a.CreateAsync(Tmp, parentSessionId: root.Id);
        await a.SetBudgetAsync(root.Id, root.Id, 0, 1);
        async Task<TaskModelCharge?> Request(WorkspaceSessionCatalog store, string id)
        {
            try { return await store.AdmitChargeAsync(id, Guid.NewGuid(), Quote(.8m), default); }
            catch (MissionBudgetExceededException) { return null; }
        }
        var first = Assert.Single((await Task.WhenAll(Request(a, root.Id), Request(b, child.Id))).OfType<TaskModelCharge>());
        Assert.Equal(.8m, (await b.ReadBudgetAsync(child.Id)).HeldUsd);
        await b.SetUserLaneAsync(child.Id, "another", "second");
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.SetBudgetAsync(child.Id, root.Id, 1, 9));
        var reported = new TaskModelUsage(.35m, 4, 2, "reported");
        await a.RecordChargeAsync(first, reported, default);
        await b.RecordChargeAsync(first, reported, default);
        var next = await b.AdmitChargeAsync(child.Id, Guid.NewGuid(), Quote(.65m, "second"), default);
        Assert.NotNull(next);
        var view = await new WorkspaceSessionCatalog(Paths).ReadBudgetAsync(root.Id);
        Assert.Equal(.35m, view.CommittedUsd);
        Assert.Equal(0, view.RemainingUsd);
    }

    [Fact]
    public async Task Lost_provider_ack_survives_restart_and_child_deletion_without_another_paid_call()
    {
        var catalog = new WorkspaceSessionCatalog(Paths);
        var root = await catalog.CreateAsync(Tmp);
        var child = await catalog.CreateAsync(Tmp, parentSessionId: root.Id);
        await catalog.SetBudgetAsync(root.Id, root.Id, 0, 5);
        var charge = (await catalog.AdmitChargeAsync(child.Id, Guid.NewGuid(), Quote(1), default))!;
        await catalog.RecordChargeAsync(charge, null, default);
        var reopened = new WorkspaceSessionCatalog(Paths);
        await Assert.ThrowsAsync<MissionBudgetExceededException>(() => reopened.AdmitChargeAsync(root.Id, Guid.NewGuid(), Quote(.01m, "fallback"), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.DeleteAsync(root.Id));
        await reopened.DeleteAsync(child.Id);
        var view = await reopened.ReadBudgetAsync(root.Id);
        Assert.Equal(1, view.HeldUsd);
        Assert.Contains("reconciliation", view.HoldReason);
        await reopened.RecordChargeAsync(charge, new(.4m, 11, 3, "provider-statement"), default);
        await reopened.DeleteAsync(root.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SetBudgetAsync(root.Id, root.Id, 1, 15));
        Assert.Null(await catalog.GetAsync(root.Id));
    }

    [Fact]
    public async Task Exact_root_decision_accounts_full_uncertain_ceiling_and_late_usage_replaces_it_once()
    {
        var catalog = new WorkspaceSessionCatalog(Paths);
        var root = await catalog.CreateAsync(Tmp);
        var child = await catalog.CreateAsync(Tmp, parentSessionId: root.Id);
        await catalog.SetBudgetAsync(root.Id, root.Id, 0, 4);
        var charge = (await catalog.AdmitChargeAsync(child.Id, Guid.NewGuid(), Quote(3), default))!;
        await catalog.RecordChargeAsync(charge, null, default);
        var held = await catalog.ReadBudgetAsync(child.Id);
        Assert.Equal(charge.Attempt, Assert.Single(held.UncertainCharges).Attempt);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.AccountUncertainAsync(child.Id, root.Id, 1, charge.Attempt));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.AccountUncertainAsync(root.Id, root.Id, 0, charge.Attempt));
        var accounted = await catalog.AccountUncertainAsync(root.Id, root.Id, 1, charge.Attempt);
        Assert.Equal(3, accounted.CommittedUsd);
        Assert.Equal(3, accounted.ConservativelyAccountedUsd);
        Assert.Equal(1, accounted.RemainingUsd);
        Assert.Empty(accounted.UncertainCharges);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.AccountUncertainAsync(root.Id, root.Id, accounted.Revision, charge.Attempt));
        await catalog.RecordChargeAsync(charge, null, default);
        var actual = new TaskModelUsage(.25m, 2, 5, "reported-usd");
        await catalog.RecordChargeAsync(charge, actual, default);
        await catalog.RecordChargeAsync(charge, actual, default);
        var final = await catalog.ReadBudgetAsync(root.Id);
        Assert.Equal(.25m, final.CommittedUsd);
        Assert.Equal(0, final.ConservativelyAccountedUsd);
        Assert.Equal(3.75m, final.RemainingUsd);
    }

    [Fact]
    public async Task Cap_activation_fences_active_uncapped_child_and_checked_explicit_removal()
    {
        var a = new WorkspaceSessionCatalog(Paths);
        var b = new WorkspaceSessionCatalog(Paths);
        var root = await a.CreateAsync(Tmp);
        var child = await a.CreateAsync(Tmp, parentSessionId: root.Id);
        using (await a.OpenUnmeteredAsync(child.Id, default))
        using (await b.OpenUnmeteredAsync(root.Id, default))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => b.SetBudgetAsync(root.Id, root.Id, 0, 0));
            Assert.Null((await b.ReadBudgetAsync(child.Id)).LimitUsd);
        }
        await b.SetBudgetAsync(root.Id, root.Id, 0, 0);
        await Assert.ThrowsAsync<MissionBudgetExceededException>(() => a.OpenUnmeteredAsync(child.Id, default));
        await Assert.ThrowsAsync<MissionBudgetExceededException>(() => a.AdmitChargeAsync(child.Id, Guid.NewGuid(), null, default));
        Assert.NotNull(await a.AdmitChargeAsync(child.Id, Guid.NewGuid(), Quote(0), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SetBudgetAsync(root.Id, root.Id, 0, null));
        Assert.Null((await a.SetBudgetAsync(root.Id, root.Id, 1, null)).LimitUsd);
    }

    [Fact]
    public async Task Verified_non_dispatch_releases_and_initialized_missing_ledger_cannot_remove_cap()
    {
        var catalog = new WorkspaceSessionCatalog(Paths);
        var task = await catalog.CreateAsync(Tmp);
        await catalog.SetBudgetAsync(task.Id, task.Id, 0, 3);
        var charge = (await catalog.AdmitChargeAsync(task.Id, Guid.NewGuid(), Quote(3), default))!;
        await catalog.ReleaseUnspentAsync(charge, default);
        await catalog.ReleaseUnspentAsync(charge, default);
        Assert.Equal(3, (await catalog.ReadBudgetAsync(task.Id)).RemainingUsd);
        File.Delete(Assert.Single(Directory.GetFiles(Path.Combine(Paths.SessionsDirectory, "budgets"), "*.json")));
        await Assert.ThrowsAsync<InvalidDataException>(() => new WorkspaceSessionCatalog(Paths).AdmitChargeAsync(task.Id, Guid.NewGuid(), null, default));
    }
}
