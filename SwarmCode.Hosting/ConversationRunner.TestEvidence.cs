using Microsoft.Extensions.DependencyInjection;
using SwarmCore.Coding;
using SwarmCore.Coding.Routing;

namespace SwarmCode.Hosting;

public sealed partial class ConversationRunner
{
    public Task<IReadOnlyDictionary<Guid, CodingTestFreshness>> ReadTestEvidenceFreshnessAsync(CodingAcceptanceResult expected,
        CancellationToken ct = default) => Task.Run(async () =>
    {
        var items = expected.Checks.Select(check => check.TestEvidence).OfType<CodingTestEvidence>().ToArray();
        if (items.Length == 0 || !IsCurrentTestEvidence(expected)) return Unavailable();
        try
        {
            var resolver = _services.GetService<ICodingWorkspaceResolver>();
            var workspace = resolver is null ? null : await resolver.ResolveAsync(ConversationId, ct).ConfigureAwait(false);
            if (workspace is null) return Unavailable();
            var statuses = await CodingTestEvidenceSource.CheckFreshnessAsync(workspace.FullRoot, items, ct).ConfigureAwait(false);
            var latest = await resolver!.ResolveAsync(ConversationId, ct).ConfigureAwait(false);
            return IsCurrentTestEvidence(expected) && SameBinding(workspace, latest) ? statuses : Unavailable();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return Unavailable(); }

        IReadOnlyDictionary<Guid, CodingTestFreshness> Unavailable() => items.DistinctBy(item => item.RunId)
            .ToDictionary(item => item.RunId, _ => CodingTestFreshness.Unavailable);
    }, ct);

    public Task<IReadOnlyList<CodingTestWatchTarget>> ReadTestEvidenceWatchRootsAsync(CodingAcceptanceResult expected, CancellationToken ct = default)
        => Task.Run<IReadOnlyList<CodingTestWatchTarget>>(async () =>
        {
            if (!IsCurrentTestEvidence(expected)) return [];
            try
            {
                var resolver = _services.GetService<ICodingWorkspaceResolver>();
                var workspace = resolver is null ? null : await resolver.ResolveAsync(ConversationId, ct).ConfigureAwait(false);
                if (workspace is null) return [];
                var roots = await CodingTestEvidenceSource.ReadWatchRootsAsync(workspace.FullRoot, ct).ConfigureAwait(false);
                var latest = await resolver!.ResolveAsync(ConversationId, ct).ConfigureAwait(false);
                return IsCurrentTestEvidence(expected) && SameBinding(workspace, latest) ? roots : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return []; }
        }, ct);

    /// <summary>Reads the exact private artifact still bound to the displayed task result.</summary>
    public Task<byte[]?> ReadTestReportAsync(CodingAcceptanceResult expected, Guid runId, CancellationToken ct = default)
        => ReadTestArtifactAsync(expected, runId, output: false, ct);

    public Task<byte[]?> ReadTestCommandOutputAsync(CodingAcceptanceResult expected, Guid runId, CancellationToken ct = default)
        => ReadTestArtifactAsync(expected, runId, output: true, ct);

    private Task<byte[]?> ReadTestArtifactAsync(CodingAcceptanceResult expected, Guid runId, bool output, CancellationToken ct)
        => Task.Run(async () =>
        {
            if (!IsCurrentTestEvidence(expected) || _services.GetService<AttachmentStore>() is not { } attachments) return null;
            var evidence = expected.Checks.Select(check => check.TestEvidence).FirstOrDefault(item => item?.RunId == runId);
            if (evidence is null) return null;
            var bytes = await (output ? attachments.ReadTestCommandOutputAsync(ConversationId, evidence, ct)
                : attachments.ReadTestReportAsync(ConversationId, evidence, ct)).ConfigureAwait(false);
            return IsCurrentTestEvidence(expected) ? bytes : null;
        }, ct);

    private bool IsCurrentTestEvidence(CodingAcceptanceResult expected)
    {
        lock (_gate) return !_disposed && (ReferenceEquals(_projectCommandAcceptance, expected)
            || _editActivity is null && ReferenceEquals(_acceptance, expected));
    }

    private static bool SameBinding(CodingWorkspace before, CodingWorkspace? after) => after is not null
        && before.FullRoot == after.FullRoot && Equals(before.TaskWorktree, after.TaskWorktree);
}
