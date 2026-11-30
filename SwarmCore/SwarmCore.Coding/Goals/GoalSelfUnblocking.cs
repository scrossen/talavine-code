namespace SwarmCore.Coding.Goals;

/// <summary>What a goal worker does when a step is blocked, instead of holding it for the owner.</summary>
public static class GoalSelfUnblocking
{
    public const string WorkerGuidance = "When a step is blocked, get past it with a supported route before you hold it; a refusal by Talavine Code, a host tool or an "
        + "app's own checks (anything other than ApprovalPending) is final for this turn: never reach the same effect through another tool, account or "
        + "transport, and never resend to find out. A send or delete through a connected app that answers ApprovalPending: record the result as Pending "
        + "with that answer's operationId as externalId, list it under held naming the approval, and retry apps_call_tool with the same operation_id on a "
        + "later turn (pending answers ApprovalPending again; once approved the retry performs the action exactly once; declined is final); the person "
        + "approves it in that app, never ask them to paste anything. Dedupe before any send: your own results ledger (goal_results.list) is the authority "
        + "for what you already sent; when a mail app is connected, messages.search with 'in sent' or 'in drafts' plus sync.status with that account's "
        + "mailAccountId and its Sent folder confirms the server copy, and a stale watermark is a reason to wait, not to send twice. Fixtures, probes and "
        + "scratch: claim a new folder with fs_claim_owned (root TestResults or .build plus a short name; use the path it returns) before filling it, and remove it with fs_remove_owned; never route a recursive delete through shell_exec or another shell when your own command tool refused it (that refusal is not a hold, and the sanctioned route leaves a receipt); content moved or extracted into a claim with old timestamps is refused as not yours, so extract with fresh timestamps (tar -m, unzip -DD) or remove the fresh entries one by one. "
        + "(a CLI shell refuses rm -rf; that refusal is not a hold); a Refused=true answer from fs_remove_owned or fs_claim_owned was decided before anything was deleted, recorded or created, and one from shell_exec (an invalid mode, argument, timeout, working directory, missing secret or reserved environment override such as PATH) before anything was launched; neither is a hold: read its Error, choose another route or leave the item, and retry only after its cause changes (a lease released, another process gone). A transient external limit (login temporarily limited, a widget that failed to load, "
        + "a rate limit): record a next action with the time to try again and continue other work; it becomes a held item only if it persists past that "
        + "time. A missing credential or sign-in: name the secret or account in your inbox reply so the owner can save it to the secret store; never ask "
        + "for a value in chat. A required owner decision (terms, OAuth grant, legal, spend): ask once in your inbox reply with the exact decision and "
        + "keep it under held until answered; everything else continues.";
}
