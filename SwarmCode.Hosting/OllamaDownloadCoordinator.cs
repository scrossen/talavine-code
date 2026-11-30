using System.Diagnostics;
using Microsoft.Extensions.Logging;
using SwarmCore.LlmRouting.LocalRuntime;

namespace SwarmCode.Hosting;

public enum OllamaDownloadPhase { Preparing, Downloading, Cancelling, Downloaded, Cancelled, Failed }

public sealed record OllamaDownloadSnapshot(Guid Id, string Endpoint, string Model, OllamaDownloadPhase Phase,
    string Message, OllamaPullProgress? Progress = null, ManagedOllamaArtifact? Artifact = null)
{
    public bool IsRunning => Phase is OllamaDownloadPhase.Preparing or OllamaDownloadPhase.Downloading or OllamaDownloadPhase.Cancelling;
}

/// <summary>Owns one app-requested pull and its last result across page or workspace changes.</summary>
public sealed class OllamaDownloadCoordinator(ModelSourcesStore store, OllamaSetupClient client,
    ILogger<OllamaDownloadCoordinator> logger) : IAsyncDisposable
{
    private readonly object _gate = new();
    private Operation? _active;
    private OllamaDownloadSnapshot? _current;
    private Task _worker = Task.CompletedTask;
    private bool _closing;

    public OllamaDownloadSnapshot? Current { get { lock (_gate) return _current; } }
    public event Action? Changed;
    public event Action? AdmissionChanged;

    public bool TryStart(ModelSourcesDocument baseline, string endpoint, string model)
    {
        endpoint = OllamaSetupClient.ValidateEndpoint(endpoint);
        model = OllamaSetupClient.NormalizeModel(model);
        lock (_gate)
        {
            if (_closing || _active is not null) return false;
            var initial = new OllamaDownloadSnapshot(Guid.NewGuid(), endpoint, model, OllamaDownloadPhase.Preparing,
                "Checking installed models and recording the download hold…");
            var operation = new Operation(initial);
            _current = initial;
            _active = operation;
            _worker = Task.Run(() => RunAsync(operation, baseline));
        }
        Notify();
        return true;
    }

    public void Cancel(Guid id)
    {
        lock (_gate)
        {
            if (_active is not { Finishing: false } operation || operation.Initial.Id != id || operation.Token.IsCancellationRequested) return;
            RequestCancellation(operation);
        }
        Notify();
    }

    private void RequestCancellation(Operation operation)
    {
        _current = _current! with { Phase = OllamaDownloadPhase.Cancelling, Message = "Stopping the download connection…" };
        operation.Cancellation = operation.Lifetime.CancelAsync();
    }

    private async Task RunAsync(Operation operation, ModelSourcesDocument baseline)
    {
        var initial = operation.Initial;
        var token = operation.Token;
        var current = initial;
        OllamaDownloadSnapshot result;
        try
        {
            using var pull = await store.BeginPullAsync(baseline, initial.Endpoint, initial.Model, client, token).ConfigureAwait(false);
            Notify(AdmissionChanged);
            current = initial with { Endpoint = pull.Artifact.Endpoint, Model = pull.Artifact.Model, Artifact = pull.Artifact,
                Phase = OllamaDownloadPhase.Downloading, Message = "Downloading from Ollama…" };
            PublishProgress(operation, current);
            long? lastUpdate = null;
            await foreach (var progress in client.PullAsync(current.Endpoint, current.Model, token).ConfigureAwait(false))
            {
                if (lastUpdate is { } last && Stopwatch.GetElapsedTime(last) < TimeSpan.FromMilliseconds(250)) continue;
                lastUpdate = Stopwatch.GetTimestamp();
                // These byte counts describe Ollama's current layer. Its status text comes from the endpoint.
                PublishProgress(operation, current with { Progress = progress with { Status = "Downloading" } });
            }
            PublishProgress(operation, current with { Message = "Checking the installed model's exact artifact…" });
            var artifact = await store.FinishPullAsync(pull, client, token).ConfigureAwait(false);
            Notify(AdmissionChanged);
            result = current with { Phase = OllamaDownloadPhase.Downloaded, Artifact = artifact,
                Message = "Download verified in Ollama. Review the installed model before using it." };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result = current with { Phase = OllamaDownloadPhase.Cancelled,
                Message = "Download connection cancelled. Ollama may keep bytes it received. Review the installed model before resuming." };
        }
        catch (Exception ex)
        {
            logger.LogWarning("Ollama download {DownloadId} did not complete ({FailureType}).", initial.Id, ex.GetType().Name);
            result = current with { Phase = OllamaDownloadPhase.Failed,
                Message = "Could not verify the download. Review the installed model to refresh its status before retrying." };
        }

        Task cancellation;
        lock (_gate)
        {
            operation.Finishing = true;
            cancellation = operation.Cancellation;
        }
        try { await cancellation.ConfigureAwait(false); }
        catch (Exception ex) { logger.LogWarning("Ollama download cancellation could not drain cleanly ({FailureType}).", ex.GetType().Name); }
        finally { operation.Lifetime.Dispose(); }
        lock (_gate)
        {
            _current = result;
            _active = null;
        }
        Notify();
    }

    private void PublishProgress(Operation operation, OllamaDownloadSnapshot update)
    {
        lock (_gate)
        {
            if (_active != operation || operation.Token.IsCancellationRequested) return;
            _current = update;
        }
        Notify();
    }

    private void Notify() => Notify(Changed);

    private void Notify(Action? listeners)
    {
        if (listeners is null) return;
        foreach (Action listener in listeners.GetInvocationList())
        {
            try { listener(); }
            catch (Exception ex) { logger.LogWarning("Ollama download observer failed ({FailureType}).", ex.GetType().Name); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task worker;
        lock (_gate)
        {
            _closing = true;
            if (_active is { Finishing: false } operation && !operation.Token.IsCancellationRequested) RequestCancellation(operation);
            worker = _worker;
        }
        await worker.ConfigureAwait(false);
    }

    private sealed class Operation(OllamaDownloadSnapshot initial)
    {
        public OllamaDownloadSnapshot Initial { get; } = initial;
        public CancellationTokenSource Lifetime { get; } = new();
        public CancellationToken Token => Lifetime.Token;
        public Task Cancellation = Task.CompletedTask;
        public bool Finishing;
    }
}
