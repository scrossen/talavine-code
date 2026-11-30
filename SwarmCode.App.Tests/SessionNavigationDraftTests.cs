using System.Reflection;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SwarmCode.App.Components.Pages;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCore.Coding.Files;

namespace SwarmCode.App.Tests;

public sealed class SessionNavigationDraftTests
{
    private static T Field<T>(Session page, string name) => (T)typeof(Session).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!;
    private static Task Invoke(Session page, string name, params object[] args)
        => (Task)typeof(Session).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, args)!;
    private static BunitContext Renderer(AppState app)
    {
        var renderer = new BunitContext();
        renderer.JSInterop.Mode = JSRuntimeMode.Loose;
        renderer.Services.AddSingleton(app);
        renderer.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        renderer.Services.AddSingleton<IdeIntegration>();
        return renderer;
    }
    private static async Task Ready(IRenderedComponent<SessionRuntimeRebindTests.SessionLifecycleHarness> view)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (Field<bool>(view.Instance, "_attaching") || Field<object?>(view.Instance, "_runner") is null)
            await Task.Delay(10, timeout.Token);
    }
    private static async Task Files(IRenderedComponent<SessionRuntimeRebindTests.SessionLifecycleHarness> view, IReadOnlyList<CodingAttachment> files)
    {
        // Imported-attachment boundary: e06's production FilesChanged callback assigns
        // this field directly. Later source has a named callback with the same input.
        var callback = typeof(Session).GetMethod("OnAttachmentsChanged", BindingFlags.Instance | BindingFlags.NonPublic);
        await view.InvokeAsync(async () =>
        {
            if (callback is null) typeof(Session).GetField("_attachments", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view.Instance, files);
            else await (Task)callback.Invoke(view.Instance, new object[] { files })!;
        });
    }

    [Fact]
    public async Task Production_dispose_and_recreate_restores_exact_text_and_imported_attachment_without_a_reload()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var renderer = Renderer(fixture.State);
        var host = fixture.State.Workspace;
        var original = Path.Combine(fixture.Root, "original.txt");
        const string text = "Candidate settings verification draft — preserve this exact text.";
        await File.WriteAllTextAsync(original, "original file remains user owned");
        await using var stream = File.OpenRead(original);
        var imported = await new AttachmentStore(fixture.State.Paths).ImportAsync(fixture.Session.Id, "original.txt", stream);
        var first = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await Ready(first);
        await first.InvokeAsync(() => Invoke(first.Instance, "OnDraftChanged", text));
        await Files(first, new[] { imported });
        first.Dispose(); // actual production Dispose -> Detach
        var second = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await Ready(second);
        Assert.Same(host, fixture.State.Workspace);
        Assert.Equal(text, Field<string>(second.Instance, "_draft"));
        Assert.Equal(imported, Assert.Single(Field<IReadOnlyList<CodingAttachment>>(second.Instance, "_attachments")));
        Assert.True(File.Exists(imported.LocalPath));
        Assert.Equal("original file remains user owned", await File.ReadAllTextAsync(original));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }

    [Fact]
    public async Task Replacement_component_edits_and_removals_win_over_old_callbacks_and_late_dispose()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var renderer = Renderer(fixture.State);
        var first = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await Ready(first);
        await first.InvokeAsync(() => Invoke(first.Instance, "OnDraftChanged", "old draft"));
        using var input = new MemoryStream("synthetic file"u8.ToArray());
        using var imported = await fixture.State.ComposerDrafts.ImportAsync(fixture.Session.Id, "copy.txt", input);
        await Files(first, new[] { imported.File });
        imported.Dispose();
        var oldRevision = (long)typeof(Session).GetProperty("ComposerFilesRevision", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(first.Instance)!;
        var second = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await Ready(second);
        await second.InvokeAsync(() => Invoke(second.Instance, "OnDraftChanged", "newer draft"));
        await Files(second, Array.Empty<CodingAttachment>());
        await second.InvokeAsync(() => Invoke(second.Instance, "OnDraftChanged", "")); // intentional empty
        var apply = (Func<long, IReadOnlyList<CodingAttachment>, Task<bool>>)typeof(Session).GetProperty("ComposerFileEdit", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(second.Instance)!;
        var accepted = await second.InvokeAsync(() => apply(oldRevision, new[] { imported.File }));
        Assert.False(accepted);
        await first.InvokeAsync(() => Invoke(first.Instance, "OnDraftChanged", "stale callback"));
        await Files(first, new[] { imported.File });
        first.Dispose(); second.Dispose();
        var third = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await Ready(third);
        Assert.Equal("", Field<string>(third.Instance, "_draft"));
        Assert.Empty(Field<IReadOnlyList<CodingAttachment>>(third.Instance, "_attachments"));
        await fixture.State.ComposerDrafts.DrainCleanupAsync();
        Assert.False(File.Exists(imported.File.LocalPath));
        Assert.False(fixture.Turn.Started.Task.IsCompleted);
    }

    [Fact]
    public async Task Session_navigation_is_isolated_and_returns_each_sessions_own_draft()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var renderer = Renderer(fixture.State);
        var other = await fixture.State.Sessions.CreateAsync(fixture.Root, laneName: "native");
        var first = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await Ready(first); await first.InvokeAsync(() => Invoke(first.Instance, "OnDraftChanged", "first session")); first.Dispose();
        var second = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, other.Id));
        await Ready(second); Assert.Equal("", Field<string>(second.Instance, "_draft"));
        await second.InvokeAsync(() => Invoke(second.Instance, "OnDraftChanged", "second session")); second.Dispose();
        var back = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await Ready(back); Assert.Equal("first session", Field<string>(back.Instance, "_draft"));
    }

    [Fact]
    public async Task Accepted_send_then_clear_and_navigation_never_restore_old_text_or_files()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var renderer = Renderer(fixture.State);
        var first = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await Ready(first);
        using var input = new MemoryStream("accepted file"u8.ToArray());
        using var imported = await fixture.State.ComposerDrafts.ImportAsync(fixture.Session.Id, "accepted.txt", input);
        await first.InvokeAsync(() => Invoke(first.Instance, "OnDraftChanged", "send once"));
        await Files(first, new[] { imported.File }); imported.Dispose();
        await first.InvokeAsync(() => Invoke(first.Instance, "OnSendAsync", "send once"));
        await fixture.Turn.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Turn.Release.TrySetResult();
        first.Dispose();
        var second = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await Ready(second);
        Assert.Equal("", Field<string>(second.Instance, "_draft")); Assert.Empty(Field<IReadOnlyList<CodingAttachment>>(second.Instance, "_attachments"));
        Assert.True(File.Exists(imported.File.LocalPath)); // accepted immutable copy belongs to the transcript/session
        await second.InvokeAsync(() => Invoke(second.Instance, "OnDraftChanged", "/clear"));
        await second.InvokeAsync(() => Invoke(second.Instance, "OnSendAsync", "/clear")); second.Dispose();
        var third = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await Ready(third); Assert.Equal("", Field<string>(third.Instance, "_draft")); Assert.Empty(Field<IReadOnlyList<CodingAttachment>>(third.Instance, "_attachments"));
        Assert.Empty(fixture.State.TryGetRunner(fixture.Session.Id)!.QueuedMessages);
    }

    [Fact]
    public async Task Rejected_send_finishing_after_page_disposal_recovers_original_session_draft_without_replay()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        await using var renderer = Renderer(fixture.State);
        var first = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await Ready(first);
        await first.InvokeAsync(() => Invoke(first.Instance, "OnDraftChanged", "recover after navigation"));
        using var input = new MemoryStream("rejected file"u8.ToArray());
        using var imported = await fixture.State.ComposerDrafts.ImportAsync(fixture.Session.Id, "rejected.txt", input);
        await Files(first, new[] { imported.File }); imported.Dispose();
        fixture.HoldRetirement = true;
        await fixture.SaveAsync("memory", """{"enabled":false}""");
        await fixture.RetirementEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var sending = first.InvokeAsync(() => Invoke(first.Instance, "OnSendAsync", "recover after navigation"));
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (Field<string>(first.Instance, "_draft") != "") await Task.Delay(10, timeout.Token);
            first.Dispose();
        }
        finally { fixture.RetirementRelease.TrySetResult(); }
        await sending.WaitAsync(TimeSpan.FromSeconds(10)); await fixture.AppliedAsync();
        var back = renderer.Render<SessionRuntimeRebindTests.SessionLifecycleHarness>(p => p.Add(x => x.SessionId, fixture.Session.Id));
        await Ready(back);
        Assert.Equal("recover after navigation", Field<string>(back.Instance, "_draft"));
        Assert.Equal(imported.File, Assert.Single(Field<IReadOnlyList<CodingAttachment>>(back.Instance, "_attachments")));
        Assert.True(File.Exists(imported.File.LocalPath)); Assert.False(fixture.Turn.Started.Task.IsCompleted);
        Assert.Empty(fixture.State.TryGetRunner(fixture.Session.Id)!.QueuedMessages);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    [Fact]
    public async Task Real_imports_are_released_after_capacity_and_age_eviction_while_user_originals_survive()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var clock = new Clock();
        using var store = new SessionComposerDraftStore(1, TimeSpan.FromMinutes(1), clock);
        await using var host = new SessionComposerDraftHost(fixture.State.Paths, NullLogger.Instance, store);
        var original = Path.Combine(fixture.Root, "original-user-file.txt");
        await File.WriteAllTextAsync(original, "do not delete");
        await using var stream = File.OpenRead(original);
        using var imported = await host.ImportAsync(fixture.Session.Id, "private-copy.txt", stream);
        var first = store.Open(new(fixture.Root, Guid.Empty, fixture.Session.Id));
        Assert.True(first.SetFiles(new[] { imported.File })); imported.Dispose(); first.Dispose();
        using (var other = store.Open(new(fixture.Root, Guid.Empty, "second"))) Assert.Equal(1, store.Count);
        await host.DrainCleanupAsync(); Assert.False(File.Exists(imported.File.LocalPath));
        using var moreInput = new MemoryStream("age bounded"u8.ToArray());
        using var more = await host.ImportAsync("second", "age.txt", moreInput);
        using (var other = store.Open(new(fixture.Root, Guid.Empty, "second"))) Assert.True(other.SetFiles(new[] { more.File }));
        more.Dispose(); clock.Now += TimeSpan.FromMinutes(2); store.Sweep();
        await host.DrainCleanupAsync(); Assert.Equal(0, store.Count); Assert.False(File.Exists(more.File.LocalPath));
        Assert.Equal("do not delete", await File.ReadAllTextAsync(original));
        // An imported copy whose intake never publishes also has a bounded reservation.
        using var abandonedInput = new MemoryStream("never attached"u8.ToArray());
        var abandoned = await host.ImportAsync(fixture.Session.Id, "abandoned.txt", abandonedInput);
        abandoned.Dispose(); await host.DrainCleanupAsync(); Assert.False(File.Exists(abandoned.File.LocalPath));
    }

    private sealed class HeldImportStream : MemoryStream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            // Deliberately delay observing cancellation until the owned read is released.
            await Release.Task;
            ct.ThrowIfCancellationRequested();
            return 0;
        }
    }
    [Fact]
    public async Task Profile_host_disposal_drains_inflight_import_and_unpublished_reservations_without_touching_originals()
    {
        await using var fixture = await RuntimeSettingsLifecycleTests.Fixture.OpenAsync();
        var host = new SessionComposerDraftHost(fixture.State.Paths, NullLogger.Instance);
        using var pending = new HeldImportStream();
        var importing = host.ImportAsync(fixture.Session.Id, "pending.txt", pending);
        await pending.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var complete = new MemoryStream("not published"u8.ToArray());
        var unpublished = await host.ImportAsync(fixture.Session.Id, "unpublished.txt", complete);
        var closing = host.DisposeAsync().AsTask();
        Assert.False(closing.IsCompleted); // must not return while a producer can still enqueue cleanup
        pending.Release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => importing);
        await closing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(File.Exists(unpublished.File.LocalPath));
        unpublished.Dispose(); await host.DisposeAsync(); // late intake finally is idempotent
        var root = Path.Combine(fixture.State.Paths.SessionsDirectory, "attachments", fixture.Session.Id);
        Assert.Empty(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories));
    }
}
