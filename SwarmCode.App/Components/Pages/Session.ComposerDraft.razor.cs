using SwarmCore.Coding.Files;

namespace SwarmCode.App.Components.Pages;

public partial class Session
{
    private SessionComposerDraftStore.Editor? _draftEditor;

    private void BindComposerDraft()
    {
        if (_session is null || App.Workspace is not { } workspace) return;
        _draftEditor?.Dispose();
        _draftEditor = App.ComposerDrafts.Store.Open(new(_session.RepositoryRoot, workspace.RuntimeReloadScope, _session.Id));
        ReadComposerDraft();
    }
    private void ReadComposerDraft()
    {
        if (_disposed || _draftEditor?.Read() is not { } snapshot) return;
        _draft = snapshot.Text;
        _attachments = snapshot.Files;
    }
    private void OnComposerDraftChanged(ComposerDraftKey key)
    {
        if (_disposed || _draftEditor?.Key != key) return;
        _ = InvokeAsync(() =>
        {
            if (_disposed || _draftEditor?.Key != key) return;
            ReadComposerDraft();
            StateHasChanged();
        });
    }
    private void SetComposerText(string value, bool userEdit = true)
    {
        if (_disposed) return;
        if (_draftEditor is not null)
        {
            if (!_draftEditor.SetText(value)) { ReadComposerDraft(); return; }
        }
        _draft = value;
        if (userEdit) ++_draftRevision;
    }
    private void SetComposerFiles(IReadOnlyList<CodingAttachment> files)
    {
        if (_disposed) return;
        if (_draftEditor is not null && !_draftEditor.SetFiles(files)) { ReadComposerDraft(); return; }
        _attachments = files;
    }
    private long ComposerFilesRevision => _draftEditor?.Read()?.FilesRevision ?? 0;
    private Func<long, IReadOnlyList<CodingAttachment>, Task<bool>> ComposerFileEdit
    {
        get
        {
            var capturedEditor = _draftEditor;
            return (revision, files) => ApplyCapturedAttachmentEdit(capturedEditor, revision, files);
        }
    }
    private Task<bool> ApplyCapturedAttachmentEdit(SessionComposerDraftStore.Editor? capturedEditor, long expectedRevision, IReadOnlyList<CodingAttachment> files)
    {
        if (_disposed || capturedEditor is null || !ReferenceEquals(capturedEditor, _draftEditor)
            || !capturedEditor.SetFiles(files, expectedRevision))
        { ReadComposerDraft(); return Task.FromResult(false); }
        var added = files.Count > _attachments.Count;
        _attachments = files;
        if (added) _focusComposerPending = true;
        return Task.FromResult(true);
    }
    private Task OnAttachmentsChanged(IReadOnlyList<CodingAttachment> files)
    {
        var added = files.Count > _attachments.Count;
        SetComposerFiles(files);
        if (added) _focusComposerPending = true;
        return Task.CompletedTask;
    }
}
