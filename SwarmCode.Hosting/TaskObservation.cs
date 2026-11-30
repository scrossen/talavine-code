namespace SwarmCode.Hosting;

/// <summary>Only finalized presentation values and the last saved job status. Reading cannot start or restore a runner.</summary>
public sealed record TaskObservation(string State, IReadOnlyList<SavedTranscriptEntry> Entries)
{
    public static TaskObservation Read(SwarmCodeDataPaths paths, string taskId)
    {
        if (WorkspaceSessionCatalog.IsDeleted(paths, taskId)) return new("Deleted", []);
        var job = new FileConversationJobStore(paths).Load(taskId);
        var journal = new FileTranscriptJournal(paths);
        var entries = journal.Exists(taskId)
            ? journal.Load(taskId).Entries.Select(SavedTranscriptEntry.From).OfType<SavedTranscriptEntry>().ToList()
            : job is { Entries.Count: > 0 } ? job.Entries
            : TranscriptHistory.Build(new FileConversationStore(paths).ObserveTurns(taskId), [])
                .Select(SavedTranscriptEntry.From).OfType<SavedTranscriptEntry>().ToList();
        return new(job?.State == "Running" ? "Last saved while running" : job?.State ?? "No saved job", entries);
    }
}
