using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Coding.Commands;
using SwarmCore.Coding.Routing;
using SwarmCore.Coding.Tools.BackgroundShell;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    private CodingAcceptanceResult? _projectCommandAcceptance;
    public CodingAcceptanceResult? ProjectCommandAcceptance
    {
        get { lock (_gate) return _disposed ? null : _projectCommandAcceptance; }
    }

    private void PublishProjectCommandEvidence(CodingAcceptanceCheck check)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _projectCommandAcceptance = new(check.Passed ? CodingAcceptanceStatus.Passed : CodingAcceptanceStatus.Failed, check.Evidence, [check]);
        }
        Changed?.Invoke();
    }

    private sealed partial class RunnerCommands : ITaskProjectCommandControl
    {
        private readonly ProjectCommandDiscovery _discovery = new();

        public Task<ProjectCommandDiscoveryResult> DiscoverAsync(TaskCommandBinding binding, string relativeDirectory = ".", CancellationToken ct = default)
            => StartBoundAsync(binding, _ => _discovery.DiscoverAsync(binding.WorkingDirectory, relativeDirectory, ct), ct);

        public Task<TaskProjectCommandRevision> LoadAsync(TaskCommandBinding binding, ProjectCommandCandidate candidate, CancellationToken ct = default)
            => StartBoundAsync(binding, async _ => new TaskProjectCommandStore(_paths, binding).Load(
                await _discovery.RequireCurrentCandidateAsync(binding.WorkingDirectory, candidate, ct).ConfigureAwait(false)), ct);

        public Task<TaskProjectCommandRevision> SaveAsync(TaskCommandBinding binding, TaskProjectCommandRevision expected,
            TaskProjectCommandDefinition definition, CancellationToken ct = default)
            => StartBoundAsync(binding, async validate =>
            {
                var current = await _discovery.RequireCurrentCandidateAsync(binding.WorkingDirectory, expected.Candidate, ct).ConfigureAwait(false);
                await validate(ct).ConfigureAwait(false);
                lock (_runner._gate)
                {
                    if (_runner._disposed) throw new InvalidOperationException("The task closed before saving.");
                    return new TaskProjectCommandStore(_paths, binding).Save(expected, current, definition);
                }
            }, ct);

        public Task<BackgroundShellInfo> RunAsync(TaskCommandBinding binding, TaskProjectCommandRevision expected, CancellationToken ct = default)
            => RunReviewedAsync(binding, expected, null, null, ct);

        private Task<BackgroundShellInfo> RunReviewedAsync(TaskCommandBinding binding, TaskProjectCommandRevision expected,
            Guid? invocation, Func<CancellationToken, Task>? validatePreparation, CancellationToken ct)
            => StartBoundAsync(binding, async validate =>
            {
                var store = new TaskProjectCommandStore(_paths, binding);
                var reviewed = store.RequireCurrent(expected, expected.Candidate);
                return await _shells.StartProjectAsync(binding, reviewed,
                    async token =>
                    {
                        await validate(token).ConfigureAwait(false);
                        store.RequireCurrent(reviewed, reviewed.Candidate);
                        if (validatePreparation is not null) await validatePreparation(token).ConfigureAwait(false);
                    },
                    resume =>
                    {
                        lock (_runner._gate)
                        {
                            if (_runner._disposed) throw new InvalidOperationException("The task closed before the command started.");
                            ct.ThrowIfCancellationRequested();
                            resume();
                        }
                    }, _runner.PublishProjectCommandEvidence, _runner._services.GetService<ICodingTestReportArtifacts>(),
                    Path.Combine(_paths.SessionsDirectory, "test-report-scratch"), ct, invocation).ConfigureAwait(false);
            }, ct);
    }
}
