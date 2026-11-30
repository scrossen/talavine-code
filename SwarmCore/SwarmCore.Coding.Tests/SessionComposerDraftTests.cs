using SwarmCore.Coding.Files;

namespace SwarmCore.Coding.Tests;

public sealed class SessionComposerDraftTests
{
    private static ComposerDraftKey Key(string id = "session", string root = "/workspace", Guid? scope = null) => new(root, scope ?? Guid.Empty, id);
    private static CodingAttachment File(string id) => new(id, id, "/user/original/" + id, "text/plain", 5, "hash");
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    [Fact]
    public void Replacement_writer_rejects_old_fields_and_dispose_without_overwriting_intentional_clears()
    {
        using var store = new SessionComposerDraftStore();
        var old = store.Open(Key());
        Assert.True(old.SetText("old")); Assert.True(old.SetFiles([File("old")]));
        using var current = store.Open(Key());
        Assert.True(current.SetText("")); Assert.True(current.SetFiles([]));
        Assert.False(old.SetText("late old text")); Assert.False(old.SetFiles([File("old")]));
        old.Dispose();
        Assert.Equal("", current.Read()!.Text); Assert.Empty(current.Read()!.Files);
    }
    [Fact]
    public void Text_and_files_have_independent_checked_revisions_and_stale_file_edit_cannot_restore_removed_file()
    {
        using var store = new SessionComposerDraftStore(); using var editor = store.Open(Key());
        var baseline = editor.Read()!;
        Assert.True(editor.SetFiles([File("A")]));
        Assert.True(editor.SetText("new text"));
        Assert.True(editor.SetFiles([]));
        Assert.False(editor.SetFiles([File("A"), File("B")], baseline.FilesRevision));
        Assert.Equal("new text", editor.Read()!.Text); Assert.Empty(editor.Read()!.Files);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_send_crosses_editor_recreation_but_never_overwrites_a_newer_edit_including_empty(bool edit)
    {
        using var store = new SessionComposerDraftStore(); var old = store.Open(Key());
        Assert.True(old.SetText("draft")); Assert.True(old.SetFiles([File("A")]));
        using var send = old.CaptureSend("draft", [File("A")])!;
        Assert.True(send.TryClearText());
        old.Dispose(); using var next = store.Open(Key());
        if (edit) Assert.True(next.SetText(""));
        send.Complete(false);
        Assert.Equal(edit ? "" : "draft", next.Read()!.Text); Assert.Single(next.Read()!.Files);
    }
    [Fact]
    public void Successful_send_and_clear_invalidate_old_restore_without_replaying_or_resurrecting_files()
    {
        using var store = new SessionComposerDraftStore(); using var editor = store.Open(Key());
        Assert.True(editor.SetText("draft")); Assert.True(editor.SetFiles([File("A")]));
        using var oldSend = editor.CaptureSend("draft", [File("A")])!;
        Assert.True(oldSend.TryClearText());
        using var accepted = editor.CaptureSend("draft", [File("A")])!;
        accepted.Complete(true);
        oldSend.Complete(false); // the accepted send invalidates the older restore even without another edit
        Assert.Equal("", editor.Read()!.Text); Assert.Empty(editor.Read()!.Files);
        store.RemoveConversation("session");
        Assert.False(editor.SetText("after delete"));
        using var recreated = store.Open(Key());
        Assert.Equal("", recreated.Read()!.Text); Assert.Empty(recreated.Read()!.Files);
    }
    [Fact]
    public void Workspace_epoch_repository_conversation_and_profile_store_are_distinct()
    {
        using var store = new SessionComposerDraftStore(); using var editor = store.Open(Key()); Assert.True(editor.SetText("private"));
        foreach (var key in new[] { Key("different"), Key(root: "/other"), Key(scope: Guid.NewGuid()) })
        { using var other = store.Open(key); Assert.Equal("", other.Read()!.Text); }
        using var otherProfile = new SessionComposerDraftStore(); using var otherEditor = otherProfile.Open(Key()); Assert.Equal("", otherEditor.Read()!.Text);
    }
    [Fact]
    public void Capacity_and_age_release_only_registered_resources_once_and_hold_inflight_files_until_settled()
    {
        var clock = new Clock(); using var store = new SessionComposerDraftStore(1, TimeSpan.FromMinutes(1), clock);
        var count = 0; var file = File("A"); using var import = store.RegisterAttachment("session", file, () => count++);
        var editor = store.Open(Key()); Assert.True(editor.SetFiles([file])); import.Dispose();
        using var send = editor.CaptureSend("draft", [file])!; editor.Dispose();
        using (var other = store.Open(Key("second"))) Assert.Equal(1, store.Count);
        Assert.Equal(0, count); send.Complete(false); Assert.Equal(1, count);
        clock.Now += TimeSpan.FromMinutes(2); store.Sweep(); Assert.Equal(0, store.Count);
        store.Dispose(); send.Dispose(); import.Dispose(); Assert.Equal(1, count);
    }
    [Fact]
    public void Accepted_send_transfers_file_to_session_and_unregistered_user_files_are_never_released()
    {
        using var store = new SessionComposerDraftStore(); var count = 0; var file = File("A");
        using var import = store.RegisterAttachment("session", file, () => count++);
        using var editor = store.Open(Key()); Assert.True(editor.SetFiles([file, File("user-owned")])); import.Dispose();
        using var send = editor.CaptureSend("draft", [file])!; send.Complete(true);
        store.Clear(); Assert.Equal(0, count);
    }

    [Fact]
    public void Shutdown_adopts_outstanding_send_before_completion_so_late_rejection_cannot_release_after_dispose()
    {
        var store = new SessionComposerDraftStore(); var released = 0; var file = File("late");
        var import = store.RegisterAttachment("session", file, () => released++); var editor = store.Open(Key());
        Assert.True(editor.SetFiles([file])); import.Dispose(); var send = editor.CaptureSend("draft", [file])!; editor.Dispose();
        store.Dispose(); Assert.Equal(0, released); send.Complete(false); send.Dispose(); Assert.Equal(0, released);
    }
    [Fact]
    public void Every_owned_release_is_attempted_even_if_an_earlier_callback_throws()
    {
        var store = new SessionComposerDraftStore(); var releases = new List<string>();
        var a = File("A"); var b = File("B");
        var first = store.RegisterAttachment("session", a, () => { releases.Add("A"); throw new IOException("deliberate first release failure"); });
        var second = store.RegisterAttachment("session", b, () => releases.Add("B"));
        var editor = store.Open(Key()); Assert.True(editor.SetFiles([a, b])); first.Dispose(); second.Dispose(); editor.Dispose();
        Assert.ThrowsAny<Exception>(store.Dispose); Assert.Equal(new[] { "A", "B" }, releases);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("newer text")]
    [InlineData("draft")]
    public void Non_precleared_acceptance_retires_only_captured_text_even_after_editor_replacement(string? newer)
    {
        using var store = new SessionComposerDraftStore(); var editor = store.Open(Key()); Assert.True(editor.SetText("draft"));
        using var send = editor.CaptureSend("draft", [])!; editor.Dispose(); using var replacement = store.Open(Key());
        if (newer is not null) Assert.True(replacement.SetText(newer));
        send.Complete(true); Assert.Equal(newer ?? "", replacement.Read()!.Text);
    }
    [Fact]
    public void Rejection_without_actual_provisional_clear_never_restores_newer_empty()
    {
        using var store = new SessionComposerDraftStore(); using var editor = store.Open(Key()); Assert.True(editor.SetText("draft"));
        using var send = editor.CaptureSend("draft", [])!; Assert.True(editor.SetText(""));
        Assert.False(send.TryClearText()); send.Complete(false); Assert.Equal("", editor.Read()!.Text);
    }
    [Fact]
    public void Pending_receipt_retains_ownership_past_component_using_scope_until_exact_acceptance()
    {
        using var store = new SessionComposerDraftStore(); var released = 0; var file = File("pending");
        using var imported = store.RegisterAttachment("session", file, () => released++); var editor = store.Open(Key());
        Assert.True(editor.SetText("draft")); Assert.True(editor.SetFiles([file])); imported.Dispose();
        var send = editor.CaptureSend("draft", [file])!; send.KeepPending(); send.Dispose();
        Assert.True(editor.SetFiles([])); editor.Dispose(); Assert.Equal(0, released);
        using var next = store.Open(Key()); send.Complete(true); Assert.Equal("", next.Read()!.Text); Assert.Equal(0, released);
    }
}
