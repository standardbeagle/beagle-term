using BeagleTerm.SessionServer.Provenance;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The fleet's half of provenance (docs/features/provenance.md): the inventory's machines are hosts this daemon
/// can read (the probe runs over each machine's own tman transport — ssh, wsl.exe or this host), and a tman run
/// id names a run — its pid, its runner's pid and its labels, from the machine's last poll. Registered with core's
/// generic <see cref="ProvenanceRpcHandler.RegisterSource"/>; core never names it.
/// </summary>
internal sealed class FleetProvenanceSource(FleetAllocations allocations) : IProvenanceSource
{
    internal const int MinIdPrefix = 6;

    public bool Reads(string host) => Spec(host) is { } spec && !IsWindows(spec) && allocations.Poller(spec.Name) is not null;

    private FleetMachineSpec? Spec(string host) =>
        allocations.Machines.FirstOrDefault(m => string.Equals(m.Name, host, StringComparison.OrdinalIgnoreCase));

    private static bool IsWindows(FleetMachineSpec spec) => string.Equals(spec.Os, "windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Over the machine's own poller (<see cref="FleetMachinePoller.ChainsAsync"/>): a listed run's chains were read by the poll that
    /// listed it, so tracing every run's origin and the over-use check's ancestry start no ssh of their own.
    /// </summary>
    public Task<IReadOnlyList<IReadOnlyList<ProcStep>>?> ReadChainAsync(string host, IReadOnlyList<int> pids, CancellationToken ct) =>
        Spec(host) is not { } spec || IsWindows(spec) || allocations.Poller(spec.Name) is not { } poller
            ? Task.FromResult<IReadOnlyList<IReadOnlyList<ProcStep>>?>(null)
            : poller.ChainsAsync(pids, ct);

    public ProvenanceRun? FindRun(string? host, string runId)
    {
        if (!TmanExec.IsPlainWord(runId)) return null;
        var matches = new List<(string Machine, TmanEntry Run)>();
        foreach (var poller in allocations.Pollers)
        {
            if (host is not null && !string.Equals(poller.Machine, host, StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var run in poller.Last.Runs ?? [])
            {
                if (run.Id == runId) return Of(poller.Machine, run);
                if (runId.Length >= MinIdPrefix && run.Id.StartsWith(runId, StringComparison.OrdinalIgnoreCase)) matches.Add((poller.Machine, run));
            }
        }
        // A prefix names a run only when it names one.
        return matches.Count == 1 ? Of(matches[0].Machine, matches[0].Run) : null;
    }

    private static ProvenanceRun Of(string machine, TmanEntry run)
    {
        var pids = new List<int>();
        if (run.Pid is int p and > 0) pids.Add(p);
        if (run.RunnerPid is int r and > 0 && r != run.Pid) pids.Add(r);
        return new ProvenanceRun(machine, pids, run.Labels);
    }
}
