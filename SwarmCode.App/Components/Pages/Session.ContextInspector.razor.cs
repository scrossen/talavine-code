using Microsoft.AspNetCore.Components;
using SwarmCode.Hosting;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Runtime;
using SwarmCore.Chat.Components;
using SwarmCore.Coding.Prompting;

namespace SwarmCode.App.Components.Pages;

public partial class Session
{
    private TaskContextSource? _contextSource;

    private ContextInspectorSelection? NextMessageContext => App.ContextChoices.Read(SessionId);

    private EventCallback<string> ContextDraftSend
    {
        get
        {
            if (NextMessageContext is not { } choice) return default;
            var generation = _attachGeneration;
            var runner = _runner;
            return EventCallback.Factory.Create<string>(this, text => !_disposed && generation == _attachGeneration
                && ReferenceEquals(NextMessageContext, choice) && !_attachmentsBusy && !string.IsNullOrWhiteSpace(text)
                    ? SendWithChosenContextAsync(runner, text, choice) : Task.CompletedTask);
        }
    }

    private SwarmCore.Coding.Context.CodingContextTelemetryStore? ActiveContextTelemetryStore
        => App.Workspace?.Services.GetService(typeof(SwarmCore.Coding.Context.CodingContextTelemetryStore))
            as SwarmCore.Coding.Context.CodingContextTelemetryStore;

    private bool HasContextCheckout => DisplayedTaskSession is { } session && _runner?.HasUnfinishedGoal == false
        && !App.Paths.IsChatWorkspace(session.RepositoryRoot) && _workingRoot is not null;

    private TaskContextSource? ContextSourceFor(ConversationRunner runner)
    {
        if (_attaching || !HasContextCheckout) return null;
        return _contextSource is { } source && IsCurrentContextSource(source)
            ? source
            : _contextSource = new(runner, _attachGeneration, _workingRoot!);
    }

    private bool IsCurrentContextSource(TaskContextSource source) =>
        !_disposed && !_attaching && HasContextCheckout && source.Runner.ConversationId == SessionId
        && ReferenceEquals(source.Runner, _runner) && source.Generation == _attachGeneration && source.Root == _workingRoot;

    private bool CanChooseContext(string text)
    {
        if (!HasContextCheckout || _draftEditor is null || _runner is not { IsRunning: false } || DestinationDeliveryBlocked) return false;
        text = text.Trim();
        if (text.StartsWith('/')) return false;
        var name = LeadingDirective(text);
        return name is null || !Lanes.Any(lane => string.Equals(lane.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static string? LeadingDirective(string text)
    {
        if (text.Length <= 1 || !text.StartsWith('@')) return null;
        var split = text.IndexOfAny([' ', '\t', '\n', '\r']);
        return split < 0 ? text[1..] : split > 1 ? text[1..split] : null;
    }

    private void ChooseContext(TaskContextSource source, int generation, ContextInspectorSelection? shown, ContextInspectorSelection? selection)
    {
        if (_disposed || generation != _attachGeneration) return;
        if (selection is not null && (!IsCurrentContextSource(source) || !CanChooseContext(_draft)
            || !selection.Matches(source, _draft) || selection.Draft.TaskId != SessionId)) return;
        App.ContextChoices.Change(SessionId, _draftEditor?.Key, shown, selection);
    }

    private async Task SendWithChosenContextAsync(ConversationRunner? runner, string text, ContextInspectorSelection selection)
    {
        var taskId = selection.Draft.TaskId;
        if (App.ContextChoices.IsSubmitting(taskId)) return;
        if (runner is null || !CanDeliverTo(runner) || runner.IsRunning)
        {
            AddNote("warn", "Send this draft with its source choices directly when the task is idle.");
            return;
        }

        if (_contextSource is not { } source || !IsCurrentContextSource(source) || selection.RequiresReview || !CanChooseContext(text)
            || !selection.Matches(source, text) || !selection.Matches(source, _draft))
        {
            AddNote("warn", "Open Context and review the source choices before sending. Your draft was kept.");
            return;
        }
        if (LeadingDirective(text.Trim()) is { } name)
        {
            if (!IsLeadingFileMention(text, selection.Draft))
            {
                AddNote("warn", $"No lane named '{name}'. Use /lanes to list them.");
                return;
            }
            var mailbox = App.GoalMailbox;
            IReadOnlyList<GoalContact> contacts;
            try { contacts = await Task.Run(() => mailbox.ListAsync()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                if (IsCurrentContextSource(source)) AddNote("warn", "The prefix could not be checked. Your draft was kept.");
                return;
            }
            if (!CanDeliverTo(runner) || !IsCurrentContextSource(source) || !ReferenceEquals(mailbox, App.GoalMailbox)
                || !ReferenceEquals(NextMessageContext, selection) || !selection.Matches(source, _draft)) return;
            var route = GoalMessageRouting.Resolve(text.Trim(), contacts, Lanes.Select(lane => lane.Name), _attachments.Count > 0);
            if (!route.MayBeFileReference)
            {
                AddNote("warn", "This prefix selects a goal or provider. Clear the source choices or edit the message to send it.");
                return;
            }
        }

        var attachments = _attachments.ToArray();
        using var send = _draftEditor?.CaptureSend(_draft, attachments);
        if (send is null)
        {
            AddNote("warn", "The draft changed. Reopen the task before sending.");
            return;
        }
        var prefs = App.Preferences.Current;
        var generation = _composerGeneration;
        if (!App.ContextChoices.TryBeginSubmission(taskId, selection)) { send.Complete(false); return; }
        var accepted = false;
        try
        {
            accepted = await runner.TrySendWithContextAsync(selection.Draft, selection.ExcludedKeys, text,
                string.IsNullOrEmpty(_lane) ? null : _lane, prefs.Mode, prefs.HandOffOnRefusal, _model, attachments);
        }
        finally { App.ContextChoices.FinishSubmission(taskId, selection, accepted); }

        send.Complete(accepted);
        if (_disposed || generation != _composerGeneration) return;
        ReadComposerDraft();
        if (!accepted)
        {
            AddNote("warn", "Open Context and review the source choices before sending. Your draft was kept.");
            return;
        }
        _notes.Clear();
        _forceScroll = true;
    }

    private static bool IsLeadingFileMention(string text, ContextDraftView draft)
    {
        if (FileMentions.LeadingReference(text.Trim()) is not { Length: > 0 } token) return false;
        var path = token.Replace('\\', '/');
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        return draft.Sources.Any(source => source.Key is not null && (source.Kind is "File" or "Folder")
            && string.Equals(source.Label, path, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> IsLeadingFileMentionAsync(ConversationRunner runner, string text)
    {
        try
        {
            var view = await Task.Run(() => runner.ReadContextDraftAsync(text));
            return IsLeadingFileMention(text, view);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private sealed record TaskContextSource(ConversationRunner Runner, int Generation, string Root) : IContextInspectorSource
    {
        public Task<ContextDraftView> ReadDraftAsync(string text, CancellationToken ct) => Runner.ReadContextDraftAsync(text, ct);
    }
}
