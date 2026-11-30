using Microsoft.Extensions.Logging;

namespace SwarmCore.Coding.Agents;

public sealed partial class AgentTeam
{
    private Task? _maintenance;
    private readonly SemaphoreSlim _handoffGate = new(1, 1);
    public event Func<AgentRecord, Task>? HandoffBlocked;

    /// <summary>Stops new dispatch and drains an already admitted handoff before the host's services disappear.</summary>
    public async Task DetachHostAsync(IAgentTeamHost host, bool interruptRunning = false, CancellationToken ct = default)
    {
        DetachHost(host, interruptRunning);
        await _handoffGate.WaitAsync(ct).ConfigureAwait(false);
        _handoffGate.Release();
    }

    private AgentRecord ProjectStatus(AgentRecord record) => record with
    {
        RuntimeStatus = AgentRuntimeStatus.From(record.RuntimeObservation, Now,
            TimeSpan.FromSeconds(Math.Max(1, Options.ObservationMaxAgeSeconds))),
    };

    public void ReportRuntime(string conversationId, AgentRuntimeObservation evidence)
    {
        lock (_gate)
        {
            if (!_records.TryGetValue(conversationId, out var record) || record.Owner != _instance
                || evidence.ObservedUtc > Now || evidence.NeedsInputCount < 0
                || record.RuntimeObservation is { } previous && (evidence.Sequence <= previous.Sequence || evidence.ObservedUtc < previous.ObservedUtc)) return;
            _records[conversationId] = record with { RuntimeObservation = evidence };
        }
        Notify();
    }

