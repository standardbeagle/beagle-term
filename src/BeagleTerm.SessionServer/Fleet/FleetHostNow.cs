namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// How busy a whole machine's processors are now, Windows and WSL together (<see cref="FleetTotalWire"/>), of all its cores.
/// <c>state</c> is <c>measured</c> with the figures, or <c>unknown</c> with only a <c>reason</c>: a reading that is old, or of one
/// side alone, is not what the machine does now. For the fleet: the sum over the machines that count and are measured, <c>at</c> the
/// oldest of their readings, and <c>reason</c> the machines that are missing from it.
/// </summary>
internal sealed record FleetBusyWire(string State, double? Cores = null, double? CapacityCores = null, double? Share = null, long? At = null, string? Reason = null)
{
    public static FleetBusyWire Measured(double cores, double capacity, long? at, string? reason = null) =>
        new("measured", Math.Round(cores, 2), capacity, Math.Round(cores / capacity, 4), at, reason);

    public static FleetBusyWire Unknown(string reason, long? at = null) => new("unknown", At: at, Reason: reason);
}

/// <summary>A run that had not ended at <paramref name="At"/>. <paramref name="CpuSeconds"/> is null when tman cannot see what the work uses.</summary>
internal sealed record FleetRunUnderWay(string Machine, string Id, double? CpuSeconds, DateTimeOffset? Since, DateTimeOffset At)
{
    /// <summary>The CPU it used after <paramref name="from"/>, taken as spread evenly over the time it has run.</summary>
    public double UsedSince(DateTimeOffset from)
    {
        if (CpuSeconds is not { } cpu || At <= from) return 0;
        return Since is { } since && since < from ? cpu * ((At - from) / (At - since)) : cpu;
    }
}

/// <summary>One physical machine as <c>fleet.stats</c> needs it: what it does now, and whether it belongs in the fleet's share.</summary>
/// <param name="TakesNoWork">Why it may take no work, whatever day it is; null when it may.</param>
/// <param name="NoAnswer">Why it cannot take any now: none of its sides answers. Null when one does.</param>
internal sealed record FleetHostNow(string Host, IReadOnlyList<string> Machines, double? Cores, string? TakesNoWork, string? NoAnswer,
    FleetBusyWire Busy, IReadOnlyList<FleetRunUnderWay> UnderWay)
{
    public static IReadOnlyList<FleetHostNow> Of(IEnumerable<(FleetMachineSpec Spec, MachinePoll Poll)> machines, DateTimeOffset now) =>
        machines.GroupBy(m => m.Spec.Host, StringComparer.OrdinalIgnoreCase).Select(g =>
        {
            var members = g.ToList();
            var cores = FleetPairs.CoresOf(members);
            return new FleetHostNow(g.Key, members.Select(m => m.Spec.Name).ToList(), cores, TakesNoWorkOf(members), NoAnswerOf(members),
                BusyOf(FleetPairs.WholeMachine(members, now), cores, now), members.SelectMany(m => UnderWayOf(m.Spec.Name, m.Poll)).ToList());
        }).ToList();

    private static string? TakesNoWorkOf(IReadOnlyList<(FleetMachineSpec Spec, MachinePoll Poll)> members) =>
        members.Any(m => m.Spec.Role is not ("hub" or "dev")) ? null
        : members.Any(m => m.Spec.Role == "hub") ? "the hub: it runs the agents, not their builds and tests"
        : "a person's own machine, not a runner";

    private static string? NoAnswerOf(IReadOnlyList<(FleetMachineSpec Spec, MachinePoll Poll)> members)
    {
        if (members.Any(m => m.Poll.State is "ok" or "stale")) return null;
        var poll = members[0].Poll;
        return poll.State switch
        {
            "asleep" or "no-tman" when poll.Error is { } why => why,
            "unknown" => "not asked yet",
            _ => "does not answer" + (poll.Error is { } error ? ": " + error : ""),
        };
    }

    private static FleetBusyWire BusyOf(FleetTotalWire whole, double? cores, DateTimeOffset now)
    {
        if (whole.State == "partial") return FleetBusyWire.Unknown($"{string.Join(", ", whole.Missing ?? [])} could not be measured", whole.At);
        if (whole.Cores is not { } used || cores is not > 0) return FleetBusyWire.Unknown(whole.Source);
        var old = whole.State != "measured" || whole.At is not { } at || now - DateTimeOffset.FromUnixTimeMilliseconds(at) > FleetPairs.StaleAfter;
        return old ? FleetBusyWire.Unknown("its last reading is too old to count", whole.At) : FleetBusyWire.Measured(used, cores.Value, whole.At);
    }

    // The work the history will count once it ends (FleetRunHistory.Counts), a wrapper left out for the run it wraps.
    private static IEnumerable<FleetRunUnderWay> UnderWayOf(string machine, MachinePoll poll)
    {
        if (poll.State is not ("ok" or "stale") || poll.PolledAt is not { } at) return [];
        var live = (poll.Runs ?? poll.Queue?.Queues.SelectMany(q => q.Entries) ?? [])
            .Where(e => e.State is "running" or "held" && FleetRunHistory.Counts(e.Service, e.ParentId is not null, e.Hold, e.Labels, e.Queue))
            .DistinctBy(e => e.Id).ToList();
        var wrappers = live.Select(e => e.WrapperId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return live.Where(e => !wrappers.Contains(e.Id)).Select(e =>
        {
            // A hold is measured by its owner's process, and one for the other side's work by nothing until its caller reports (TmanRunRecord.Measured).
            var seen = !e.Hold || e.Labels.GetValueOrDefault("on") != "peer" && e.CpuSeconds is > 0;
            return new FleetRunUnderWay(machine, e.Id, seen ? e.CpuSeconds : null, e.AdmittedAt, at);
        });
    }
}
