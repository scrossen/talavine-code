using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using SwarmCore.Agent.Communication;
using SwarmCore.Coding.Files;

namespace SwarmCode.App.Components.Chat;

/// <summary>UI-only retry state, scoped to the actual profile mailbox and logical composer.</summary>
public sealed class GoalInboxDraft
{
    private static readonly ConditionalWeakTable<IGoalMailbox, ConcurrentDictionary<string, GoalInboxDraft>> Drafts = new();
    public static GoalInboxDraft For(IGoalMailbox mailbox, string scope)
        => Drafts.GetOrCreateValue(mailbox).GetOrAdd(scope, _ => new());

    public string Text { get; set; } = "";
    public string SourceText { get; set; } = "";
    public GoalMessageKind Kind { get; set; }
    public IReadOnlyList<GoalMessageAttachment> Attachments { get; set; } = [];
    public IReadOnlyList<string> SourceAttachmentIds { get; set; } = [];
    public IReadOnlyList<string> PendingSourceAttachmentIds { get; private set; } = [];
    public bool IsSending { get; private set; }
    public string? Error { get; private set; }
    public GoalInboxMessage? Saved { get; private set; }
    public GoalMessageCommand? Pending { get; private set; }
    public Guid? PendingGoalId { get; private set; }
    public string? PendingSourceText { get; private set; }
    private string _capturedDraft = "";
    private bool _earlierOutcomeUnconfirmed;
    private SessionComposerDraftStore.Send? _composerSend;
    internal bool OwnsComposerSend(SessionComposerDraftStore.Send? send) => send is not null && ReferenceEquals(send, _composerSend);

    public Task<GoalInboxMessage?> SubmitAsync(IGoalMailbox mailbox, Guid goalId, SessionComposerDraftStore.Send? composerSend = null)
    {
        if (IsSending) return Task.FromResult<GoalInboxMessage?>(null);
        var body = string.IsNullOrWhiteSpace(Text) && Attachments.Count > 0 ? GoalMessaging.AttachmentOnlyText : Text.Trim();
        if (string.IsNullOrWhiteSpace(body) || body.Length > GoalMessaging.MaximumMessageCharacters)
        {
            Error = $"Enter a message of 1–{GoalMessaging.MaximumMessageCharacters} characters. Your draft was kept.";
            return Task.FromResult<GoalInboxMessage?>(null);
        }
        if (Pending is not null && (PendingGoalId != goalId || Pending.Text != body || Pending.Kind != Kind
            || !(Pending.Attachments ?? []).SequenceEqual(Attachments)
            || !PendingSourceAttachmentIds.SequenceEqual(SourceAttachmentIds)))
        {
            Error = "Retry the pending message first. Your newer draft is kept separately.";
            return Task.FromResult<GoalInboxMessage?>(null);
        }
        if (Pending is null)
        {
            _earlierOutcomeUnconfirmed = false;
            var id = Guid.NewGuid().ToString("N");
            Pending = new(id, body, Kind, new("code-ui", id, "local-user"))
                { Attachments = Attachments.Count == 0 ? null : Attachments.ToArray() };
            PendingSourceAttachmentIds = SourceAttachmentIds.ToArray();
            PendingGoalId = goalId;
            PendingSourceText = SourceText;
            _capturedDraft = Text;
            _composerSend = composerSend;
            _composerSend?.KeepPending();
        }
        if (!ReferenceEquals(composerSend, _composerSend)) composerSend?.Complete(false);
        return RetryAsync(mailbox);
    }

    public async Task<GoalInboxMessage?> RetryAsync(IGoalMailbox mailbox)
    {
        if (IsSending || Pending is not { } command || PendingGoalId is not { } target) return null;
        IsSending = true; Error = null;
        try
        {
            var saved = await Task.Run(() => mailbox.SendAsync(target, command));
            Saved = saved;
            _composerSend?.Complete(true); // retirement belongs to this captured command, not its current page
            _composerSend = null;
            if (Text == _capturedDraft && Kind == command.Kind && Attachments.SequenceEqual(command.Attachments ?? [])
                && SourceAttachmentIds.SequenceEqual(PendingSourceAttachmentIds)) Text = "";
            if (Attachments.SequenceEqual(command.Attachments ?? [])) Attachments = [];
            if (SourceAttachmentIds.SequenceEqual(PendingSourceAttachmentIds)) SourceAttachmentIds = [];
            Pending = null; PendingGoalId = null; PendingSourceText = null; PendingSourceAttachmentIds = [];
            return saved;
        }
        catch (GoalMessageRejectedException)
        {
            if (_earlierOutcomeUnconfirmed)
            {
                Error = "This attempt was rejected, but an earlier delivery is still unconfirmed. The exact pending message is kept; retry it to reconcile its saved receipt before sending changes.";
                return null;
            }
            _composerSend?.Complete(false);
            _composerSend = null;
            Error = "The message was not admitted. Use fewer regular, unchanged files, check Settings → Attachments, then send again. Your text and files were kept.";
            Pending = null; PendingGoalId = null; PendingSourceText = null; PendingSourceAttachmentIds = [];
            return null;
        }
        catch (Exception)
        {
            _earlierOutcomeUnconfirmed = true;
            Error = "Delivery was not confirmed. Retry this same message safely; your draft and message identity are kept.";
            return null;
        }
        finally { IsSending = false; }
    }
}

