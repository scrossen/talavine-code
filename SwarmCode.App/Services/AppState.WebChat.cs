using SwarmCore.Chat.Components;
using SwarmCore.Coding.Files;

namespace SwarmCode.App.Services;

public sealed partial class AppState
{
    internal ContextInspectorChoices<ComposerDraftKey> ContextChoices { get; private set; } = null!;
    internal ReviewReviewerDrafts Reviewers { get; } = new();

    partial void InitializeWebChatDrafts() => ContextChoices = new(ComposerDrafts.Store.Contains);

    partial void ClearWebChatDrafts(string? sessionId)
    {
        if (sessionId is null) Reviewers.Clear();
        else Reviewers.Remove(sessionId);
    }
}
