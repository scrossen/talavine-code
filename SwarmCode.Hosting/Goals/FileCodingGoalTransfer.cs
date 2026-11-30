using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwarmCore.Abstractions.Processes;
using SwarmCore.Agent.Continual;
using SwarmCore.Coding.Goals;

namespace SwarmCode.Hosting.Goals;

public sealed record CodingGoalTransferFile(string RelativePath, string Sha256, long Length);
public sealed record CodingGoalTransferReceipt(string TransferId, Guid GoalId, string ConversationId,
    string SourceProfile, string DestinationProfile, string SnapshotDigest, long DestinationVersion,
    int CopiedFiles, int PreservedConversations, DateTimeOffset CompletedAtUtc);

/// <summary>
/// Recoverable same-device execution handoff. The caller is the trusted host, not a model tool.
/// It must prove both source and destination executors are stopped before each publication phase.
/// Only selected conversation-owned data moves; credentials, browser profiles, settings and schedules
/// remain explicit host-owned dependencies rather than silently copied profile state.
/// </summary>
public sealed class FileCodingGoalTransfer(SwarmCodeDataPaths source, SwarmCodeDataPaths destination)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private const long MaximumFile = 1024L * 1024 * 1024;
    private const long MaximumClosure = 2L * 1024 * 1024 * 1024;
    private readonly FileCodingGoalStore _source = new(source);
    private readonly FileCodingGoalStore _destination = new(destination);

    public async Task<CodingGoalTransferReceipt> TransferAsync(Guid goalId, long expectedSourceVersion, string transferId,
        CodingGoalTransferAdmission admission, Func<CancellationToken, Task<bool>> hostsQuiesced,
        CancellationToken ct = default)
    {
        CodingGoalTransferPolicy.ValidateId(transferId);
        if (PhysicalPathIdentity.Resolve(source.RootDirectory) == PhysicalPathIdentity.Resolve(destination.RootDirectory))
            throw new InvalidOperationException("Source and destination must be separate physical profiles.");
        await RequireStopped(hostsQuiesced, ct).ConfigureAwait(false);
        var folder = Path.Combine(destination.RootDirectory, "goals", "transfers", transferId);
        Directory.CreateDirectory(folder);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var operation = await Lease(Path.Combine(folder, ".operation.lock"), ct).ConfigureAwait(false);
        var journalPath = Path.Combine(folder, "transfer.json");
        Journal journal;
        if (File.Exists(journalPath))
        {
            journal = AtomicJsonFile.Read<Journal>(journalPath, Json) ?? throw new InvalidDataException("The transfer journal is unreadable.");
            if (journal.Snapshot.TransferId != transferId || journal.Snapshot.Goal.Id != goalId
                || journal.Snapshot.Goal.Version != expectedSourceVersion
                || journal.Snapshot.SourceProfile != source.RootDirectory || journal.Snapshot.DestinationProfile != destination.RootDirectory)
                throw new InvalidOperationException("This transfer identity belongs to a different source, destination or revision.");
            if (journal.Receipt is { } completed) { CleanupStaging(folder); return completed; }
        }
        else
        {
            var snapshot = await _source.CreateTransferSnapshotAsync(goalId, expectedSourceVersion, transferId, destination.RootDirectory, ct).ConfigureAwait(false);
            journal = await Capture(snapshot, admission, folder, ct).ConfigureAwait(false);
            AtomicJsonFile.Write(journalPath, journal, Json);
        }
        CodingGoalTransferPolicy.ValidateSnapshot(journal.Snapshot);
        await RequireStopped(hostsQuiesced, ct).ConfigureAwait(false);
        await _destination.StageTransferredAsync(journal.Snapshot, admission, ct).ConfigureAwait(false);
        if (journal.Stage == "Captured")
        {
            journal = journal with { Admission = admission };
            AtomicJsonFile.Write(journalPath, journal, Json);
        }
        await PublishClosure(journal, folder, ct).ConfigureAwait(false);
        journal = journal with { Stage = "DestinationStaged" };
        AtomicJsonFile.Write(journalPath, journal, Json);
        await RequireStopped(hostsQuiesced, ct).ConfigureAwait(false);
        await _source.RelinquishTransferredAsync(journal.Snapshot, () => VerifyDependencies(journal, ct), ct).ConfigureAwait(false);
        journal = journal with { Stage = "SourceRelinquished" };
        AtomicJsonFile.Write(journalPath, journal, Json);
        await RequireStopped(hostsQuiesced, ct).ConfigureAwait(false);
        var committed = await _destination.CommitTransferredAsync(journal.Snapshot, _source, ct).ConfigureAwait(false);
        var receipt = new CodingGoalTransferReceipt(transferId, goalId, committed.ConversationId, source.RootDirectory,
            destination.RootDirectory, journal.Snapshot.Digest, committed.Version, journal.Files.Count,
            journal.Conversations.Count, DateTimeOffset.UtcNow);
        AtomicJsonFile.Write(journalPath, journal with { Stage = "Completed", Receipt = receipt }, Json);
        CleanupStaging(folder);
        return receipt;
    }

    private static void CleanupStaging(string folder)
    {
        var files = Path.Combine(folder, "files");
        if (Directory.Exists(files)) Directory.Delete(files, recursive: true);
    }

    private async Task<Journal> Capture(CodingGoalTransferSnapshot snapshot, CodingGoalTransferAdmission admission, string folder, CancellationToken ct)
        => await _source.WithGoalsAsync(async rows =>
        {
            var current = rows.SingleOrDefault(row => row.Id == snapshot.Goal.Id);
            if (current is null || CodingGoalTransferPolicy.Digest(current) != snapshot.Digest)
                throw new InvalidOperationException("The source goal changed before its dependency closure was captured.");
            await using var catalogLease = await Lease(source.SessionIndexPath + ".lock", ct).ConfigureAwait(false);
            var catalog = ReadObject(source.SessionIndexPath, required: true);
            var all = catalog["sessions"]?.AsArray() ?? throw new InvalidDataException("The source conversation catalog is unreadable.");
            var selected = new HashSet<string>(StringComparer.Ordinal) { snapshot.Goal.ConversationId };
            bool changed;
            do
            {
                changed = false;
                foreach (var item in all.OfType<JsonObject>())
                    if (item["parentSessionId"]?.GetValue<string>() is { } parent && selected.Contains(parent)
                        && item["id"]?.GetValue<string>() is { } id) changed |= selected.Add(id);
                if (selected.Count > 512) throw new InvalidDataException("The selected conversation tree exceeds the transfer bound.");
            } while (changed);
            foreach (var id in selected)
            {
                StorageIds.Validate(id);
                if (all.OfType<JsonObject>().Count(item => item["id"]?.GetValue<string>() == id) != 1)
                    throw new InvalidOperationException("A source conversation is missing or ambiguous.");
            }
            var sessions = all.OfType<JsonObject>().Where(item => selected.Contains(item["id"]!.GetValue<string>())).Select(item => item.DeepClone()).ToArray();
            var files = new List<CodingGoalTransferFile>();
            long total = 0;
            foreach (var file in EnumerateOwnedSessionFiles(source.SessionsDirectory, selected))
            {
                ct.ThrowIfCancellationRequested();
                var info = new FileInfo(file);
                if (info.Length > MaximumFile || (total += info.Length) > MaximumClosure)
                    throw new InvalidDataException("The selected dependency closure exceeds the transfer size bound.");
                var relative = Path.GetRelativePath(source.RootDirectory, file);
                var staged = SafeChild(Path.Combine(folder, "files"), relative);
                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                await CopyFileAsync(file, staged, ct).ConfigureAwait(false);
                var stagedInfo = new FileInfo(staged);
                if (stagedInfo.Length != info.Length) throw new InvalidOperationException("A transfer dependency changed during capture.");
                var digest = await HashFileAsync(staged, ct).ConfigureAwait(false);
                files.Add(new(relative, digest, stagedInfo.Length));
            }
            var ledgers = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var name in new[] { "messages.json", "results.json", "reports.json" })
            {
                var path = Path.Combine(source.RootDirectory, "goals", name);
                if (File.Exists(path)) ledgers[name] = SelectGoalLedger(ReadObject(path, true), snapshot.Goal.Id);
            }
            // A selected current attachment must actually be in the captured closure.
            foreach (var attachment in CodingGoalPayload.Read(snapshot.Goal).Attachments)
            {
                var relative = Path.GetRelativePath(source.RootDirectory, attachment.LocalPath);
                if (!files.Any(file => file.RelativePath == relative && file.Length == attachment.Length
                    && file.Sha256.Equals(attachment.Sha256, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("A current attachment is missing or changed in the selected closure.");
            }
            return new Journal(snapshot, admission, "Captured", files, selected.Order().ToArray(), sessions, ledgers);
        }, ct).ConfigureAwait(false);

    private async Task PublishClosure(Journal journal, string folder, CancellationToken ct)
        => await _destination.WithGoalsAsync(async _ =>
        {
            await using var catalogLease = await Lease(destination.SessionIndexPath + ".lock", ct).ConfigureAwait(false);
            foreach (var file in journal.Files)
            {
                var staged = SafeChild(Path.Combine(folder, "files"), file.RelativePath);
                await VerifyFileAsync(staged, file, ct).ConfigureAwait(false);
                var target = SafeChild(destination.RootDirectory, file.RelativePath);
                if (File.Exists(target))
                {
                    await VerifyFileAsync(target, file, ct).ConfigureAwait(false);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                // Publish a fully flushed new file. A crash must not leave a partial target
                // that would block otherwise idempotent recovery after source retirement.
                var temporary = target + ".transfer-" + journal.Snapshot.TransferId + ".tmp";
                try
                {
                    await CopyFileAsync(staged, temporary, ct).ConfigureAwait(false);
                    await VerifyFileAsync(temporary, file, ct).ConfigureAwait(false);
                    File.Move(temporary, target, overwrite: false);
                }
                finally { File.Delete(temporary); }
            }
            var catalog = ReadObject(destination.SessionIndexPath, false);
            var sessions = catalog["sessions"] as JsonArray ?? new JsonArray();
            catalog["sessions"] = sessions;
            foreach (var session in journal.SessionRows) MergeArrayRecord(sessions, session, "id");
            var recent = catalog["recentRepositories"] as JsonArray ?? new JsonArray();
            catalog["recentRepositories"] = recent;
            foreach (var repository in journal.SessionRows.OfType<JsonObject>().Select(row => row["repositoryRoot"]?.GetValue<string>()).Where(value => value is not null).Distinct())
                if (!recent.Any(item => item?.GetValue<string>() == repository)) recent.Add(repository);
            AtomicJsonFile.Write(destination.SessionIndexPath, catalog, Json);
            foreach (var (name, input) in journal.Ledgers)
            {
                var targetPath = Path.Combine(destination.RootDirectory, "goals", name);
                var target = ReadObject(targetPath, false);
                MergeLedger(target, RebaseMessageAttachments(input, journal.Snapshot), journal.Snapshot.Goal.Id);
                AtomicJsonFile.Write(targetPath, target, Json);
            }
            return true;
        }, ct).ConfigureAwait(false);

    // Called while the source objective OS lease is held, including the cancellation write.
    private async Task VerifyDependencies(Journal journal, CancellationToken ct)
    {
            await using var catalogLease = await Lease(source.SessionIndexPath + ".lock", ct).ConfigureAwait(false);
            var selected = journal.Conversations.ToHashSet(StringComparer.Ordinal);
            var currentFiles = EnumerateOwnedSessionFiles(source.SessionsDirectory, selected)
                .Select(file => Path.GetRelativePath(source.RootDirectory, file)).Order(StringComparer.Ordinal).ToArray();
            if (!currentFiles.SequenceEqual(journal.Files.Select(file => file.RelativePath).Order(StringComparer.Ordinal)))
                throw new InvalidOperationException("The source conversation dependency set changed after staging.");
            foreach (var file in journal.Files)
                await VerifyFileAsync(SafeChild(source.RootDirectory, file.RelativePath), file, ct).ConfigureAwait(false);
            var index = ReadObject(source.SessionIndexPath, true)["sessions"]!.AsArray();
            if (index.OfType<JsonObject>().Any(row => row["parentSessionId"]?.GetValue<string>() is { } parent
                && selected.Contains(parent) && row["id"]?.GetValue<string>() is { } id && !selected.Contains(id)))
                throw new InvalidOperationException("A source child conversation was added after staging.");
            foreach (var row in journal.SessionRows)
            {
                var id = row!["id"]!.GetValue<string>();
                var actual = index.OfType<JsonObject>().SingleOrDefault(item => item["id"]?.GetValue<string>() == id);
                if (!JsonNode.DeepEquals(row, actual)) throw new InvalidOperationException("A source conversation changed after staging.");
            }
            foreach (var name in new[] { "messages.json", "results.json", "reports.json" })
            {
                var ledgerPath = Path.Combine(source.RootDirectory, "goals", name);
                var exists = File.Exists(ledgerPath);
                if (journal.Ledgers.TryGetValue(name, out var ledger) != exists || exists
                    && !JsonNode.DeepEquals(ledger, SelectGoalLedger(ReadObject(ledgerPath, true), journal.Snapshot.Goal.Id)))
                    throw new InvalidOperationException("A source goal ledger changed after staging.");
            }
    }

    private static IEnumerable<string> EnumerateOwnedSessionFiles(string directory, HashSet<string> ids)
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A linked session file/directory cannot be transferred.");
            if (Directory.Exists(entry))
            {
                foreach (var file in EnumerateOwnedSessionFiles(entry, ids)) yield return file;
            }
            else
            {
                var segments = entry.Split(Path.DirectorySeparatorChar);
                var filename = Path.GetFileName(entry);
                if (!filename.EndsWith(".lock", StringComparison.Ordinal) && !filename.EndsWith(".tmp", StringComparison.Ordinal)
                    && (segments.Any(ids.Contains) || ids.Any(id => filename == id || filename.StartsWith(id + ".", StringComparison.Ordinal)))) yield return entry;
            }
        }
    }

    private static JsonObject SelectGoalLedger(JsonObject source, Guid id)
    {
        if (source["schema"]?.GetValue<int>() != 1) throw new InvalidDataException("A source goal ledger has an unsupported schema.");
        var selected = new JsonObject();
        foreach (var (name, value) in source)
        {
            if (value is JsonArray array)
                selected[name] = new JsonArray(array.OfType<JsonObject>().Where(row => IsGoal(row["goalId"], id)).Select(row => row.DeepClone()).ToArray());
            else if (name == "retiredHandles" && value is JsonObject handles)
                selected[name] = new JsonObject(handles.Where(pair => IsGoal(pair.Value, id)).Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
            else if (name == "acceptanceProofs" && value is JsonObject proofs)
                selected[name] = new JsonObject(proofs.Where(pair => Guid.TryParse(pair.Key, out var key) && key == id).Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
            else if (name is "schema" or "sequence") selected[name] = value?.DeepClone();
        }
        return selected;
    }
    private static void MergeLedger(JsonObject target, JsonObject input, Guid id)
    {
        if (target["schema"] is not null && target["schema"]!.GetValue<int>() > 1) throw new InvalidDataException("A destination ledger has an unsupported schema.");
        target["schema"] = 1;
        target["sequence"] = Math.Max(target["sequence"]?.GetValue<long>() ?? 0, input["sequence"]?.GetValue<long>() ?? 0);
        if (target["instanceId"] is null && input.ContainsKey("names")) target["instanceId"] = Guid.NewGuid().ToString("N");
        foreach (var (name, value) in input)
        {
            if (value is JsonArray rows)
            {
                var dest = target[name] as JsonArray ?? new JsonArray(); target[name] = dest;
                foreach (var row in rows.OfType<JsonObject>())
                {
                    var key = name switch { "names" => "goalId", "commands" => "key", _ => "id" };
                    MergeArrayRecord(dest, row, key);
                }
            }
            else if (value is JsonObject map)
            {
                var dest = target[name] as JsonObject ?? new JsonObject(); target[name] = dest;
                foreach (var (key, item) in map)
                {
                    if (dest.TryGetPropertyValue(key, out var existing) && !JsonNode.DeepEquals(existing, item))
                        throw new InvalidOperationException("A destination goal ledger record conflicts with the transfer.");
                    dest[key] = item?.DeepClone();
                }
            }
        }
    }
    private static void MergeArrayRecord(JsonArray target, JsonNode? row, string key)
    {
        var identity = row?[key]?.ToJsonString() ?? throw new InvalidDataException("A selected record has no stable identity.");
        var matches = target.Where(item => item?[key]?.ToJsonString() == identity).Take(2).ToArray();
        if (matches.Length > 1 || matches.Length == 1 && !JsonNode.DeepEquals(matches[0], row))
            throw new InvalidOperationException("A destination record changed or has a conflicting identity.");
        if (matches.Length == 0) target.Add(row!.DeepClone());
    }
    private static JsonObject RebaseMessageAttachments(JsonObject original, CodingGoalTransferSnapshot snapshot)
    {
        var copy = original.DeepClone().AsObject();
        // Saved command fingerprints and historical provider transcripts remain byte-for-byte source
        // evidence. Only live mailbox attachment references receive the new host-owned file path.
        if (copy["messages"] is JsonArray messages)
            foreach (var attachment in messages.OfType<JsonObject>().SelectMany(message => (message["attachments"] as JsonArray ?? []).OfType<JsonObject>()))
                if (attachment["localPath"]?.GetValue<string>() is { } path)
                    attachment["localPath"] = CodingGoalTransferPolicy.Rebase(path, snapshot.SourceProfile, snapshot.DestinationProfile);
        return copy;
    }
    private static bool IsGoal(JsonNode? node, Guid id) => node is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var parsed) && parsed == id;
    private static JsonObject ReadObject(string path, bool required)
    {
        if (!File.Exists(path)) return required ? throw new FileNotFoundException("A required transfer dependency is missing.", path) : new();
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("A transfer dependency must be a regular local file.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return JsonNode.Parse(stream)?.AsObject() ?? throw new InvalidDataException("A transfer dependency is unreadable.");
    }
    private static string SafeChild(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var actual = Path.GetRelativePath(root, full);
        if (Path.IsPathRooted(actual) || actual == ".." || actual.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("A transfer file escapes its owning profile.");
        var parent = Path.GetDirectoryName(full);
        while (parent is not null && Path.GetFullPath(parent).Length >= Path.GetFullPath(root).Length)
        {
            if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("A transfer target cannot traverse a link.");
            parent = Path.GetDirectoryName(parent);
        }
        if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("A transfer target cannot be a link.");
        return full;
    }
    private static async Task VerifyFileAsync(string path, CodingGoalTransferFile expected, CancellationToken ct)
    {
        if (new FileInfo(path).Length != expected.Length || await HashFileAsync(path, ct).ConfigureAwait(false) != expected.Sha256)
            throw new InvalidOperationException("A transfer dependency changed; it was not replaced or replayed.");
    }
    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (input.Length > MaximumFile) throw new InvalidDataException("A transfer dependency exceeds its size bound.");
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false));
    }
    private static async Task CopyFileAsync(string sourceFile, string destinationFile, CancellationToken ct)
    {
        await using var input = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (input.Length > MaximumFile) throw new InvalidDataException("A transfer dependency exceeds its size bound.");
        await using var output = new FileStream(destinationFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(destinationFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var buffer = new byte[81920];
        long copied = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if ((copied += read) > MaximumFile) throw new InvalidDataException("A transfer dependency grew beyond its size bound.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        await output.FlushAsync(ct).ConfigureAwait(false);
        output.Flush(true);
        if (output.Length != input.Length || output.Length > MaximumFile)
            throw new InvalidOperationException("A transfer dependency changed during copying.");
    }
    private static async Task RequireStopped(Func<CancellationToken, Task<bool>> probe, CancellationToken ct)
    {
        if (!await probe(ct).ConfigureAwait(false)) throw new InvalidOperationException("Both source and destination hosts must be quiesced before transferring execution.");
    }
    private static async Task<FileStream> Lease(string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var until = DateTimeOffset.UtcNow.AddSeconds(20);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTimeOffset.UtcNow < until) { await Task.Delay(25, ct).ConfigureAwait(false); }
        }
    }
    private sealed record Journal(CodingGoalTransferSnapshot Snapshot, CodingGoalTransferAdmission Admission, string Stage,
        IReadOnlyList<CodingGoalTransferFile> Files, IReadOnlyList<string> Conversations,
        IReadOnlyList<JsonNode?> SessionRows, IReadOnlyDictionary<string, JsonObject> Ledgers,
        CodingGoalTransferReceipt? Receipt = null);
}
