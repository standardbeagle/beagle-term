namespace BeagleTerm.SessionServer;

/// <summary>
/// The <c>resources</c> object of <c>health</c>: the size of every long-lived, client- or
/// session-keyed collection that has grown without bound at some point in this daemon's history.
///
/// <para>
/// The daemon outlives its clients by days, and each of these leaked silently — a status of "ok"
/// over a heap that only climbed. A count that keeps rising across a quiet period is the leak,
/// read off a number instead of inferred from an OOM. Additive: every field is new, none replaces
/// an existing one.
/// </para>
/// </summary>
internal static class HealthResources
{
    public static object Snapshot(
        IEnumerable<SessionManagerInstance> sessionManagers,
        OperationStore operations,
        int fileWatches,
        int dbClients,
        int trackedExecutions)
    {
        long historyBytes = 0;
        long historyEntries = 0;
        foreach (var sm in sessionManagers)
        {
            historyBytes += sm.Console.HistoryBytes;
            historyEntries += sm.Console.HistoryCount;
        }

        return new
        {
            consoleHistoryBytes = historyBytes,
            consoleHistoryEntries = historyEntries,
            consoleHistoryBudgetBytes = ConsoleHistoryBudget.MaxBytes,
            fileWatches,
            dbClients,
            operations = operations.Count,
            runningOperations = operations.RunningCount,
            trackedExecutions,
        };
    }

    /// <summary>
    /// The <c>memory</c> object of <c>health</c>: what the runtime says this process holds.
    ///
    /// <para>
    /// A deployed daemon measured 176 MB RSS idle, of which the managed heap was a minority —
    /// glibc arenas, GC regions that were never compacted back, and JIT code made up the rest.
    /// <c>heapSizeBytes</c> against <c>workingSetBytes</c> separates "managed objects are leaking"
    /// from "the process is holding memory it no longer uses", which call for opposite fixes;
    /// <c>fragmentedBytes</c> is what a compacting collection (<see cref="MemoryTrim"/>) could give
    /// back, and <c>liveHosts</c> counts the PowerShell runspaces (tens of MB each). Every value is
    /// read without forcing a collection, so asking is free.
    /// </para>
    /// </summary>
    public static object Memory()
    {
        var info = GC.GetGCMemoryInfo();
        return new
        {
            workingSetBytes = Environment.WorkingSet,
            totalManagedBytes = GC.GetTotalMemory(forceFullCollection: false),
            heapSizeBytes = info.HeapSizeBytes,
            committedBytes = info.TotalCommittedBytes,
            fragmentedBytes = info.FragmentedBytes,
            promotedBytes = info.PromotedBytes,
            gen2Collections = GC.CollectionCount(2),
            liveHosts = BeagleTerm.PowerShell.PowerShellActivity.LiveHosts,
            trims = MemoryTrim.Completed,
        };
    }
}
