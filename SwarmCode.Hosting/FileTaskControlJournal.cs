using System.Text.Json;
using SwarmCore.Coding.TaskControl;

namespace SwarmCode.Hosting;

/// <summary>Owned control metadata only. Protected request text and execution evidence stay in the normal task stores.</summary>
internal sealed class FileTaskControlJournal(SwarmCodeDataPaths paths, string id)
{
    internal sealed record Item(TaskControlReceipt Receipt, string Fingerprint);
    internal sealed record State(long Revision, IReadOnlyList<Item> Items);
    internal const int Limit = 32;
    private readonly FileTaskOwnership _owners = new(paths);
    private readonly string _path = Path.Combine(paths.SessionsDirectory, "controls", StorageIds.Validate(id) + ".json");

    public State Read()
    {
        try
        {
            using var stream = File.OpenRead(_path);
            var state = JsonSerializer.Deserialize<State>(stream);
            if (state is null || state.Revision < 0 || state.Items is null || state.Items.Count > Limit
                || state.Items.Any(i => i?.Receipt is null || i.Receipt.Revision <= 0 || i.Receipt.Revision > state.Revision
                    || i.Receipt.OperationId == Guid.Empty || string.IsNullOrEmpty(i.Fingerprint)
                    || i.Receipt.State is not ("Claimed" or "Uncertain" or "Accepted" or "Rejected")))
                throw new InvalidDataException("Task control history needs inspection.");
            return state;
        }
        catch (FileNotFoundException) { return new(0, []); }
        catch (DirectoryNotFoundException) { return new(0, []); }
    }

    public State Save(State baseline, Item item)
    {
        if (!_owners.IsBound(id)) throw new InvalidOperationException("Only the current task owner can save a control.");
        using var write = _owners.Write(id);
        var current = Read();
        if (current.Revision != baseline.Revision || !current.Items.SequenceEqual(baseline.Items))
            throw new TaskControlConflictException("Task control history changed. Refresh the task.");
        var items = current.Items.Where(i => i.Receipt.OperationId != item.Receipt.OperationId).Append(item)
            .OrderBy(i => i.Receipt.Revision).ToList();
        if (items.Count > Limit)
        {
            var remove = items.FindIndex(i => i.Receipt.State is "Accepted" or "Rejected");
            if (remove < 0) throw new TaskControlConflictException("Too many unsettled task commands.");
            items.RemoveAt(remove);
        }
        var next = new State(Math.Max(current.Revision, item.Receipt.Revision), items);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next);
                stream.Flush(true);
            }
            SwarmCore.Abstractions.Storage.TransientFileLock.Retry(() => File.Move(temp, _path, true), accessDeniedIsTransient: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return next;
    }

    public void Recover(FileConversationJobStore jobs)
    {
        var state = Read();
        foreach (var item in state.Items.Where(i => i.Receipt.State is "Claimed" or "Uncertain").ToArray())
        {
            var receipt = item.Receipt;
            // Proposal execution is scheduled only AFTER the Accepted receipt is durably replaced.
            // A surviving Claimed record proves no generation was admitted. Never reconstruct its selection.
            if (receipt.Operation == "editorEdit.request" && receipt.State == "Claimed")
            {
                state = Save(state, item with { Receipt = receipt with { State = "Rejected", Detail = "The edit was interrupted before admission." } });
                continue;
            }
            var job = jobs.Load(id);
            var proven = Guid.TryParseExact(receipt.RunId, "N", out var runId) && runId != Guid.Empty
                && job?.RouteSwitchTurnId == receipt.RunId && job?.Request is not null
                && (receipt.Operation is "send" or "plan.approve" || receipt.Operation == "stop" && job.State == "Stopped");
            proven |= receipt.Operation == "plan.set" && job?.LastPlanCommand == receipt.OperationId;
            if (receipt.Operation is "budget.set" or "budget.account")
                proven = new WorkspaceSessionCatalog(paths).IsBudgetOperationAsync(id, receipt.OperationId).GetAwaiter().GetResult();
            if (receipt.Operation == "route.setStarting")
                proven = new WorkspaceSessionCatalog(paths).ObserveAsync(id).GetAwaiter().GetResult()?.LastStartingCommand == receipt.OperationId;
            var switched = receipt.Operation == "route.switchActive" ? job?.RouteSwitches.FirstOrDefault(s =>
                s.RequestId == receipt.OperationId.ToString("N") && s.TurnId == receipt.RunId) : null;
            // A Held receipt could mean failed admission, or a previously queued switch later held.
            // Without the original acknowledgement neither outcome can safely be reconstructed.
            proven |= switched?.Status is SwarmCore.Agent.Runtime.RouteSwitchStatus.Queued or SwarmCore.Agent.Runtime.RouteSwitchStatus.Applying
                or SwarmCore.Agent.Runtime.RouteSwitchStatus.Applied or SwarmCore.Agent.Runtime.RouteSwitchStatus.Superseded;
            if (!proven && receipt.State == "Uncertain") continue;
            var settled = receipt with { State = proven ? "Accepted" : "Uncertain",
                Detail = proven ? "Confirmed by the saved run." : "Inspect the previous command and its work before sending more." };
            state = Save(state, item with { Receipt = settled });
        }
        if (state.Items.Any(i => i.Receipt.State == "Uncertain"))
            throw new TaskRecoveryRequiredException("A previous task command has an uncertain outcome. Inspect its saved work.");
    }

    public void Delete()
    {
        using var scope = _owners.Write(id, cleanup: true);
        if (File.Exists(_path)) File.Delete(_path);
    }
}
