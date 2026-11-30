using SwarmCode.App.Components.Chat;
using SwarmCore.Agent.Communication;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Files;

namespace SwarmCode.App.Components.Pages;

public partial class Session
{
    private GoalInboxDraft GoalDraft => GoalInboxDraft.For(App.GoalMailbox, "session:" + SessionId);
    private bool UsesGoalInbox => _runner?.HasUnfinishedGoal == true && _sendMode != "steer";
    private bool WaitingForGoalInput => _runner is { IsRunning: false, PlanMode: false, Goal.Status: ContinualObjectiveStatus.WaitingForInput };
    private GoalMessageKind _goalMessageKind;
    private bool _goalMessagePreparing;

    // Runs before @lane parsing or any session model-selection write. Mailbox submission never
    // cancels a running worker or resumes a manually paused goal, EXCEPT when the goal is
    // explicitly WaitingForInput ("Needs your input")—replying to that prompt provides the
    // requested input and resumes work immediately.
    private async Task<bool> TrySendGoalMessageAsync(string text, IReadOnlyList<CodingAttachment> attachments,
        SessionComposerDraftStore.Send? draftSend, Func<Task<bool>> isLeadingFile)
    {
        if (!text.StartsWith('@') && !UsesGoalInbox)
        {
            if (_runner?.HasUnfinishedGoal == true && !_runner.IsRunning && _sendMode == "steer")
            {
                draftSend?.Complete(false);
                AddNote("warn", "This goal is paused. Send to its inbox, or explicitly resume it before interrupting active work. Your draft was kept.");
                return true;
            }
            return false;
        }
        if (_goalMessagePreparing || GoalDraft.IsSending) { draftSend?.Complete(false); return true; }
        var generation = _composerGeneration;
        _goalMessagePreparing = true;
        var scope = new GoalInboxSendScope(SessionId, App.GoalMailbox, GoalDraft,
            UsesGoalInbox ? _runner?.Goal?.Id : null, UsesGoalInbox, _draft, _goalMessageKind,
            attachments.ToArray(), Lanes.Select(lane => lane.Name).ToArray(), draftSend);
        try
        {
            var result = await scope.SendAsync(text, isLeadingFile);
            if (!result.Handled) return false;
            // Saved=null may be Pending/unconfirmed. Its GoalInboxDraft owns the exact
            // command receipt until retry reconciles it; never convert that to rejection.
            if (result.Saved is null && !scope.Draft.OwnsComposerSend(draftSend)) draftSend?.Complete(false);
            if (_disposed || generation != _composerGeneration || !scope.IsCurrent(SessionId, App.GoalMailbox)) return true;
            if (result.Saved is not { } saved) AddNote("warn", result.Warning ?? "The message was not saved. Your draft was kept.");
            else
            {
                ReadComposerDraft();
                RecordSavedGoalMessageAndResumeIfWaiting(saved);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            if (scope.Draft.Pending is null) draftSend?.Complete(false);
            if (_disposed || generation != _composerGeneration || !scope.IsCurrent(SessionId, App.GoalMailbox)) return true;
            AddNote("warn", "The files could not be saved to this goal's inbox. Reattach regular files from this Code profile, or check Settings → Attachments. Your text and files were kept.");
            return true;
        }
        catch (Exception)
        {
            if (_disposed || generation != _composerGeneration || !scope.IsCurrent(SessionId, App.GoalMailbox)) return true;
            AddNote("warn", "The agent inbox is unavailable. Your draft was kept and no ordinary turn was started. Try again or open Agent inbox.");
            return true;
        }
        finally { _goalMessagePreparing = false; }
    }

    private async Task RetryGoalMessageAsync()
    {
        if (DestinationDeliveryBlocked) return;
        var conversation = SessionId;
        var mailbox = App.GoalMailbox;
        var draft = GoalInboxDraft.For(mailbox, "session:" + conversation);
        var generation = _composerGeneration;
        var saved = await draft.RetryAsync(mailbox);
        if (_disposed || generation != _composerGeneration || SessionId != conversation || !ReferenceEquals(mailbox, App.GoalMailbox)) return;
        if (saved is null) AddNote("warn", draft.Error ?? "The message was not confirmed. Your draft was kept.");
        else
        {
            ReadComposerDraft();
            RecordSavedGoalMessageAndResumeIfWaiting(saved);
        }
    }

    private void RecordSavedGoalMessageAndResumeIfWaiting(GoalInboxMessage saved)
    {
        _forceScroll = true;
        var preview = FormatGoalMessagePreview(saved.Text);
        if (WaitingForGoalInput && _runner is { Goal: { } waitingGoal } runner
            && waitingGoal.Id == saved.GoalId && !DestinationDeliveryBlocked)
        {
            var prefs = App.Preferences.Current;
            var lane = string.IsNullOrEmpty(_lane) ? null : _lane;
            var model = _model.Length > 0 ? _model : null;
            if (runner.ResumeGoal(lane, prefs.Mode, prefs.HandOffOnRefusal, model))
            {
                AddNote("info", $"Reply sent — resuming this goal now: \"{preview}\"",
                    "Your reply was saved to the agent inbox and the worker is continuing now.");
            }
            else
            {
                AddNote("warn", $"Reply saved, but this goal could not resume automatically: \"{preview}\"",
                    runner.GoalStatusText);
            }
            return;
        }

        if (_runner?.Goal is { } pausedGoal && pausedGoal.Id == saved.GoalId
            && pausedGoal.Status == ContinualObjectiveStatus.Paused)
        {
            AddNote("info", $"Message saved (goal is paused — click Resume when ready): \"{preview}\"",
                "Open Agent inbox for replies and current status.");
            return;
        }

        AddNote("info", $"Message saved in the agent inbox · {saved.State}: \"{preview}\"",
            "Open Agent inbox for replies and current status.");
    }

    private static string FormatGoalMessagePreview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(attachment)";
        var collapsed = string.Join(' ', text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= 140 ? collapsed : collapsed[..137] + "…";
    }
}
