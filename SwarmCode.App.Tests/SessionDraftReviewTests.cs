using System.Reflection;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Chat;
using SwarmCode.App.Components.Pages;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Goals;
using SwarmCore.Agent.Communication;
using SwarmCore.Coding.Files;
using SwarmCore.Coding.SelfImprovement;

namespace SwarmCode.App.Tests;

public sealed class SessionDraftReviewTests
{
    private static T Field<T>(Session page, string name) => (T)typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
    private static Task Invoke(Session page, string name, params object[] args) => (Task)typeof(Session).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, args)!;
    private static BunitContext Renderer(AppState app)
    {
        var result = new BunitContext(); result.JSInterop.Mode = JSRuntimeMode.Loose;
        result.Services.AddSingleton(app); result.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance); result.Services.AddSingleton<IdeIntegration>(); return result;
    }
    private static async Task Until(Func<bool> predicate)
    { using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)); while (!predicate()) await Task.Delay(10, deadline.Token); }
    private static async Task<IRenderedComponent<SessionRuntimeRebindTests.SessionLifecycleHarness>> Page(BunitContext renderer, string id)
    {
        var page = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(c => c.SessionId, id));
        await Until(() => !Field<bool>(page.Instance, "_attaching") && Field<object?>(page.Instance, "_runner") is not null); return page;
    }
    private static void Mailbox(AppState app, ControlledMailbox mailbox) => typeof(AppState).GetField("<GoalMailbox>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, mailbox);
    private static async Task Files(IRenderedComponent<SessionRuntimeRebindTests.SessionLifecycleHarness> page, params CodingAttachment[] files)
        => await page.InvokeAsync(() => Invoke(page.Instance, "OnAttachmentsChanged", new object[] { files }));
    private sealed class ControlledMailbox : IGoalMailbox, IGoalAttachmentMailbox
    {
        public static readonly Guid Goal = Guid.NewGuid();
        private static GoalContact Contact => new(Goal, "goal-conversation", "Recipient", "recipient", null, "Paused", 0);
        public bool HoldList, HoldSend, LoseAck, NoContacts, RejectNext;
        public TaskCompletionSource ListEntered = new(TaskCreationOptions.RunContinuationsAsynchronously), ListRelease = new(TaskCreationOptions.RunContinuationsAsynchronously), SendEntered = new(TaskCreationOptions.RunContinuationsAsynchronously), SendRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<GoalMessageCommand> Calls = [];
        private readonly Dictionary<string, GoalInboxMessage> _saved = [];
        public Task<GoalMailboxIdentity> GetIdentityAsync(CancellationToken ct = default) => Task.FromResult(new GoalMailboxIdentity("synthetic", "Code"));
        public async Task<IReadOnlyList<GoalContact>> ListAsync(CancellationToken ct = default)
        { ListEntered.TrySetResult(); if (HoldList) await ListRelease.Task.WaitAsync(ct); return NoContacts ? [] : [Contact]; }
        public Task<IReadOnlyList<GoalMessageAttachment>> PrepareAttachmentsAsync(Guid goalId, IReadOnlyList<CodingAttachment> files, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<GoalMessageAttachment>>(files.Select(f => new GoalMessageAttachment(f.Id, f.FileName, f.LocalPath, f.MediaType, f.Length, f.Sha256)).ToArray());
        public async Task<GoalInboxMessage> SendAsync(Guid goalId, GoalMessageCommand command, CancellationToken ct = default)
        {
            SendEntered.TrySetResult(); if (HoldSend) await SendRelease.Task.WaitAsync(ct); Calls.Add(command);
            if (RejectNext) { RejectNext = false; throw new GoalMessageRejectedException("synthetic known rejection"); }
            if (!_saved.TryGetValue(command.IdempotencyKey, out var saved)) _saved.Add(command.IdempotencyKey, saved = new(command.IdempotencyKey, goalId, _saved.Count + 1, command.Kind, command.Text, command.Origin, DateTimeOffset.UtcNow, GoalDeliveryState.Received) { Attachments = command.Attachments });
            if (LoseAck) { LoseAck = false; throw new IOException("lost synthetic acknowledgement"); } return saved;
        }
        public Task<GoalContact> RenameAsync(Guid id, string name, string handle, long version, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GoalMessageThread> ReadAsync(Guid id, long afterSequence = 0, int take = 200, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GoalDelivery?> BeginDeliveryAsync(Guid id, string conversation, string worker, int maxCharacters = 16000, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RecordDeliveryAsync(string id, GoalDeliveryState state, string? detail = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GoalReply> ReplyAsync(Guid id, string conversation, string delivery, string message, string text, GoalDeliveryState state, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Successful_non_precleared_mailbox_send_retires_original_draft_after_disposal()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var mailbox = new ControlledMailbox { HoldSend = true }; Mailbox(fixture.State, mailbox);
        await using var renderer = Renderer(fixture.State); var page = await Page(renderer, fixture.Session.Id);
        const string text = "@recipient persist exactly once";
        await page.InvokeAsync(() => Invoke(page.Instance, "OnDraftChanged", text));
        var sending = page.InvokeAsync(() => Invoke(page.Instance, "OnSendAsync", text));
        await mailbox.SendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        page.Dispose(); var back = await Page(renderer, fixture.Session.Id);
        Assert.Equal(text, Field<string>(back.Instance, "_draft"));
        mailbox.SendRelease.TrySetResult(); await sending.WaitAsync(TimeSpan.FromSeconds(10));
        await back.InvokeAsync(() => Task.CompletedTask);
        Assert.Equal("", Field<string>(back.Instance, "_draft")); Assert.Single(mailbox.Calls); Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }
    [Fact]
    public async Task Held_lane_lookup_new_intentional_empty_and_rejected_enqueue_do_not_restore_old_raw()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var mailbox = new ControlledMailbox { HoldList = true, NoContacts = true }; Mailbox(fixture.State, mailbox);
        await using var renderer = Renderer(fixture.State); var page = await Page(renderer, fixture.Session.Id);
        const string text = "@native original raw"; await page.InvokeAsync(() => Invoke(page.Instance, "OnDraftChanged", text));
        fixture.HoldRetirement = true; await fixture.SaveAsync("memory", """{"enabled":false}"""); await fixture.RetirementEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var sending = page.InvokeAsync(() => Invoke(page.Instance, "OnSendAsync", text));
        try
        {
            await mailbox.ListEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await page.InvokeAsync(() => Invoke(page.Instance, "OnDraftChanged", "")); mailbox.ListRelease.TrySetResult();
        }
        finally { mailbox.ListRelease.TrySetResult(); fixture.RetirementRelease.TrySetResult(); }
        await sending.WaitAsync(TimeSpan.FromSeconds(10)); await fixture.AppliedAsync();
        Assert.Equal("", Field<string>(page.Instance, "_draft")); Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }
    [Fact]
    public async Task Unconfirmed_mailbox_owns_pending_file_and_retry_retires_original_after_navigation()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var mailbox = new ControlledMailbox { LoseAck = true }; Mailbox(fixture.State, mailbox);
        await using var renderer = Renderer(fixture.State); var page = await Page(renderer, fixture.Session.Id);
        const string text = "@recipient pending exact source"; await page.InvokeAsync(() => Invoke(page.Instance, "OnDraftChanged", text));
        using var input = new MemoryStream("private pending attachment"u8.ToArray()); using var file = await fixture.State.ComposerDrafts.ImportAsync(fixture.Session.Id, "pending.txt", input);
        await Files(page, file.File); file.Dispose();
        await page.InvokeAsync(() => Invoke(page.Instance, "OnSendAsync", text));
        var draft = GoalInboxDraft.For(mailbox, "session:" + fixture.Session.Id); var command = draft.Pending;
        Assert.NotNull(command); await Files(page); await fixture.State.ComposerDrafts.DrainCleanupAsync();
        Assert.True(File.Exists(file.File.LocalPath)); // pending command still owns this exact source
        page.Dispose(); var back = await Page(renderer, fixture.Session.Id);
        await back.InvokeAsync(() => Invoke(back.Instance, "RetryGoalMessageAsync")); back.Dispose();
        var final = await Page(renderer, fixture.Session.Id);
        Assert.Null(draft.Pending); Assert.Equal("", Field<string>(final.Instance, "_draft"));
        Assert.Equal(2, mailbox.Calls.Count); Assert.All(mailbox.Calls, c => Assert.Equal(command!.IdempotencyKey, c.IdempotencyKey));
        Assert.True(File.Exists(file.File.LocalPath)); Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("newer mailbox draft")]
    [InlineData("@recipient pending exact source")]
    public async Task Held_retry_reconciles_original_command_after_disposal_and_preserves_newer_edits(string? newer)
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var mailbox = new ControlledMailbox { LoseAck = true }; Mailbox(fixture.State, mailbox);
        await using var renderer = Renderer(fixture.State); var page = await Page(renderer, fixture.Session.Id);
        const string text = "@recipient pending exact source"; await page.InvokeAsync(() => Invoke(page.Instance, "OnDraftChanged", text));
        await page.InvokeAsync(() => Invoke(page.Instance, "OnSendAsync", text));
        var draft = GoalInboxDraft.For(mailbox, "session:" + fixture.Session.Id); var pending = draft.Pending!;
        mailbox.HoldSend = true; mailbox.SendEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var retrying = page.InvokeAsync(() => Invoke(page.Instance, "RetryGoalMessageAsync"));
        await mailbox.SendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        page.Dispose(); var back = await Page(renderer, fixture.Session.Id);
        if (newer is not null) await back.InvokeAsync(() => Invoke(back.Instance, "OnDraftChanged", newer));
        mailbox.SendRelease.TrySetResult(); await retrying.WaitAsync(TimeSpan.FromSeconds(10));
        await back.InvokeAsync(() => Task.CompletedTask);
        Assert.Equal(newer ?? "", Field<string>(back.Instance, "_draft")); Assert.Null(draft.Pending);
        Assert.Equal(2, mailbox.Calls.Count); Assert.All(mailbox.Calls, c => Assert.Equal(pending.IdempotencyKey, c.IdempotencyKey));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }
    [Fact]
    public async Task Rejection_after_unconfirmed_delivery_keeps_exact_pending_ownership_and_blocks_changed_resend()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var mailbox = new ControlledMailbox { LoseAck = true }; Mailbox(fixture.State, mailbox);
        await using var renderer = Renderer(fixture.State); var page = await Page(renderer, fixture.Session.Id);
        const string text = "@recipient uncertain original"; await page.InvokeAsync(() => Invoke(page.Instance, "OnDraftChanged", text));
        using var file = await fixture.State.ComposerDrafts.ImportAsync(fixture.Session.Id, "pending.txt", new MemoryStream("pending ownership"u8.ToArray()));
        await Files(page, file.File); file.Dispose(); await page.InvokeAsync(() => Invoke(page.Instance, "OnSendAsync", text));
        var draft = GoalInboxDraft.For(mailbox, "session:" + fixture.Session.Id); var pending = draft.Pending!;
        await Files(page); await page.InvokeAsync(() => Invoke(page.Instance, "OnDraftChanged", "@recipient changed draft"));
        await page.InvokeAsync(() => Invoke(page.Instance, "OnSendAsync", "@recipient changed draft"));
        Assert.Single(mailbox.Calls); Assert.Same(pending, draft.Pending);
        mailbox.RejectNext = true; await page.InvokeAsync(() => Invoke(page.Instance, "RetryGoalMessageAsync"));
        await fixture.State.ComposerDrafts.DrainCleanupAsync(); Assert.True(File.Exists(file.File.LocalPath)); Assert.Same(pending, draft.Pending);
        page.Dispose(); var back = await Page(renderer, fixture.Session.Id); await back.InvokeAsync(() => Invoke(back.Instance, "RetryGoalMessageAsync"));
        Assert.Null(draft.Pending); Assert.Equal("@recipient changed draft", Field<string>(back.Instance, "_draft"));
        Assert.Equal(3, mailbox.Calls.Count); Assert.All(mailbox.Calls, c => Assert.Equal(pending.IdempotencyKey, c.IdempotencyKey)); Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }
    [Fact]
    public async Task Old_attachment_callback_cannot_enter_reopened_workspace_at_revision_zero()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync(); await using var renderer = Renderer(fixture.State); var page = await Page(renderer, fixture.Session.Id);
        var callbackProperty = typeof(Session).GetProperty("ComposerFileEdit", BindingFlags.Instance | BindingFlags.NonPublic);
        Func<long, IReadOnlyList<CodingAttachment>, Task<bool>> callback = callbackProperty is not null
            ? (Func<long, IReadOnlyList<CodingAttachment>, Task<bool>>)callbackProperty.GetValue(page.Instance)!
            : (revision, files) => (Task<bool>)typeof(Session).GetMethod("OnAttachmentEdit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page.Instance, new object[] { revision, files })!;
        var oldScope = fixture.State.Workspace!.RuntimeReloadScope; Assert.True(await fixture.State.OpenWorkspaceAsync(fixture.Root));
        await Until(() => !Field<bool>(page.Instance, "_attaching") && Field<Guid?>(page.Instance, "_attachedRuntimeScope") != oldScope);
        var file = new CodingAttachment("obsolete", "original", Path.Combine(fixture.Root, "user-owned-original.txt"), "text/plain", 1, "untrusted");
        Assert.False(await page.InvokeAsync(() => callback(0, new[] { file })));
        Assert.Empty(Field<IReadOnlyList<CodingAttachment>>(page.Instance, "_attachments"));
    }

    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> format) => throw new IOException("deliberate logger failure");
    }
    [Fact]
    public async Task Cleanup_attempts_every_copy_and_finalizes_bookkeeping_even_when_logging_throws()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var host = new SessionComposerDraftHost(fixture.State.Paths, new ThrowingLogger());
        using var a = await host.ImportAsync(fixture.Session.Id, "bad.txt", new MemoryStream("original"u8.ToArray()));
        using var b = await host.ImportAsync(fixture.Session.Id, "good.txt", new MemoryStream("good"u8.ToArray()));
        var editor = host.Store.Open(new(fixture.Root, Guid.Empty, fixture.Session.Id)); Assert.True(editor.SetFiles([a.File, b.File]));
        a.Dispose(); b.Dispose(); editor.Dispose(); await File.WriteAllTextAsync(a.File.LocalPath, "changed");
        await Assert.ThrowsAsync<AggregateException>(() => host.DisposeAsync().AsTask());
        Assert.True(File.Exists(a.File.LocalPath)); Assert.False(File.Exists(b.File.LocalPath)); Assert.Equal(0, host.PendingCleanupCount);
    }
    [Fact]
    public async Task Host_shutdown_adopts_real_outstanding_send_and_late_result_starts_no_cleanup()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var host = new SessionComposerDraftHost(fixture.State.Paths, NullLogger.Instance);
        using var file = await host.ImportAsync(fixture.Session.Id, "uncertain.txt", new MemoryStream("own uncertain copy"u8.ToArray()));
        var editor = host.Store.Open(new(fixture.Root, Guid.Empty, fixture.Session.Id)); Assert.True(editor.SetFiles([file.File])); file.Dispose();
        var send = editor.CaptureSend("unresolved", [file.File])!; editor.Dispose(); await host.DisposeAsync();
        send.Complete(false); send.Dispose();
        Assert.True(File.Exists(file.File.LocalPath)); Assert.Equal(0, host.PendingCleanupCount); Assert.Equal(0, host.LateReleaseAdoptions);
    }
    private sealed class HeldBacklog(ISelfImprovementBacklog durable) : ISelfImprovementBacklog
    {
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously), Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<SelfImprovementItem>> ListAsync(CancellationToken ct = default) => durable.ListAsync(ct);
        public Task<SelfImprovementItem?> GetAsync(string id, CancellationToken ct = default) => durable.GetAsync(id, ct);
        public async Task<(SelfImprovementItem Item, bool Created)> UpsertByFingerprintAsync(string fingerprint, Func<SelfImprovementItem> create, Func<SelfImprovementItem, SelfImprovementItem?> update, CancellationToken ct = default)
        { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); return await durable.UpsertByFingerprintAsync(fingerprint, create, update, ct); }
        public Task<SelfImprovementItem?> UpdateAsync(string id, Func<SelfImprovementItem, SelfImprovementItem?> change, long? expectedRevision = null, CancellationToken ct = default) => durable.UpdateAsync(id, change, expectedRevision, ct);
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => durable.DeleteAsync(id, ct);
    }
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "newer report draft")]
    [InlineData(false, "/bug durable report")]
    public async Task Durable_report_retires_captured_non_precleared_text_and_preserves_newer_revisions(bool navigate, string? newer)
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var durable = new JsonFileSelfImprovementBacklog(Path.Combine(fixture.Root, "own-report-backlog")); var held = new HeldBacklog(durable);
        var reporter = new SelfImprovementReporter(held, () => new SelfImprovementOptions { Enabled = false });
        typeof(AppState).GetField("<SelfImprovementReporter>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fixture.State, reporter);
        await using var renderer = Renderer(fixture.State); var page = await Page(renderer, fixture.Session.Id);
        await page.InvokeAsync(() => Invoke(page.Instance, "OnDraftChanged", "/bug durable report"));
        var sending = page.InvokeAsync(() => Invoke(page.Instance, "OnSendAsync", "/bug durable report"));
        await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (newer is not null) await page.InvokeAsync(() => Invoke(page.Instance, "OnDraftChanged", newer));
        if (navigate) page.Dispose();
        held.Release.TrySetResult(); await sending.WaitAsync(TimeSpan.FromSeconds(10));
        if (navigate) page = await Page(renderer, fixture.Session.Id);
        Assert.Equal(newer ?? "", Field<string>(page.Instance, "_draft"));
        Assert.Single(await durable.ListAsync()); Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }
    [Theory]
    [InlineData(false, null)]
    [InlineData(false, "newer goal draft")]
    [InlineData(true, null)]
    [InlineData(true, "")]
    public async Task Goal_start_receipt_reconciles_after_disposal_without_overwriting_replacement_editor(bool rejected, string? newer)
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync(); await using var renderer = Renderer(fixture.State);
        var page = await Page(renderer, fixture.Session.Id); const string text = "/goal synthetic owned objective";
        await page.InvokeAsync(() => Invoke(page.Instance, "OnDraftChanged", text));
        // Capture the same production receipt OnSend passes to the goal command before any await.
        var editor = Field<SessionComposerDraftStore.Editor>(page.Instance, "_draftEditor");
        using var send = editor.CaptureSend(text, [])!; Assert.True(send.TryClearText());
        var originalPage = page.Instance;
        var runner = Field<ConversationRunner>(originalPage, "_runner");
        page.Dispose(); var back = await Page(renderer, fixture.Session.Id);
        if (newer is not null) await back.InvokeAsync(() => Invoke(back.Instance, "OnDraftChanged", newer));
        if (rejected) await runner.DisposeAsync();
        await back.InvokeAsync(() => Invoke(originalPage, "RunGoalCommandAsync", "synthetic owned objective", Array.Empty<CodingAttachment>(), send));
        await back.InvokeAsync(() => Task.CompletedTask);
        Assert.Equal(newer ?? (rejected ? text : ""), Field<string>(back.Instance, "_draft"));
        Assert.Equal(!rejected, runner.IsGoalJob);
        if (rejected) Assert.False(fixture.Turn.Started.Task.IsCompleted);
        else
        {
            // Let the real goal runner reach its controlled inner producer before cancelling;
            // shutdown during its pre-turn catalog read would test a different startup race.
            await fixture.Turn.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            runner.Cancel();
            await ((Task)typeof(ConversationRunner).GetField("_turnTask", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(runner)!).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
