using SwarmCore.Coding.Projects;

namespace SwarmCode.App.Components.Chat;

public partial class TaskPreviewPanel
{
    private sealed class CheckDraft(Guid id, long version, TaskPreviewCheckDefinition definition)
    {
        public Guid Id { get; } = id;
        public long Version { get; } = version;
        public string Title { get; set; } = definition.Title;
        public TaskPreviewViewport Viewport { get; set; } = definition.Viewport;
        public string Role { get; set; } = definition.Role;
        public string Name { get; set; } = definition.Name;
        public string ExactText { get; set; } = definition.ExactText ?? "";
        public TaskPreviewCheckDefinition Definition => new(Title.Trim(), Viewport, Role.Trim(), Name,
            ExactText.Length == 0 ? null : ExactText);
    }

    private bool _checksOpen;
    private IReadOnlyList<TaskPreviewSavedCheck> _checks = [];
    private CheckDraft? _checkDraft;
    private TaskPreviewCheckReceipt? _checkResult;
    private string? _checkNotice;

    private bool CanUseChecks(TaskPreviewRun run) =>
        _run == run && !_busy && _lifetime is { } lifetime && Current(lifetime.Token);

    private bool CanRunChecks(TaskPreviewRun run, long epoch) =>
        CanUseChecks(run) && _ownership is { Owner: TaskPreviewOwner.Human, ActionInFlight: false } state &&
        state.Run == run && state.Epoch == epoch;

    private bool CheckStillCurrent(TaskPreviewRun run, long? epoch, CancellationToken token) =>
        Current(token) && _run == run && (epoch is null ||
            _ownership is { Owner: TaskPreviewOwner.Human } state && state.Run == run && state.Epoch == epoch);

    private void ResetChecks()
    {
        _checksOpen = false;
        _checks = [];
        _checkDraft = null;
        _checkResult = null;
        _checkNotice = null;
    }

    private async Task ToggleChecksAsync(TaskPreviewRun run)
    {
        if (!CanUseChecks(run)) return;
        _checksOpen = !_checksOpen;
        if (_checksOpen) await RefreshChecksAsync(run);
    }

    private Task RefreshChecksAsync(TaskPreviewRun run) =>
        CheckWorkAsync(run, null, "Loading saved browser checks…", (service, token) => ReadChecksAsync(service, run, null, token));

    private async Task ReadChecksAsync(ITaskPreviewChecks service, TaskPreviewRun run, long? epoch, CancellationToken token)
    {
        var checks = await Task.Run(() => service.ListAsync(run, token), token);
        if (CheckStillCurrent(run, epoch, token)) _checks = checks;
    }

    private static TaskPreviewCheckRevision? ActiveCheck(TaskPreviewSavedCheck check) =>
        check.Revisions.FirstOrDefault(revision => revision.Id == check.ActiveRevisionId);

    private bool CurrentCheck(TaskPreviewSavedCheck check) =>
        _checks.Any(current => current.Id == check.Id && current.Version == check.Version);

    private void NewCheck(TaskPreviewRun run, long epoch)
    {
        if (CanRunChecks(run, epoch)) EditCheck(new(Guid.NewGuid(), 0, new("", _viewport, "", "")));
    }

    private void EditCheck(TaskPreviewRun run, long epoch, TaskPreviewSavedCheck check)
    {
        if (CanRunChecks(run, epoch) && CurrentCheck(check) && ActiveCheck(check) is { } active)
            EditCheck(new(check.Id, check.Version, active.Definition));
    }

    private void EditCheck(CheckDraft draft)
    {
        _checkDraft = draft;
        _checkNotice = null;
        _checkResult = null;
    }

    private Task VerifyCheckAsync(TaskPreviewRun run, long epoch, CheckDraft draft) =>
        CheckWorkAsync(run, epoch, "Verifying browser check…", async (service, token) =>
        {
            if (_checkDraft != draft) return;
            var definition = draft.Definition;
            if (definition.Title.Length == 0 || definition.Role.Length == 0)
                throw new InvalidOperationException("Enter a title and an accessibility role.");
            RetireCheckInput();
            var receipt = await Task.Run(() => service.VerifyAndSaveAsync(run, epoch, draft.Id, draft.Version, definition, token), token);
            if (!ShowCheckResult(run, draft.Id, null, definition.Viewport, epoch, receipt, token) || !receipt.Passed) return;
            _checkDraft = null;
            await RefreshCheckInputAsync(run, epoch, token);
            await ReadChecksAsync(service, run, epoch, token);
        });

