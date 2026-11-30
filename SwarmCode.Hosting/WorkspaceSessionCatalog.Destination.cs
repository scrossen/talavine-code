namespace SwarmCode.Hosting;

public sealed partial class WorkspaceSessionCatalog : SwarmCore.Abstractions.LlmRouting.ITaskInferenceDestinationPolicy
{
    async Task<bool> SwarmCore.Abstractions.LlmRouting.ITaskInferenceDestinationPolicy.RequiresLocalInferenceAsync(string id, CancellationToken ct)
        => (await GetAsync(id, ct).ConfigureAwait(false))?.LocalInferenceOnly ?? true;

    public async Task<bool> RequiresLocalInferenceAsync(string id, CancellationToken ct = default)
    {
        var session = await GetAsync(id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("This task's inference destination is unavailable.");
        return session.LocalInferenceOnly;
    }

    /// <summary>Change only this task's inference destination under the shared index lease.</summary>
    public Task SetLocalInferenceOnlyAsync(string id, bool required, long expectedRevision, CancellationToken ct = default)
        => MutateAsync(doc =>
        {
            var index = doc.Sessions.FindIndex(s => s.Id == id);
            if (index < 0) throw new InvalidOperationException("This task was deleted. Its inference setting could not be saved.");
            var current = doc.Sessions[index];
            if (current.DestinationRevision != expectedRevision)
                throw new InvalidOperationException("The inference setting changed in another window. Your change was not saved.");
            if (!required && current.InheritedLocalInferenceOnly)
                throw new InvalidOperationException("A delegated task cannot relax its inherited inference setting.");
            doc.Sessions[index] = current with { LocalInferenceOnly = required, DestinationRevision = checked(expectedRevision + 1) };
            if (!required) return;

            // In-flight descendants may resume independently. Persist their inherited minimum
            // under the same lease even if their parent is subsequently deleted or relaxed.
            var children = doc.Sessions.Select((row, i) => (row, i)).Where(x => x.row.ParentSessionId is not null)
                .ToLookup(x => x.row.ParentSessionId!, StringComparer.Ordinal);
            var pending = new Queue<string>();
            var visited = new HashSet<string>(StringComparer.Ordinal) { id };
            pending.Enqueue(id);
            while (pending.TryDequeue(out var parent))
                foreach (var (child, i) in children[parent])
                {
                    if (!visited.Add(child.Id)) continue;
                    if (!child.InheritedLocalInferenceOnly)
                        doc.Sessions[i] = child with { LocalInferenceOnly = true, InheritedLocalInferenceOnly = true,
                            DestinationRevision = checked(child.DestinationRevision + 1) };
                    pending.Enqueue(child.Id);
                }
        }, ct);
}
