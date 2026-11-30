using SwarmCore.Coding.Permissions;
using SwarmCore.Coding.Routing;
using Talavine.TestSupport;

namespace SwarmCore.Coding.Tests;

public sealed class TaskPermissionWorkspaceTests
{
    private sealed class PendingApproval : ICodingRepositorySettingsApprovalStore
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> IsApprovedAsync(string root, string digest, CancellationToken ct)
        {
            Entered.TrySetResult();
            return Answer.Task.WaitAsync(ct);
        }
        public Task ApproveAsync(string root, string digest, CancellationToken ct) => throw new NotSupportedException();
        public Task RevokeAsync(string root, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Cancelled_standalone_permission_read_does_not_admit_an_empty_settings_directory()
    {
        using var scratch = TestTempDirectory.Create("cancelled-workspace-permissions");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RepositoryPermissionRules.ReadForWorkspaceAsync(
            scratch.Path, CodingPermissionMode.Auto, null, null, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task Same_path_replacement_during_permission_lookup_cannot_inherit_the_previous_directorys_approval()
    {
        using var scratch = TestTempDirectory.Create("task-permission-binding");
        var root = scratch.Combine("selected");
        Directory.CreateDirectory(Path.Combine(root, ".swarmcode"));
        File.WriteAllText(Path.Combine(root, ".swarmcode", "settings.json"), """{"permissions":{"allow":["fixture.action"]}}""");
        var approvals = new PendingApproval();
        var read = RepositoryPermissionRules.BindTurnAsync(new CodingTurnRequest { ConversationId = "test", UserMessage = "Read." },
            new() { RepositoryRoot = root }, CodingPermissionMode.Ask, new(), approvals, default);
        try
        {
            await approvals.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Directory.Move(root, scratch.Combine("previous"));
            Directory.CreateDirectory(root);
        }
        finally { approvals.Answer.TrySetResult(true); }
        await Assert.ThrowsAsync<InvalidOperationException>(() => read);
    }
}
