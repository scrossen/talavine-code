using SwarmCore.Abstractions.LlmRouting.Decisions;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting;

public sealed partial class WorkspaceSessionCatalog
{
    public async Task SetStartingChoiceAsync(string id, long expectedPreferenceRevision, string lane, string model, CancellationToken ct = default)
    {
        using (await AcquireControlAdmissionAsync(ct).ConfigureAwait(false))
            SetControlStartingUnderLease(id, expectedPreferenceRevision, lane, model, null);
        NotifyControlSelectionChanged();
    }

    // The caller holds the existing cross-process index admission lease through the command claim and this replacement.
    internal void SetControlStartingUnderLease(string id, long preferenceRevision, string lane, string? model, Guid? operation)
    {
        var document = ParseAsync(CancellationToken.None).GetAwaiter().GetResult();
        var index = document.Sessions.FindIndex(s => s.Id == id);
        if (index < 0 || document.Sessions[index].StartingPreferenceRevision != preferenceRevision)
            throw new TaskControlConflictException("The saved route changed. Refresh the task.");
        var current = document.Sessions[index];
        var models = new Dictionary<string, string>(current.ModelChoices, StringComparer.OrdinalIgnoreCase);
        if (model is null) models.Remove(lane); else models[lane] = model;
        var selection = ModelSelectionPolicy.UserChoice(current.Selection ?? new(), lane, model);
        document.Sessions[index] = current with { LaneName = lane, ModelChoices = models, Selection = selection, LastStartingCommand = operation,
            StartingPreferenceRevision = checked(preferenceRevision + 1) };
        SaveUnderLeaseAsync(document, CancellationToken.None, remember: false).GetAwaiter().GetResult();
    }
    internal void NotifyControlSelectionChanged() => Changed?.Invoke();
}
