using SwarmCore.Agent.Runtime;
using Microsoft.Extensions.Logging;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    private AgentRouteSwitch? _activeRouteSwitch;
    private IReadOnlyList<RouteSwitchReceipt> _savedRouteSwitches = [];
    private string? _savedRouteSwitchTurnId;
    public string? LastRouteSwitchTurnId { get { lock (_gate) return _activeRouteSwitch?.TurnId ?? _savedRouteSwitchTurnId; } }
    public string? ActiveRouteSwitchTurnId { get { lock (_gate) return _editorEditRunId is null && _running && _turnCts?.IsCancellationRequested == false ? _activeRouteSwitch?.TurnId : null; } }
    public IReadOnlyList<RouteSwitchReceipt> RouteSwitches
    {
        get { lock (_gate) return _activeRouteSwitch is null ? _savedRouteSwitches : _savedRouteSwitches.Concat(_activeRouteSwitch.Snapshot()).TakeLast(64).ToArray(); }
    }

    public Task<RouteSwitchReceipt> RequestRouteSwitchAsync(string expectedTurnId, string requestId, string laneName,
        string provider, string model, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedTurnId);
        ArgumentException.ThrowIfNullOrWhiteSpace(laneName);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var request = new RouteSwitchReceipt(expectedTurnId, requestId, laneName.Trim(), provider.Trim(), model.Trim(), RouteSwitchStatus.Queued);
        AgentRouteSwitch? control;
        lock (_gate) control = _editorEditRunId is null && _running && _turnCts?.IsCancellationRequested == false ? _activeRouteSwitch : null;
        return control is not null && control.TurnId == expectedTurnId ? control.QueueAsync(request, ct)
            : Task.FromResult(request with { Status = RouteSwitchStatus.Held, Reason = "That run has ended." });
    }

    private async Task SaveRouteSwitchAsync()
    {
        if (_jobs is null) throw new InvalidOperationException("This host cannot save active switch receipts.");
        await PersistAsync().ConfigureAwait(false);
    }

    private void NotifyRouteSwitch()
    {
        foreach (var listener in Changed?.GetInvocationList() ?? [])
        {
            try { ((Action)listener)(); }
            catch (Exception ex) { _logger.LogDebug(ex, "A route-switch observer failed after the change was saved."); }
        }
    }
}
