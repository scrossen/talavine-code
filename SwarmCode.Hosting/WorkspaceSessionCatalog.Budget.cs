using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SwarmCore.Abstractions.Budgets;

namespace SwarmCode.Hosting;

public sealed partial class WorkspaceSessionCatalog : ITaskModelBudgetStore
{
    private static readonly (int Id, long Start) BudgetProcess = ReadBudgetProcess();

    private static (int, long) ReadBudgetProcess()
    {
        using var self = Process.GetCurrentProcess();
        return (self.Id, self.StartTime.ToUniversalTime().Ticks);
    }

    private static bool StillOwnsCharge(TaskChargeEntry entry)
    {
        try
        {
            using var process = Process.GetProcessById(entry.ProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == entry.ProcessStartUtcTicks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private async Task<TaskModelBudgetAccount> LoadBudgetUnderLeaseAsync(string taskId, CancellationToken ct)
    {
        var doc = await ParseAsync(ct).ConfigureAwait(false);
        var root = taskId;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var row = doc.Sessions.SingleOrDefault(s => s.Id == root);
            if (!visited.Add(root) || row is null || doc.DeletedSessionIds.Contains(root))
                throw new InvalidOperationException("The task or its budget owner is unavailable.");
            if (row.ParentSessionId is null) break;
            root = row.ParentSessionId;
        }
        var path = BudgetFile(root);
        TaskModelBudgetAccount account;
        try
        {
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            account = await JsonSerializer.DeserializeAsync<TaskModelBudgetAccount>(source, Json, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("The task budget could not be read.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            var row = doc.Sessions.Single(s => s.Id == root);
            if (row.InitialForkBudgetUsd is { } seed && seed >= 0 && row.ForkedFromSessionId is not null && row.HasModelBudgetAccount)
                return new() { RootTaskId = root, LimitUsd = seed, Revision = 1 };
            if (row.HasModelBudgetAccount)
                throw new InvalidDataException("The saved provider budget ledger is missing. Restore it before using this task.");
            return new() { RootTaskId = root };
        }
        if (account.RootTaskId != root || account.Revision < 1 || account.LimitUsd < 0 || account.Charges is null)
            throw new InvalidDataException("The saved provider budget has an invalid identity or revision.");
        foreach (var (id, entry) in account.Charges.ToArray())
            if (entry.State == TaskChargeState.Dispatched && !StillOwnsCharge(entry))
                account.Charges[id] = entry with { State = TaskChargeState.Uncertain };
        return account;
    }

    private string BudgetFile(string root) => Path.Combine(_paths.SessionsDirectory, "budgets",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root))) + ".json");

    private async Task SaveBudgetUnderLeaseAsync(TaskModelBudgetAccount account, CancellationToken ct)
    {
        var path = BudgetFile(account.RootTaskId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(output, account, Json, ct).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private FileStream OpenBudgetFence(string root, bool exclusive)
    {
        var path = BudgetFile(root) + ".lock";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, FileMode.OpenOrCreate, exclusive ? FileAccess.ReadWrite : FileAccess.Read,
            exclusive ? FileShare.None : FileShare.Read);
    }

    public async Task<IDisposable> OpenUnmeteredAsync(string taskId, CancellationToken ct)
    {
        using var lease = await AcquireControlAdmissionAsync(ct).ConfigureAwait(false);
        var account = await LoadBudgetUnderLeaseAsync(taskId, ct).ConfigureAwait(false);
        if (account.LimitUsd.HasValue) throw new MissionBudgetExceededException("The root now requires a bounded provider charge.");
        return OpenBudgetFence(account.RootTaskId, exclusive: false);
    }

    public async Task<TaskModelBudgetView> ReadBudgetAsync(string taskId, CancellationToken ct = default)
    {
        using var lease = await AcquireControlAdmissionAsync(ct).ConfigureAwait(false);
        return (await LoadBudgetUnderLeaseAsync(taskId, ct).ConfigureAwait(false)).View(taskId);
    }

    internal async Task<TaskModelBudgetView> ReadBudgetUnderLeaseAsync(string taskId, CancellationToken ct)
        => (await LoadBudgetUnderLeaseAsync(taskId, ct).ConfigureAwait(false)).View(taskId);

    public async Task<TaskModelBudgetView> SetBudgetAsync(string taskId, string expectedRoot, long expectedRevision, decimal? limitUsd, CancellationToken ct = default)
    {
        using var lease = await AcquireControlAdmissionAsync(ct).ConfigureAwait(false);
        return await SetBudgetUnderLeaseAsync(taskId, expectedRoot, expectedRevision, limitUsd, null, ct).ConfigureAwait(false);
    }

    public async Task<TaskModelBudgetView> AccountUncertainAsync(string taskId, string expectedRoot, long revision, Guid attempt, CancellationToken ct = default)
    {
        using var lease = await AcquireControlAdmissionAsync(ct).ConfigureAwait(false);
        return await AccountUnderLeaseAsync(taskId, expectedRoot, revision, attempt, null, ct).ConfigureAwait(false);
    }

    internal async Task<TaskModelBudgetView> AccountUnderLeaseAsync(string taskId, string expectedRoot, long revision, Guid attempt, Guid? operation, CancellationToken ct)
    {
        var account = await LoadBudgetUnderLeaseAsync(taskId, ct).ConfigureAwait(false);
        account.AccountCeiling(taskId, expectedRoot, revision, attempt);
        account.LastSettingOperation = operation;
        await SaveBudgetUnderLeaseAsync(account, ct).ConfigureAwait(false);
        return account.View(taskId);
    }

    internal async Task<bool> IsBudgetOperationAsync(string id, Guid operationId)
    {
        using var lease = await AcquireControlAdmissionAsync(CancellationToken.None).ConfigureAwait(false);
        return (await LoadBudgetUnderLeaseAsync(id, CancellationToken.None).ConfigureAwait(false)).LastSettingOperation == operationId;
    }

    internal async Task<TaskModelBudgetView> SetBudgetUnderLeaseAsync(string taskId, string expectedRoot, long expectedRevision,
        decimal? limitUsd, Guid? operationId, CancellationToken ct)
    {
        var account = await LoadBudgetUnderLeaseAsync(taskId, ct).ConfigureAwait(false);
        FileStream? fence = null;
        if (account.LimitUsd is null && limitUsd.HasValue)
        {
            try { fence = OpenBudgetFence(account.RootTaskId, exclusive: true); }
            catch (IOException ex) { throw new InvalidOperationException("Uncapped model work is active on this task or a child. Wait for it to finish before enabling a cap.", ex); }
        }
        using var activation = fence;
        account.LastSettingOperation = operationId;
        account.SetLimit(taskId, expectedRoot, expectedRevision, limitUsd);
        await SaveBudgetUnderLeaseAsync(account, ct).ConfigureAwait(false);
        await EnsureBudgetMarkerUnderLeaseAsync(account, CancellationToken.None).ConfigureAwait(false);
        return account.View(taskId);
    }

    private async Task EnsureBudgetMarkerUnderLeaseAsync(TaskModelBudgetAccount account, CancellationToken ct)
    {
        var doc = await ParseAsync(ct).ConfigureAwait(false);
        var index = doc.Sessions.FindIndex(s => s.Id == account.RootTaskId);
        var row = doc.Sessions[index];
        if (!row.HasModelBudgetAccount || row.InitialForkBudgetUsd is not null)
        {
            if (row.InitialForkBudgetUsd is not null) await SaveBudgetUnderLeaseAsync(account, ct).ConfigureAwait(false);
            doc.Sessions[index] = row with { HasModelBudgetAccount = true, InitialForkBudgetUsd = null };
            await SaveUnderLeaseAsync(doc, CancellationToken.None, remember: false).ConfigureAwait(false);
        }
    }

    public async Task<TaskModelCharge?> AdmitChargeAsync(string taskId, Guid attempt, TaskModelQuote? quote, CancellationToken ct)
    {
        using var lease = await AcquireControlAdmissionAsync(ct).ConfigureAwait(false);
        var account = await LoadBudgetUnderLeaseAsync(taskId, ct).ConfigureAwait(false);
        if (account.LimitUsd is null) return null;
        // A previous process may have stopped after publishing the initialized account but before marking
        // its session. No physical request may acquire a charge until the missing-ledger fence is durable.
        await EnsureBudgetMarkerUnderLeaseAsync(account, ct).ConfigureAwait(false);
        if (account.CheckAdmission(taskId, attempt, quote) is { } hold)
        {
            account.LastHold = hold;
            await SaveBudgetUnderLeaseAsync(account, ct).ConfigureAwait(false);
            throw new MissionBudgetExceededException(hold);
        }
        var charge = new TaskModelCharge(account.RootTaskId, taskId, attempt, quote!);
        account.Charges.Add(attempt, new(charge, BudgetProcess.Id, BudgetProcess.Start, TaskChargeState.Dispatched));
        account.LastHold = null;
        await SaveBudgetUnderLeaseAsync(account, ct).ConfigureAwait(false);
        return charge;
    }

    public async Task ReleaseUnspentAsync(TaskModelCharge charge, CancellationToken ct)
    {
        using var lease = await AcquireControlAdmissionAsync(ct).ConfigureAwait(false);
        var account = await LoadBudgetUnderLeaseAsync(charge.RootTaskId, ct).ConfigureAwait(false);
        if (!account.Charges.TryGetValue(charge.Attempt, out var row) || row.Charge != charge
            || row.ProcessId != BudgetProcess.Id || row.ProcessStartUtcTicks != BudgetProcess.Start
            || row.State is not (TaskChargeState.Dispatched or TaskChargeState.Unspent))
            throw new InvalidOperationException("This process cannot establish that the attempt remained unspent.");
        account.Charges[charge.Attempt] = row with { State = TaskChargeState.Unspent };
        await SaveBudgetUnderLeaseAsync(account, ct).ConfigureAwait(false);
    }

    public async Task RecordChargeAsync(TaskModelCharge charge, TaskModelUsage? reported, CancellationToken ct)
    {
        using var lease = await AcquireControlAdmissionAsync(ct).ConfigureAwait(false);
        var account = await LoadBudgetUnderLeaseAsync(charge.RootTaskId, ct).ConfigureAwait(false);
        account.Record(charge, reported);
        await SaveBudgetUnderLeaseAsync(account, ct).ConfigureAwait(false);
    }
}
