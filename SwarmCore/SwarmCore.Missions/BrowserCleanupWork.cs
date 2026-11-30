namespace SwarmCore.Missions;

/// <summary>Stops independent owned resources off the caller, attempts every drain even after
/// a stop fails, and retains all failures until every exact resource task has settled.</summary>
public static class BrowserCleanupWork
{
    public static async Task RunAsync(IEnumerable<(Action Stop, Func<Task>? Drain)> resources)
    {
        var workers = resources.Select(resource => Task.Run(async () =>
        {
            var failures = new List<Exception>();
            try { resource.Stop(); } catch (Exception ex) { failures.Add(ex); }
            if (resource.Drain is not null)
                try { await resource.Drain().ConfigureAwait(false); } catch (Exception ex) { failures.Add(ex); }
            if (failures.Count > 0) throw new AggregateException(failures);
        })).ToArray();
        var all = Task.WhenAll(workers);
        try { await all.ConfigureAwait(false); }
        catch { throw all.Exception!.Flatten(); }
    }
}
