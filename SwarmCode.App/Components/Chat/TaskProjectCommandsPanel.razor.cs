using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using SwarmCore.Agent.Procedures;
using SwarmCore.Chat.Components;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Projects;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.App.Components.Chat;

public partial class TaskProjectCommandsPanel
{
    [Parameter, EditorRequired] public string PanelId { get; set; } = "";
    [Parameter, EditorRequired] public ITaskCommandControl Control { get; set; } = default!;
    [Parameter, EditorRequired] public ITaskProjectCommandControl Projects { get; set; } = default!;
    [Parameter, EditorRequired] public Func<bool> IsCurrent { get; set; } = default!;
    [Parameter] public bool Active { get; set; }
    [Parameter] public EventCallback<BackgroundShellInfo> OnRun { get; set; }

    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;
    private string _folder = ".";
    private string _candidateId = "";
    private TaskCommandBinding? _binding;
    private ProjectCommandDiscoveryResult? _discovery;
    private TaskProjectCommandRevision? _expected;
    private TaskProjectCommandRevision? _latest;
    private TaskProjectCommandDefinition? _draft;
    private string _timeout = "";
    private string _environment = "";
    private long _edit;
    private bool _dirty;
    private bool _actionFailed;
    private string? _busy;
    private string? _notice;
    private string? _error;
    private PreparationSource? _preparation;

    private bool CanAct => !_disposed && Active && IsCurrent() && _busy is null;

    protected override void OnParametersSet() => SetPreparationSource();

    private void SetPreparationSource()
    {
        var folder = _discovery?.RelativeDirectory ?? ".";
        if (Control is not ITaskCheckoutPreparation preparation) _preparation = null;
        else if (_preparation?.Matches(Control, _binding, folder) != true)
            _preparation = new(Control, preparation, _binding, folder);
    }

    private async Task DiscoverAsync()
    {
        if (!CanAct) return;
        var folder = _folder;
        var commands = Control;
        var projects = Projects;
        var result = await WorkAsync("Reading project files…", "Project files could not be read.", async token =>
        {
            var binding = await commands.ReadBindingAsync(token).ConfigureAwait(false);
            var discovery = await projects.DiscoverAsync(binding, folder, token).ConfigureAwait(false);
            return new Discovery(binding, discovery);
        });
        if (result is null) return;

        _binding = result.Binding;
        _discovery = result.Result;
        SetPreparationSource();
        _candidateId = "";
        _expected = _latest = null;
        _draft = null;
        _dirty = _actionFailed = false;
        _edit++;
    }

    private async Task ReviewAsync(ProjectCommandDiscoveryResult discovery, TaskCommandBinding binding)
    {
        if (!CanAct || !ReferenceEquals(discovery, _discovery) || binding != _binding) return;
        var id = _candidateId;
        if (discovery.Candidates.FirstOrDefault(candidate => candidate.Id == id) is not { } candidate)
        {
            _error = "Choose a project command to review.";
            return;
        }
        if (_expected?.Candidate.Id == id) return;
        var projects = Projects;
        var revision = await WorkAsync("Loading revision…", "The command revision could not be loaded.",
            token => projects.LoadAsync(binding, candidate, token));
        if (revision is not null) ShowRevision(revision);
    }

