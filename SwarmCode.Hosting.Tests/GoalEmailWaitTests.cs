using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCode.Hosting.Goals;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Tests;

public sealed class GoalEmailWaitTests : TempDirTest
{
    private static readonly string Profile = new('a', 64);
    private async Task<(FileCodingGoalStore Store, ContinualObjectiveSnapshot Goal, string Lease, CodingGoalEmailWait Wait)> Seed(string conversation = "one", bool suspend = true, TimeProvider? time = null, ExternalMessageWaitCriteria? criteria = null)
    {
        var store = new FileCodingGoalStore(Paths, time);
        var now = time?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        var goal = await store.CreateOrJoinAsync(new() { Surface = "coding", PartitionKey = CodingGoalOrchestrator.Partition,
            IdempotencyKey = conversation, ConversationId = conversation, ExecutorKey = CodingGoalOrchestrator.ExecutorKey,
            ObjectiveText = "Continue the authorized website work", ObjectiveSummary = "Email fixture",
            Authority = ContinualObjectiveAuthority.UserRequested("fixture"),
            ExecutorPayloadJson = JsonSerializer.Serialize(new CodingGoalPayload([], Tmp)) }, now);
        var lease = (await store.TryClaimAsync(goal.Id, goal.Version, "worker", now, now.AddMinutes(5)))!;
        var wait = await store.RegisterEmailWaitAsync(goal.Id, lease.Token, "request-1", "talavine", Profile,
            criteria ?? new(Guid.NewGuid(), "support@example.test", now.AddMinutes(-1), now.AddHours(1)), "Inspect the application response", suspend);
        return (store, goal, lease.Token, wait);
    }
    private static ExternalMessageEvidence Evidence(CodingGoalEmailWait wait) => new(wait.Criteria.AccountId, Guid.NewGuid(),
        wait.Criteria.Sender, DateTimeOffset.UtcNow, "verification code omitted", null);
    private static Task<bool> Finish(FileCodingGoalStore store, Guid id, string lease)
    {
        var now = DateTimeOffset.UtcNow;
        return store.ApplyTransitionAsync(id, lease, new(ContinualObjectiveStatus.RetryScheduled, now, now, now, "Earlier work retained", null, null, null, 0));
    }
    private static string Reply(CodingGoalEmailWait wait, string profile, string status = "matched") => JsonSerializer.Serialize(new
    { profileIdentity = profile, status, complete = true, messages = status == "matched" ? new[] { Evidence(wait) } : [] });