    /// <summary>Refreshes real evidence and retries only confirmed rejected report notifications. Never reruns child work.</summary>
    public async Task RecoverAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        IAgentTeamHost? host;
        List<AgentRecord> owned;
        lock (_gate)
        {
            host = _host;
            owned = _records.Values.Where(r => r.Owner == _instance).ToList();
        }
        if (host is null) return;
        foreach (var record in owned)
        {
            ct.ThrowIfCancellationRequested();
            var evidence = host.ObserveRuntime(record.Id);
            lock (_gate) { if (!ReferenceEquals(_host, host)) return; }
            if (evidence is not null) ReportRuntime(record.Id, evidence);
        }
        foreach (var parent in owned.Where(r => r.IsTerminal && !r.ResultDelivered && !r.Independent)
                     .Select(r => r.ParentId).Distinct())
            await TryHandBackAsync(parent, ct).ConfigureAwait(false);
    }

    private async Task MaintainAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, Options.RecoveryIntervalSeconds)), _time, _lifetime.Token).ConfigureAwait(false);
                try { await RecoverAsync(_lifetime.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { _logger.LogWarning("Agent recovery failed ({Error}).", ex.GetType().Name); }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    // Critical delivery barriers must observe failure; the ordinary best-effort save queue is not proof of persistence.
    private Task<bool> SaveReceiptUnlocked(AgentRecord record)
    {
        var saved = _saves.ContinueWith(async _ =>
        {
            try { await _store.SaveAsync(record, CancellationToken.None).ConfigureAwait(false); return true; }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not save agent handoff {Agent} ({Error}).", record.Id, ex.GetType().Name);
                return false;
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        _saves = saved;
        return saved;
    }

    private async Task TryHandBackAsync(string conversationId, CancellationToken ct)
    {
        // A nested completion can reenter while a delivery is awaiting the host. The next recovery tick picks it up.
        if (!await _handoffGate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            IAgentTeamHost? host;
            lock (_gate) host = _host;
            if (host is null || host.IsBusy(conversationId) || host.ReportReadiness(conversationId) != AgentReportReadiness.Ready) return;
            List<AgentRecord> ready;
            List<Task<bool>> barriers = [];
            lock (_gate)
            {
                if (!ReferenceEquals(host, _host)) return;
                if (_records.TryGetValue(conversationId, out var self)
                    && self.State is AgentState.Cancelled or AgentState.Queued or AgentState.Failed or AgentState.Interrupted) return;
                var children = _records.Values.Where(r => r.ParentId == conversationId && r.Owner == _instance && !r.Independent).ToList();
                if (children.Any(c => IsActiveUnlocked(c.Id, 0))) return;
                ready = children.Where(c => c.IsTerminal && !c.ResultDelivered && c.State != AgentState.Cancelled
                    && (c.Handoff is null || c.Handoff.State == AgentHandoffState.Pending
                        && (c.Handoff.NextAttemptUtc is null || c.Handoff.NextAttemptUtc <= Now))).OrderBy(c => c.CreatedUtc).ToList();
                if (ready.Count == 0) return;
                for (var i = 0; i < ready.Count; i++)
                {
                    var child = ready[i];
                    var receipt = child.Handoff ?? new AgentHandoff(Guid.NewGuid().ToString("N"));
                    var dispatch = child with { Handoff = receipt with { State = AgentHandoffState.Dispatching,
                        Attempts = receipt.Attempts + 1, LastAttemptUtc = Now, NextAttemptUtc = null, Reason = null } };
                    ready[i] = dispatch;
                    _records[child.Id] = dispatch;
                    barriers.Add(SaveReceiptUnlocked(dispatch));
                }
            }
            var saved = await Task.WhenAll(barriers).ConfigureAwait(false);
            // No physical dispatch without a durable pre-dispatch marker for every included result.
            bool eligible;
            lock (_gate) eligible = ReferenceEquals(host, _host) && ready.All(r => _records.TryGetValue(r.Id, out var current)
                && current.Handoff?.Id == r.Handoff!.Id && !current.ResultDelivered && current.IsTerminal);
            if (saved.Any(ok => !ok) || !eligible || ct.IsCancellationRequested)
            {
                CompleteHandoff(ready, saved.Any(ok => !ok) ? AgentHandoffState.NeedsAttention : AgentHandoffState.Pending,
                    saved.Any(ok => !ok) ? "Could not save the delivery receipt. The report was not sent." : "Delivery deferred before dispatch.", countAttempt: false);
                return;
            }
            bool accepted;
            try
            {
                // Host must recheck Pause/Stop under its own dispatch gate. False means definitely not dispatched.
                accepted = await host.DeliverAsync(conversationId, AgentTeamPrompts.HandBack(ready), ct)
                    .WaitAsync(TimeSpan.FromSeconds(Math.Max(1, Options.HandoffDeliveryTimeoutSeconds)), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                CompleteHandoff(ready, AgentHandoffState.Uncertain, "Delivery ended without confirmation; inspect before repeating.");
                _logger.LogWarning("Agent report delivery unconfirmed for {Conversation} ({Error}).", conversationId, ex.GetType().Name);
                return;
            }
            CompleteHandoff(ready, accepted ? AgentHandoffState.Accepted : AgentHandoffState.Pending,
                accepted ? null : "The parent did not accept the report.");
        }
        finally { _handoffGate.Release(); }
    }

    private void CompleteHandoff(List<AgentRecord> batch, AgentHandoffState state, string? reason, bool countAttempt = true)
    {
        var blocked = new List<AgentRecord>();
        lock (_gate)
            foreach (var sent in batch)
            {
                // A follow-up, explicit collection, cancellation or deletion supersedes this old result.
                if (!_records.TryGetValue(sent.Id, out var current) || current.Handoff?.Id != sent.Handoff!.Id
                    || current.Handoff.State != AgentHandoffState.Dispatching || current.ResultDelivered) continue;
                var attempts = Math.Max(0, current.Handoff.Attempts - (countAttempt ? 0 : 1));
                var nextState = state == AgentHandoffState.Pending && attempts >= Math.Max(1, Options.HandoffMaxAttempts)
                    ? AgentHandoffState.NeedsAttention : state;
                var updated = current with { ResultDelivered = state == AgentHandoffState.Accepted,
                    Handoff = current.Handoff with { State = nextState, Attempts = attempts, Reason = reason,
                        NextAttemptUtc = nextState == AgentHandoffState.Pending ? Now.AddSeconds(Math.Max(1, Options.HandoffRetrySeconds)) : null } };
                _records[current.Id] = updated;
                SaveUnlocked(updated);
                if (nextState is AgentHandoffState.NeedsAttention or AgentHandoffState.Uncertain) blocked.Add(updated);
            }
        Notify();
        if (blocked.Count > 0 && HandoffBlocked is { } handlers) _ = RaiseSettledAsync(handlers, blocked);
    }
}