    private async Task SaveAsync(TaskCommandBinding binding, TaskProjectCommandRevision expected)
    {
        if (!CanUseReview(binding, expected) || _draft is not { } draft) return;
        if (!int.TryParse(_timeout, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds < 1)
        {
            _error = "Enter a timeout in whole seconds.";
            return;
        }
        var definition = draft with
        {
            TimeoutSeconds = seconds,
            EnvironmentReferences = _environment.Split(["\r\n", "\n", "\r"], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        };
        var projects = Projects;
        var revision = await WorkAsync("Saving revision…", "The revision could not be saved. Your edits are kept.",
            token => projects.SaveAsync(binding, expected, definition, token));
        if (_disposed) return;
        if (revision is null) { _actionFailed = true; return; }
        ShowRevision(revision);
        _notice = $"{RevisionLabel(revision)} saved.";
    }

    private async Task ReviewLatestAsync(TaskCommandBinding binding, TaskProjectCommandRevision expected)
    {
        if (!CanUseReview(binding, expected) || _discovery is not { } previous) return;
        var projects = Projects;
        var latest = await WorkAsync("Loading latest revision…", "The latest revision could not be loaded. Your draft is kept.",
            async token =>
            {
                var discovery = await projects.DiscoverAsync(binding, previous.RelativeDirectory, token).ConfigureAwait(false);
                var candidate = discovery.Candidates.FirstOrDefault(candidate => candidate.Id == expected.Candidate.Id)
                    ?? throw new InvalidOperationException("This command is no longer listed in the project metadata. Your draft is kept.");
                var revision = await projects.LoadAsync(binding, candidate, token).ConfigureAwait(false);
                return new LatestDiscovery(discovery, revision);
            });
        if (latest is null) return;
        _discovery = latest.Discovery;
        SetPreparationSource();
        _expected = _latest = latest.Revision;
        _dirty = true;
        _actionFailed = false;
        _edit++;
        _notice = "Compare the saved revision with your draft before saving or discarding your edits.";
    }

    private async Task RunAsync(TaskCommandBinding binding, TaskProjectCommandRevision expected, long edit)
    {
        if (edit != _edit || !CanUseReview(binding, expected) || _dirty || _actionFailed || expected.Revision == 0 || expected.RequiresSave) return;
        var projects = Projects;
        var run = await WorkAsync("Starting command…", "The start could not be confirmed. Check the runs before trying again.",
            token => projects.RunAsync(binding, expected, token));
        if (_disposed) return;
        if (run is null) { _actionFailed = true; return; }
        if (CanAct) await OnRun.InvokeAsync(run);
    }

    private bool CanUseReview(TaskCommandBinding binding, TaskProjectCommandRevision expected) =>
        CanAct && binding == _binding && ReferenceEquals(expected, _expected) && expected.Candidate.Id == _candidateId;

    private async Task<T?> WorkAsync<T>(string pending, string fallback, Func<CancellationToken, Task<T>> work)
        where T : class
    {
        _notice = _error = null;
        _busy = pending;
        var token = _lifetime.Token;
        try
        {
            var result = await Task.Run(() => work(token), token);
            return _disposed ? null : result;
        }
        catch (Exception exception)
        {
            if (!_disposed)
                _error = exception is (ArgumentException or InvalidOperationException) and not ObjectDisposedException
                    ? exception.Message : fallback;
            return null;
        }
        finally
        {
            _busy = null;
        }
    }

    private void ShowRevision(TaskProjectCommandRevision revision)
    {
        _expected = revision;
        _latest = null;
        _draft = revision.Definition;
        _environment = string.Join("\n", _draft.EnvironmentReferences);
        _timeout = _draft.TimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        _dirty = _actionFailed = false;
        _edit++;
    }

    private void ResetDraft(TaskProjectCommandRevision expected)
    {
        if (!CanAct || !ReferenceEquals(_expected, expected)) return;
        // A failed start/save must still be rechecked before starting the saved revision.
        var actionFailed = _actionFailed;
        ShowRevision(expected);
        _actionFailed = actionFailed;
        if (!actionFailed) _error = _notice = null;
    }

    private void MarkEdited()
    {
        _dirty = true;
        _edit++;
        _notice = null;
    }

    private void Edit(TaskProjectCommandDefinition definition)
    {
        if (!CanAct) return;
        _draft = definition;
        MarkEdited();
    }

    private void EditExecutable(TaskProjectCommandRevision expected, string value)
    {
        if (ReferenceEquals(expected, _expected) && _draft is { } draft) Edit(draft with { Executable = value });
    }

    private void EditDirectory(TaskProjectCommandRevision expected, string value)
    {
        if (ReferenceEquals(expected, _expected) && _draft is { } draft) Edit(draft with { RelativeDirectory = value });
    }

    private void EditTimeout(ChangeEventArgs args)
    {
        if (!CanAct) return;
        _timeout = Value(args);
        MarkEdited();
    }

    private void EditEnvironment(string value)
    {
        if (!CanAct) return;
        _environment = value;
        MarkEdited();
    }

    private void EditEvidence(ChangeEventArgs args)
    {
        if (_draft is { } draft && Enum.TryParse<ProjectCommandExpectedEvidence>(Value(args), out var evidence))
            Edit(draft with { ExpectedEvidence = evidence });
    }

    private void AddArgument()
    {
        if (_draft is { } draft) Edit(draft with { Arguments = [.. draft.Arguments, ""] });
    }

    private void SetArgument(int index, string argument)
    {
        if (_draft is not { } draft || index >= draft.Arguments.Count) return;
        var arguments = draft.Arguments.ToArray();
        arguments[index] = argument;
        Edit(draft with { Arguments = arguments });
    }

    private void RemoveArgument(int index)
    {
        if (_draft is { } draft && index < draft.Arguments.Count)
            Edit(draft with { Arguments = draft.Arguments.Where((_, i) => i != index).ToArray() });
    }

    private static string Value(ChangeEventArgs args) => args.Value?.ToString() ?? "";

    private static string RevisionLabel(TaskProjectCommandRevision revision) =>
        revision.Revision == 0 ? "Discovered definition" : $"Revision {revision.Revision}";

    private static string EvidenceLabel(ProjectCommandExpectedEvidence evidence) => evidence switch
    {
        ProjectCommandExpectedEvidence.Trx => "TRX report",
        ProjectCommandExpectedEvidence.JUnit => "JUnit report",
        _ => "Process exit"
    };

    private static string DefinitionText(TaskProjectCommandDefinition definition) =>
        $"Executable  {definition.Executable}\nArguments  {JsonSerializer.Serialize(definition.Arguments)}\n" +
        $"Working folder  {definition.RelativeDirectory}\nEnvironment references  {string.Join(", ", definition.EnvironmentReferences)}\n" +
        $"Timeout  {definition.TimeoutSeconds} seconds\nExpected evidence  {EvidenceLabel(definition.ExpectedEvidence)}";

    private async Task<bool> OpenPreparationRunAsync(CheckoutPreparationPendingCommandView pending, CancellationToken ct)
    {
        var commands = Control;
        if (pending.CommandRunId is not { } id) return false;
        var run = await Task.Run(() => commands.List().SingleOrDefault(run => run.Id == id && run.Owner == commands.TaskId
            && run.Kind == BackgroundShellKind.ProjectCommand && run.ProjectInvocation == pending.InvocationId), ct);
        if (_disposed || ct.IsCancellationRequested || !Active || !IsCurrent() || !ReferenceEquals(commands, Control) || run is null) return false;
        await OnRun.InvokeAsync(run);
        return true;
    }

    public void Dispose()
    {
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private sealed class PreparationSource(ITaskCommandControl commands, ITaskCheckoutPreparation preparation,
        TaskCommandBinding? selectedBinding, string relativeDirectory) : ICheckoutPreparationSource
    {
        private TaskCommandBinding? _binding = selectedBinding;
        public string RelativeDirectory { get; } = relativeDirectory;

        public bool Matches(ITaskCommandControl control, TaskCommandBinding? binding, string folder) =>
            ReferenceEquals(commands, control) && selectedBinding == binding && RelativeDirectory == folder;

        public async Task<CheckoutPreparationView> ReadAsync(CancellationToken ct)
        {
            var binding = await BindAsync(ct).ConfigureAwait(false);
            var state = await preparation.GetPreparationAsync(binding, RelativeDirectory, ct).ConfigureAwait(false);
            return new(state.Version, state.ActiveRevisionId,
                state.Revisions.Select(revision => new CheckoutPreparationRevisionView(revision.Id, revision.VerifiedAt, revision.Compatible)
                {
                    StartingRoute = Route(revision.StartingRoute), ActualRoute = Route(revision.ActualRoute)
                }).ToArray(),
                state.NeedsInspection, state.InspectionId is not null, Activity(state.Activity))
            {
                PendingCommand = state.PendingCommand is { } pending ? new(pending.InvocationId, pending.Label, pending.CommandRunId) : null
            };
        }

        public async Task<CheckoutPreparationActivityView?> ReadActivityAsync(CancellationToken ct)
            => Activity(await preparation.GetPreparationActivityAsync(await BindAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false));

        private async Task<TaskCommandBinding> BindAsync(CancellationToken ct)
        {
            if (Volatile.Read(ref _binding) is { } bound) return bound;
            var binding = await commands.ReadBindingAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var previous = Interlocked.CompareExchange(ref _binding, binding, null);
            if (previous is not null && previous != binding) throw new InvalidOperationException("The checkout changed. Reopen the task.");
            return binding;
        }

        private static CheckoutPreparationActivityView? Activity(CheckoutPreparationActivity? activity) => activity is null ? null
            : new(activity.RunId, activity.RelativeDirectory, activity.Phase, activity.Step, activity.TotalSteps, activity.Message, Result(activity.Result));

        private static CheckoutPreparationResultView? Result(CheckoutPreparationResult? result) => result is { Evidence.Counts: { } counts }
            ? new(result.Replayed, result.Evidence.ReportKind.ToString(), counts.Passed, counts.Skipped)
                { StartingRoute = Route(result.StartingRoute), ActualRoute = Route(result.ActualRoute) }
            : null;

        private static CheckoutPreparationRouteView? Route(AgentProcedurePlannerRoute? route) => route is null ? null
            : new(route.Lane, route.Provider, route.Model);

        private TaskCommandBinding Binding => Volatile.Read(ref _binding)
            ?? throw new InvalidOperationException("Choose a checked project folder first.");

        public Task<Guid> StartAsync(long expectedVersion) => preparation.StartPreparationAsync(Binding, RelativeDirectory, expectedVersion);
        public Task StopAsync(Guid runId) => preparation.StopPreparationAsync(Binding, runId);
        public Task InspectAsync(long expectedVersion) => preparation.InspectPreparationAsync(Binding, RelativeDirectory, expectedVersion);
        public Task RestoreAsync(long expectedVersion, Guid revisionId) =>
            preparation.RollbackPreparationAsync(Binding, RelativeDirectory, expectedVersion, revisionId);
    }

    private sealed record Discovery(TaskCommandBinding Binding, ProjectCommandDiscoveryResult Result);
    private sealed record LatestDiscovery(ProjectCommandDiscoveryResult Discovery, TaskProjectCommandRevision Revision);
}
