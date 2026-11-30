using SwarmCode.Hosting.Goals;
using SwarmCore.Abstractions.Processes;

namespace SwarmCode.Hosting.Tests;

public sealed class GoalTransferQuiescenceTests : TempDirTest
{
    private GoalTransferQuiescenceEvidence Proof()
        => new(1, DateTimeOffset.UtcNow,
            new(Paths.RootDirectory, [Path.Combine(Tmp, "nonexistent-source-executor")], []),
            new(Path.Combine(Tmp, "destination"), [Path.Combine(Tmp, "nonexistent-destination-executor")], []),
            [], "The isolated fixture has no external owned work.");

    [Fact]
    public void Exact_live_source_process_cannot_be_reported_as_stopped()
    {
        var proof = Proof(); var current = ExactProcessIdentityInspector.CaptureCurrent()!;
        proof = proof with { Source = proof.Source with { ExecutablePaths = [current.ExecutablePath], StoppedInstances = [current] } };
        Assert.False(GoalTransferQuiescence.Verify(proof, Paths.RootDirectory, proof.Destination.ProfileRoot));
    }

    [Fact]
    public void A_live_host_at_a_new_identity_is_detected_even_when_old_pid_is_absent()
    {
        var proof = Proof(); var current = ExactProcessIdentityInspector.CaptureCurrent()!;
        proof = proof with { Source = proof.Source with { ExecutablePaths = [current.ExecutablePath],
            StoppedInstances = [new(int.MaxValue, DateTime.UtcNow.AddHours(-1), current.ExecutablePath)] } };
        Assert.False(GoalTransferQuiescence.Verify(proof, Paths.RootDirectory, proof.Destination.ProfileRoot));
    }

    [Fact]
    public void Live_owned_job_blocks_transfer_even_after_hosts_exit()
    {
        var proof = Proof() with { OwnedProcesses = [ExactProcessIdentityInspector.CaptureCurrent()!] };
        Assert.False(GoalTransferQuiescence.Verify(proof, Paths.RootDirectory, proof.Destination.ProfileRoot));
    }

    [Fact]
    public void Missing_scope_or_stale_evidence_is_rejected_and_current_empty_fixture_is_accepted()
    {
        var proof = Proof();
        Assert.True(GoalTransferQuiescence.Verify(proof, Paths.RootDirectory, proof.Destination.ProfileRoot));
        Assert.Throws<InvalidOperationException>(() => GoalTransferQuiescence.Verify(proof with { CheckedAtUtc = DateTimeOffset.UtcNow.AddHours(-1) },
            Paths.RootDirectory, proof.Destination.ProfileRoot));
        Assert.Throws<InvalidOperationException>(() => GoalTransferQuiescence.Verify(proof, Path.Combine(Tmp, "different-source"), proof.Destination.ProfileRoot));
    }
}
