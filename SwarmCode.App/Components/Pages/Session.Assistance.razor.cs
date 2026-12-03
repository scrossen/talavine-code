using SwarmCore.Abstractions.Collaboration;
using SwarmCore.Coding;
using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace SwarmCode.App.Components.Pages;

public partial class Session
{
    private long _assistanceEditRevision;
    private string? _assistanceEditSession;
    private void BeginAssistanceEdit(long revision) { _assistanceEditRevision = revision; _assistanceEditSession = SessionId; }
    private readonly Dictionary<string, IReadOnlyList<string>> _assistanceModels = new(StringComparer.Ordinal);
    private IReadOnlyList<AssistanceModelChoice> AssistanceChoices => Lanes.SelectMany(l =>
        (_assistanceModels.GetValueOrDefault(l.Name) ?? [l.Model]).Select(m =>
            new AssistanceModelChoice(l.Name + "|" + m, l.Provider, m, l.Name)))
        .Concat(_session?.Assistance.OpinionModels ?? [])
        .Concat(_session?.Assistance.Reviewer is { } reviewer ? [reviewer] : [])
        .DistinctBy(c => c.Key).ToArray();

    private IReadOnlyList<AssistanceModelChoice> ReviewAssistanceChoices
    {
        get
        {
            if (App.Workspace is not { } host) return [];
            using var scope = host.Services.CreateScope();
            var nativeRunners = scope.ServiceProvider.GetServices<INativeLaneRunner>().ToArray();
            var nativeOptions = host.Services.GetService<IOptions<CodingOptions>>()?.Value.NativeAgents ?? new NativeAgentOptions();
            var policy = new CodingPermissionPolicy { Mode = App.Preferences.Current.Mode };
            return Lanes
                .Where(lane => !lane.IsNative || CodingTurnOrchestrator.CanAdmitReviewer(lane, nativeRunners, nativeOptions, permissions: policy))
                .SelectMany(l => (_assistanceModels.GetValueOrDefault(l.Name) ?? [l.Model]).Select(m =>
                    new AssistanceModelChoice(l.Name + "|" + m, l.Provider, m, l.Name)))
                .DistinctBy(c => c.Key).ToArray();
        }
    }

    private async Task LoadAssistanceChoicesAsync()
    {
        if (App.Workspace is not { } host) return;
        var sessionId = SessionId;
        var lanes = Lanes.ToArray();
        // Publish each lane's models as soon as it responds so one slow/offline provider never delays the whole picker.
        await Task.WhenAll(lanes.Select(async lane =>
        {
            IReadOnlyList<string> models;
            try
            {
                using var scope = host.Services.CreateScope();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var catalog = await Task.Run(() => scope.ServiceProvider.GetRequiredService<CodingModelCatalog>().GetCatalogAsync(lane, timeout.Token));
                models = catalog.Models.Count > 0 ? catalog.Models : [lane.Model];
            }
            catch (Exception) { models = [lane.Model]; }
            if (_disposed || SessionId != sessionId) return;
            await InvokeAsync(() =>
            {
                if (_disposed || SessionId != sessionId) return;
                _assistanceModels[lane.Name] = models;
                StateHasChanged();
            });
        }));
    }

    private async Task SaveAssistanceAsync(TurnAssistanceOptions options)
    {
        if (_runner.IsRunning || _session is null || SessionId != _assistanceEditSession) throw new InvalidOperationException("Wait for the current request to finish before changing these options.");
        var id = SessionId;
        await (App.Sessions ?? throw new InvalidOperationException("No conversation is selected.")).SetAssistanceAsync(id, options, _assistanceEditRevision);
        await RefreshSessionRecordAsync(id);
    }
}