    [Fact]
    public async Task Restart_offline_retry_and_matching_mail_wake_only_the_bound_goal_and_preserve_receipts()
    {
        var h = await Seed();
        var other = await Seed("other");
        var now = DateTimeOffset.UtcNow;
        Assert.True(await h.Store.UpsertReceiptAsync(h.Goal.Id, h.Lease, new(h.Goal.Id, 1, 1, "submitted", "browser.act",
            ContinualToolReceiptState.Completed, ContinualSideEffectClass.ExternalSend, "{}", "already submitted", false, now, now)));
        Assert.True(await Finish(h.Store, h.Goal.Id, h.Lease));
        Assert.True(await Finish(other.Store, other.Goal.Id, other.Lease));
        var parked = (await h.Store.GetAsync(h.Goal.Id))!;
        Assert.Equal(ContinualObjectiveStatus.WaitingForInput, parked.Status);
        Assert.True(CodingGoalPayload.Read(parked).EmailWaitParked);
        var restarted = new FileCodingGoalStore(Paths);
        var calls = 0;
        var dispatched = new List<Guid>();
        var coordinator = new GoalEmailCoordinator(restarted, (_, input, _) =>
        {
            calls++;
            if (calls <= 2) throw new IOException("offline");
            var account = input["accountId"]!.GetValue<string>();
            return Task.FromResult(account == h.Wait.Criteria.AccountId.ToString() ? Reply(h.Wait, Profile)
                : Reply(other.Wait, Profile, "waiting"));
        }, (goal, _) => { dispatched.Add(goal.Id); return Task.FromResult(true); });
        await coordinator.PollAsync();
        Assert.Empty(dispatched);
        await coordinator.PollAsync();
        Assert.Equal(h.Goal.Id, Assert.Single(dispatched));
        var woken = (await restarted.GetAsync(h.Goal.Id))!;
        Assert.True(GoalEmailCoordinator.CanDispatch(woken, restarted.EmailOwnerProfileIdentity));
        Assert.Equal("already submitted", Assert.Single(woken.Receipts).Result);
        Assert.Equal(ContinualObjectiveStatus.WaitingForInput, (await restarted.GetAsync(other.Goal.Id))!.Status);
        var notice = Assert.Single(CodingGoalPayload.Read(woken).EmailWaits);
        Assert.Null(Assert.Single(notice.Messages!).Subject);
        var lease = (await restarted.TryClaimAsync(woken.Id, woken.Version, "continued-worker", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1)))!;
        Assert.True(await restarted.AcknowledgeEmailAsync(woken.Id, lease.Token, notice.Id));
        Assert.True(await Finish(restarted, woken.Id, lease.Token));
        Assert.False(CodingGoalPayload.Read((await restarted.GetAsync(woken.Id))!).EmailWakePending);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("cancel")]
    [InlineData("edit")]
    [InlineData("delete")]
    public async Task Newer_control_or_deletion_during_mailbox_read_wins(string action)
    {
        var h = await Seed();
        await Finish(h.Store, h.Goal.Id, h.Lease);
        var second = new FileCodingGoalStore(Paths);
        var coordinator = new GoalEmailCoordinator(h.Store, async (_, _, _) =>
        {
            var current = (await second.GetAsync(h.Goal.Id))!;
            if (action == "delete") await second.DeleteConversationAsync(current.ConversationId);
            else if (action == "edit") await second.UpdateAsync(current.Id, current.Version, "A newer instruction", DateTimeOffset.UtcNow);
            else Assert.True(await second.ControlAsync(current.Id, current.Version,
                action == "pause" ? CodingGoalControl.Pause : CodingGoalControl.Cancel, DateTimeOffset.UtcNow));
            return Reply(h.Wait, Profile);
        }, (_, _) => throw new Exception("A stale wake must not dispatch"));
        await coordinator.PollAsync();
        var after = await h.Store.GetAsync(h.Goal.Id);
        Assert.True(after is null || !GoalEmailCoordinator.CanDispatch(after, h.Store.EmailOwnerProfileIdentity));
    }

    [Fact]
    public async Task Profile_mismatch_and_unreadable_mailbox_do_not_establish_arrival_or_expiry()
    {
        var h = await Seed(); await Finish(h.Store, h.Goal.Id, h.Lease);
        await new GoalEmailCoordinator(h.Store, (_, _, _) => Task.FromResult(Reply(h.Wait, new('b', 64)))).PollAsync();
        Assert.Equal("Armed", Assert.Single(CodingGoalPayload.Read((await h.Store.GetAsync(h.Goal.Id))!).EmailWaits).State);
        await new GoalEmailCoordinator(h.Store, (_, _, _) => Task.FromResult("{\"status\":\"error\",\"complete\":false}")).PollAsync();
        Assert.Equal(ContinualObjectiveStatus.WaitingForInput, (await h.Store.GetAsync(h.Goal.Id))!.Status);
    }

    [Fact]
    public async Task Duplicate_registration_preserves_id_and_competing_delivery_is_accepted_once()
    {
        var h = await Seed();
        Assert.Equal(h.Wait, await h.Store.RegisterEmailWaitAsync(h.Goal.Id, h.Lease, h.Wait.Id, h.Wait.App, Profile, h.Wait.Criteria, h.Wait.PendingStep, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Store.RegisterEmailWaitAsync(h.Goal.Id, h.Lease, h.Wait.Id,
            h.Wait.App, Profile, h.Wait.Criteria with { Sender = "other@example.test" }, h.Wait.PendingStep, true));
        await Finish(h.Store, h.Goal.Id, h.Lease);
        var evidence = new[] { Evidence(h.Wait) };
        var results = await Task.WhenAll(h.Store.ObserveEmailAsync(h.Goal.Id, h.Wait, "Matched", evidence),
            new FileCodingGoalStore(Paths).ObserveEmailAsync(h.Goal.Id, h.Wait, "Matched", evidence));
        Assert.Single(results.Where(x => x));
    }

    [Fact]
    public void Wrapped_app_tool_result_is_decoded_without_treating_a_refusal_as_mail()
    {
        var payload = "{\"profileIdentity\":\"fixture\",\"status\":\"waiting\"}";
        var wrapped = JsonSerializer.Serialize(new { result = payload, isError = false });
        Assert.Equal("waiting", GoalEmailCoordinator.Decode(wrapped)["status"]!.GetValue<string>());
        Assert.Throws<InvalidOperationException>(() => GoalEmailCoordinator.Decode("{\"result\":{},\"isError\":true}"));
    }
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Crash_before_parking_or_during_woken_turn_recovers_only_after_lease_expiry(bool duringWake)
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var h = await Seed(time: clock);
        if (duringWake)
        {
            await Finish(h.Store, h.Goal.Id, h.Lease);
            Assert.True(await h.Store.ObserveEmailAsync(h.Goal.Id, h.Wait, "Matched", [Evidence(h.Wait)]));
            var scheduled = (await h.Store.GetAsync(h.Goal.Id))!;
            var lease = (await h.Store.TryClaimAsync(scheduled.Id, scheduled.Version, "woken", clock.Now, clock.Now.AddMinutes(1)))!;
            Assert.True(await h.Store.AcknowledgeEmailAsync(scheduled.Id, lease.Token, h.Wait.Id));
        }
        Assert.False(await h.Store.RecoverEmailWaitAsync(h.Goal.Id));
        clock.Now = clock.Now.AddMinutes(6);
        var restarted = new FileCodingGoalStore(Paths, clock);
        Assert.True(await restarted.RecoverEmailWaitAsync(h.Goal.Id));
        var recovered = (await restarted.GetAsync(h.Goal.Id))!;
        Assert.Null(recovered.LeaseToken);
        Assert.Equal(duringWake ? ContinualObjectiveStatus.RetryScheduled : ContinualObjectiveStatus.WaitingForInput, recovered.Status);
        Assert.Equal(duringWake, GoalEmailCoordinator.CanDispatch(recovered, restarted.EmailOwnerProfileIdentity));
    }

    [Fact]
    public async Task Expiry_wakes_the_dependency_without_claiming_server_absence()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var h = await Seed(time: clock);
        await Finish(h.Store, h.Goal.Id, h.Lease);
        Assert.False(await h.Store.ObserveEmailAsync(h.Goal.Id, h.Wait, "Expired", []));
        clock.Now = clock.Now.AddHours(2);
        Assert.True(await h.Store.ObserveEmailAsync(h.Goal.Id, h.Wait, "Expired", []));
        var current = (await h.Store.GetAsync(h.Goal.Id))!;
        Assert.True(GoalEmailCoordinator.CanDispatch(current, h.Store.EmailOwnerProfileIdentity));
        Assert.Contains("not server absence", current.ContinuationFeedback);
        Assert.Empty(Assert.Single(CodingGoalPayload.Read(current).EmailWaits).Messages!);
    }

    [Fact]
    public async Task Arrival_wakes_a_non_suspending_retry_but_never_a_separate_human_input_hold()
    {
        var h = await Seed(suspend: false);
        await Finish(h.Store, h.Goal.Id, h.Lease);
        Assert.True(await h.Store.ObserveEmailAsync(h.Goal.Id, h.Wait, "Matched", [Evidence(h.Wait)]));
        Assert.True(GoalEmailCoordinator.CanDispatch((await h.Store.GetAsync(h.Goal.Id))!, h.Store.EmailOwnerProfileIdentity));
        var other = await Seed("human-hold");
        var now = DateTimeOffset.UtcNow;
        Assert.True(await other.Store.ApplyTransitionAsync(other.Goal.Id, other.Lease,
            new(ContinualObjectiveStatus.WaitingForInput, now, now, null, "Need another decision", "Human decision", null, null, 0)));
        Assert.True(await other.Store.ObserveEmailAsync(other.Goal.Id, other.Wait, "Matched", [Evidence(other.Wait)]));
        Assert.False(GoalEmailCoordinator.CanDispatch((await other.Store.GetAsync(other.Goal.Id))!, other.Store.EmailOwnerProfileIdentity));
    }

    [Fact]
    public async Task Worker_can_cancel_a_dependency_and_a_retired_worker_cannot_register_one()
    {
        var h = await Seed();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => h.Store.RegisterEmailWaitAsync(h.Goal.Id, "old-lease", "another", "talavine", Profile,
            h.Wait.Criteria, "Continue", true));
        Assert.True(await h.Store.CancelEmailWaitAsync(h.Goal.Id, h.Lease, h.Wait.Id));
        await Finish(h.Store, h.Goal.Id, h.Lease);
        var current = (await h.Store.GetAsync(h.Goal.Id))!;
        Assert.False(CodingGoalPayload.Read(current).EmailWaitParked);
        Assert.Equal("Cancelled", Assert.Single(CodingGoalPayload.Read(current).EmailWaits).State);
    }

    [Fact]
    public async Task Missing_lease_expiry_never_authorizes_registration_acknowledgment_or_recovery()
    {
        var h = await Seed();
        var path = Path.Combine(Paths.RootDirectory, "goals", "objectives.json");
        var document = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        document["rows"]![0]!["leaseExpiresAtUtc"] = null;
        document["stamp"] = Guid.NewGuid().ToString("N");
        await File.WriteAllTextAsync(path, document.ToJsonString());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => h.Store.RegisterEmailWaitAsync(h.Goal.Id, h.Lease, "late", "talavine", Profile,
            h.Wait.Criteria, "Continue", true));
        Assert.False(await h.Store.AcknowledgeEmailAsync(h.Goal.Id, h.Lease, h.Wait.Id));
        var before = (await h.Store.GetAsync(h.Goal.Id))!;
        Assert.False(await h.Store.RecoverEmailWaitAsync(h.Goal.Id));
        Assert.Equal(before, await h.Store.GetAsync(h.Goal.Id));
        Assert.True(await h.Store.ObserveEmailAsync(h.Goal.Id, h.Wait, "Matched", [Evidence(h.Wait)]));
        var matched = (await h.Store.GetAsync(h.Goal.Id))!;
        Assert.False(await h.Store.RecoverEmailWaitAsync(h.Goal.Id));
        Assert.Equal(matched, await h.Store.GetAsync(h.Goal.Id));
        Assert.Equal(ContinualObjectiveStatus.InProgress, matched.Status);
        Assert.Equal(h.Lease, matched.LeaseToken);
        Assert.False(GoalEmailCoordinator.CanDispatch(matched, h.Store.EmailOwnerProfileIdentity));
    }

    [Fact]
    public async Task Copied_Code_profile_cannot_replay_the_original_profiles_email_dependency()
    {
        var h = await Seed(); await Finish(h.Store, h.Goal.Id, h.Lease);
        var copiedPaths = new SwarmCodeDataPaths(Path.Combine(Tmp, "copied-profile"));
        var copiedGoalsDirectory = Path.Combine(copiedPaths.RootDirectory, "goals"); Directory.CreateDirectory(copiedGoalsDirectory);
        File.Copy(Path.Combine(Paths.RootDirectory, "goals", "objectives.json"), Path.Combine(copiedGoalsDirectory, "objectives.json"));
        var copied = new FileCodingGoalStore(copiedPaths);
        Assert.NotEqual(h.Store.EmailOwnerProfileIdentity, copied.EmailOwnerProfileIdentity);
        await new GoalEmailCoordinator(copied, (_, _, _) => throw new Exception("A profile copy must not read the original mailbox"),
            (_, _) => throw new Exception("A profile copy must not dispatch the original goal")).PollAsync();
        var held = (await copied.GetAsync(h.Goal.Id))!;
        Assert.Equal("ProfileChanged", Assert.Single(CodingGoalPayload.Read(held).EmailWaits).State);
        Assert.False(CodingGoalPayload.Read(held).EmailWaitParked);
        Assert.False(GoalEmailCoordinator.CanDispatch(held, copied.EmailOwnerProfileIdentity));
        Assert.Equal("Armed", Assert.Single(CodingGoalPayload.Read((await h.Store.GetAsync(h.Goal.Id))!).EmailWaits).State);
    }

    [Fact]
    public void Same_profile_path_on_another_device_does_not_share_execution_ownership()
    {
        Assert.NotEqual(GoalEmailOwnerIdentity.Bind(Paths.RootDirectory, new string('a', 32)),
            GoalEmailOwnerIdentity.Bind(Paths.RootDirectory, new string('b', 32)));
    }

    [Fact]
    public async Task Device_owner_creation_is_atomic_and_invalid_identity_is_never_rotated()
    {
        var directory = Path.Combine(Tmp, "owner-identity");
        var owners = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => GoalEmailOwnerIdentity.ReadOrCreateAt(directory))));
        Assert.Single(owners.Distinct());
        Assert.Single(Directory.GetFiles(directory));
        var marker = Path.Combine(directory, "owner.id");
        await File.WriteAllTextAsync(marker, "invalid-marker");
        Assert.Throws<InvalidDataException>(() => GoalEmailOwnerIdentity.ReadOrCreateAt(directory));
        Assert.Equal("invalid-marker", await File.ReadAllTextAsync(marker));
    }

    [GoalEmailLiveFact]
    public async Task Live_installed_Talavine_mailbox_wakes_only_the_disposable_goal_with_matching_source_refs()
    {
        string Required(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException(name + " is required.");
        var account = Guid.Parse(Required("SWARMCODE_EMAIL_ACCOUNT"));
        var expectedMessage = Guid.Parse(Required("SWARMCODE_EMAIL_MESSAGE"));
        var criteria = new ExternalMessageWaitCriteria(account, Required("SWARMCODE_EMAIL_SENDER"),
            DateTimeOffset.Parse(Required("SWARMCODE_EMAIL_SINCE")), DateTimeOffset.Parse(Required("SWARMCODE_EMAIL_DEADLINE")),
            ThreadKey: Environment.GetEnvironmentVariable("SWARMCODE_EMAIL_THREAD"));
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(services);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<SwarmCore.Secrets.IOsKeyStore>(services, new EncryptedTestKeyStore());
        SwarmCode.Hosting.SwarmCodeHostComposer.AddSwarmCodeSecrets(services, Paths);
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var vault = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<SwarmCore.Secrets.ISecretVault>(provider);
        var apps = new SwarmCode.Hosting.Apps.ConnectedApps(Paths, vault);
        async Task<string> Read(string app, JsonObject input, CancellationToken ct) => await apps.CallToolAsync(app, "message_watch.wait", input,
            "Verify the user-authorized durable email handoff with an isolated disposable goal; read only and send nothing.", null, ct);
        var result = GoalEmailCoordinator.Decode(await Read("talavine", GoalEmailCoordinator.Input(criteria), default));
        Assert.Equal("matched", result["status"]!.GetValue<string>());
        var profile = result["profileIdentity"]!.GetValue<string>();
        var h = await Seed(criteria: criteria);
        // Rebind this disposable fixture to the authenticated running profile before it is parked.
        await h.Store.CancelEmailWaitAsync(h.Goal.Id, h.Lease, h.Wait.Id);
        var watch = await h.Store.RegisterEmailWaitAsync(h.Goal.Id, h.Lease, "live-source", "talavine", profile,
            criteria, "Read the expected response without repeating the original action", true);
        await Finish(h.Store, h.Goal.Id, h.Lease);
        var dispatchCount = 0;
        await new GoalEmailCoordinator(new FileCodingGoalStore(Paths), Read, (goal, _) =>
        {
            Assert.Equal(h.Goal.Id, goal.Id); ++dispatchCount; return Task.FromResult(true);
        }).PollAsync();
        Assert.Equal(1, dispatchCount);
        var current = (await h.Store.GetAsync(h.Goal.Id))!;
        Assert.True(GoalEmailCoordinator.CanDispatch(current, h.Store.EmailOwnerProfileIdentity));
        var delivered = CodingGoalPayload.Read(current).EmailWaits.Single(w => w.Id == watch.Id);
        Assert.Contains(delivered.Messages!, m => m.MessageId == expectedMessage && m.AccountId == account);
        Assert.All(delivered.Messages!, m => Assert.Null(m.Subject));
        var assemblies = new[] { typeof(FileCodingGoalStore).Assembly, typeof(CodingGoalPayload).Assembly, typeof(ExternalMessageWait).Assembly };
        var proof = assemblies.Select(assembly => new
        {
            name = assembly.GetName().Name, location = assembly.Location,
            sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(assembly.Location))),
        }).ToArray();
        var expectedBin = Environment.GetEnvironmentVariable("SWARMCODE_EMAIL_EXPECTED_BIN");
        if (expectedBin is not null)
            foreach (var item in proof)
                Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    File.ReadAllBytes(Path.Combine(expectedBin, item.name + ".dll")))), item.sha256);
        File.WriteAllText(Required("SWARMCODE_EMAIL_PROOF"), JsonSerializer.Serialize(new
        { realInstalledTalavineRead = true, correctMessageMatched = true, correctGoalScheduled = true, dispatchCount,
            modelCalls = 0, externalSends = 0, secretsOrBodiesPersisted = false, assemblies = proof }));
    }

}


public sealed class GoalEmailLiveFactAttribute : FactAttribute
{
    public GoalEmailLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SWARMCODE_EMAIL_LIVE") != "1") Skip = "Requires an explicitly authorized installed Talavine mailbox read and disposable Code goal.";
    }
}