    private Task RunCheckAsync(TaskPreviewRun run, long epoch, TaskPreviewSavedCheck check) =>
        CheckWorkAsync(run, epoch, "Running browser check…", async (service, token) =>
        {
            if (!CurrentCheck(check) || ActiveCheck(check) is not { } active) return;
            RetireCheckInput();
            var receipt = await Task.Run(() => service.RunAsync(run, epoch, check.Id, check.Version, null, token), token);
            if (ShowCheckResult(run, check.Id, active.Id, active.Definition.Viewport, epoch, receipt, token) && receipt.Passed)
                await RefreshCheckInputAsync(run, epoch, token);
        });

    private Task RestoreCheckAsync(TaskPreviewRun run, long epoch, TaskPreviewSavedCheck check, Guid revisionId) =>
        CheckWorkAsync(run, epoch, "Restoring browser check…", async (service, token) =>
        {
            if (_checkDraft is not null || !CurrentCheck(check) || check.ActiveRevisionId == revisionId ||
                !check.Revisions.Any(revision => revision.Id == revisionId)) return;
            RetireCheckInput();
            await Task.Run(() => service.RollbackAsync(run, epoch, check.Id, check.Version, revisionId, token), token);
            if (!CheckStillCurrent(run, epoch, token)) return;
            _checkNotice = "Prior revision restored. Run it to check the current preview.";
            _checkResult = null;
            await RefreshCheckInputAsync(run, epoch, token);
            await ReadChecksAsync(service, run, epoch, token);
        });

    private void RetireCheckInput()
    {
        ClearInput();
        ClearFrame();
        _status = "Refresh preview for a fresh image and input.";
    }

    private bool ShowCheckResult(TaskPreviewRun run, Guid checkId, Guid? revisionId, TaskPreviewViewport viewport, long? epoch,
        TaskPreviewCheckReceipt receipt, CancellationToken token)
    {
        if (!CheckStillCurrent(run, epoch, token)) return false;
        if (receipt.Run != run || receipt.CheckId != checkId || receipt.Observation.Viewport != viewport ||
            revisionId is not null && receipt.RevisionId != revisionId ||
            receipt.Passed && receipt.RevisionId is null)
            throw new InvalidOperationException("The check result did not match this preview and saved check. Refresh checks.");
        _checkResult = receipt;
        _viewport = receipt.Observation.Viewport;
        return true;
    }

    private async Task RefreshCheckInputAsync(TaskPreviewRun run, long epoch, CancellationToken token)
    {
        if (!CheckStillCurrent(run, epoch, token)) return;
        try { await RefreshViewAsync(run, token); }
        catch (Exception error) when (IsDiagnosticFailure(error))
        {
            if (CheckStillCurrent(run, epoch, token))
                _status = "Refresh preview to get a fresh image.";
        }
    }

    private Task CheckWorkAsync(TaskPreviewRun run, long? epoch, string progress,
        Func<ITaskPreviewChecks, CancellationToken, Task> work)
    {
        if (!_checksOpen || !CanUseChecks(run) || Preview is not ITaskPreviewChecks service ||
            epoch is { } expected && !CanRunChecks(run, expected))
            return Task.CompletedTask;
        return RunAsync(_status, async token =>
        {
            _checkNotice = progress;
            if (epoch is not null) _checkResult = null;
            try
            {
                await work(service, token);
                if (CheckStillCurrent(run, epoch, token) && _checkNotice == progress) _checkNotice = null;
            }
            catch (ArgumentException)
            {
                if (CheckStillCurrent(run, epoch, token))
                    _checkNotice = "Check the title, accessibility role, name and visible text, then try again.";
            }
            catch (Exception error) when (IsDiagnosticFailure(error))
            {
                if (CheckStillCurrent(run, epoch, token))
                    _checkNotice = error is InvalidOperationException or InvalidDataException ? error.Message
                        : "Browser checks are unavailable. Refresh checks and try again.";
            }
        });
    }
}
