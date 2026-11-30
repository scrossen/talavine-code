using Microsoft.Extensions.DependencyInjection;
using SwarmCode.App.Components.Chat;
using SwarmCode.App.Services;
using SwarmCode.Hosting;
using SwarmCode.Hosting.Projects;
using SwarmCore.Coding.Ide;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Projects;

namespace SwarmCode.App.Components.Pages;

public partial class Session
{
    private ITaskPreviewService? TaskPreviewService => PreviewServices.GetService<ITaskPreviewService>();
    private ITaskPreviewControl? TaskPreviewControl => PreviewServices.GetService<ITaskPreviewControl>();

    private bool CanUsePreview(TaskPreviewPanel.Scope scope, ConversationRunner? runner) =>
        !_disposed && scope.Generation == _attachGeneration && scope.TaskId == SessionId && ReferenceEquals(runner, _runner)
        && DisplayedTaskSession?.Id == scope.TaskId && _workingRoot == scope.WorkingRoot
        && App.Workspace is { } workspace && _draftEditor?.Key.WorkspaceScope == workspace.RuntimeReloadScope;

    private CodingPermissionDecision ReadPreviewPermission() => MyAppsService.RunPermission(App);

    private async Task PreparePreviewSetupAsync(TaskPreviewPanel.Scope scope, ConversationRunner? runner)
    {
        if (!CanUsePreview(scope, runner) || _draftEditor is not { } editor || editor.Read() is not { } draft)
            throw new InvalidOperationException("The draft changed. Reopen this task before preparing preview setup.");
        var request = CodingAppPrompts.SetupRun + "\nSet up the loopback web launch for this task's app preview.";
        if (!draft.Text.Contains(request, StringComparison.Ordinal))
        {
            if (!editor.SetText(IdeReferenceFormatter.AppendToDraft(draft.Text, request)))
                throw new InvalidOperationException("The draft changed. Reopen this task before preparing preview setup.");
            ++_draftRevision;
            ReadComposerDraft();
        }
        await FocusComposerAsync();
    }

    private async Task AddPreviewAttachmentAsync(TaskPreviewPanel.Scope scope, ConversationRunner? runner, ITaskPreviewService preview,
        TaskPreviewFrame frame, bool element, CancellationToken ct)
    {
        if (_draftEditor is not { } editor || App.Workspace is not { } workspace)
            throw new InvalidOperationException("Open the originating task before attaching this preview.");
        await TaskPreviewDraft.AddAsync(preview, App.ComposerDrafts, editor, workspace.CodingOptions.AttachmentLimits, frame, element,
            () => CanUsePreview(scope, runner) && ReferenceEquals(editor, _draftEditor), ct);
        if (CanUsePreview(scope, runner)) { ReadComposerDraft(); StateHasChanged(); }
    }

    private async Task AddPreviewDiagnosticAsync(TaskPreviewPanel.Scope scope, ConversationRunner? runner, ITaskPreviewService preview,
        TaskPreviewRun run, long sequence, Func<bool> currentDiagnostic, CancellationToken ct)
    {
        if (_draftEditor is not { } editor)
            throw new InvalidOperationException("Open the originating task before adding this diagnostic.");
        await TaskPreviewDraft.AddDiagnosticAsync(preview, editor, run, sequence,
            () => currentDiagnostic() && CanUsePreview(scope, runner) && ReferenceEquals(editor, _draftEditor), ct);
        if (CanUsePreview(scope, runner))
        {
            ++_draftRevision;
            ReadComposerDraft();
            StateHasChanged();
        }
    }
}
