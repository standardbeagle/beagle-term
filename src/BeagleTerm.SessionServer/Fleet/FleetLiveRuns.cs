namespace BeagleTerm.SessionServer.Fleet;

/// <summary>Runs per group (<see cref="FleetLiveRuns.Groups"/>): what a host's dock line counts.</summary>
internal sealed record FleetRunCountsWire(int Build = 0, int Test = 0, int Ci = 0, int Other = 0)
{
    public int Total => Build + Test + Ci + Other;

    public FleetRunCountsWire Add(string group) => group switch
    {
        "build" => this with { Build = Build + 1 },
        "test" => this with { Test = Test + 1 },
        "ci" => this with { Ci = Ci + 1 },
        _ => this with { Other = Other + 1 },
    };
}

/// <summary>
/// A host's work right now (the dock's FLEET line): its running and waiting runs by group, when the
/// oldest waiter started waiting, and <c>attention</c> — <c>stalled</c> when any run has waited longer than
/// <c>stalledAfterMinutes</c>, absent otherwise. Absent on a host with no runs at all.
/// </summary>
internal sealed record FleetHostRunsWire(
    FleetRunCountsWire Running, FleetRunCountsWire Waiting, long? OldestWaitSince, string? Attention, int StalledAfterMinutes);

/// <summary>
/// The live half of the fleet's builds, tests and CI (docs/features/fleet-allocation.md, "Runs"): which
/// allocations are runs, what group each belongs to, and when a wait has gone on long enough to be the
/// user's business. The daemon decides all of it — the dock only draws these fields.
/// <para>
/// A run is work: a tman run or hold, or a reservation, of any kind but <c>agent</c>/<c>subagent</c>, outside
/// the <c>agents</c> queue, that is not a service (a dev server never ends and is not a build) and not a lease
/// (a turn on a machine, not a booking of its cores), nor a container's standing hold (<see cref="IsStandingHold"/>).
/// A run inside another run's tree is that run's work, not one more: <c>fleet-run -- tman gate</c> is one test, though
/// tman lists the fleet-run, the gate and the gate's own <c>dotnet test</c>. Groups: <c>build</c>; <c>test</c> (test, lint, e2e,
/// review); <c>ci</c> (kind <c>ci</c>, or a run labelled <c>runner</c>/<c>job</c> by a CI runner); <c>other</c>.
/// </para>
/// <para>
/// A waiting run past <see cref="StalledAfter"/> is <c>stalled</c> in the shared activity vocabulary
/// (lib/utils/activity-state.ts): it has gone quiet, nobody has to answer it, but the user should see it.
/// The decision is made from the snapshot's own clock, so it lands with the next snapshot after the crossing.
/// </para>
/// </summary>
internal static class FleetLiveRuns
{
    public static readonly IReadOnlyList<string> Groups = ["build", "test", "ci", "other"];

    internal const string StalledEnvVar = "BEAGLE_FLEET_WAIT_STALLED_MINUTES";
    internal static readonly TimeSpan DefaultStalledAfter = TimeSpan.FromMinutes(15);

    /// <summary>How long a run may wait before it is <c>stalled</c>: <c>BEAGLE_FLEET_WAIT_STALLED_MINUTES</c> (1-1440), else 15 minutes.</summary>
    public static TimeSpan StalledAfter =>
        int.TryParse(Environment.GetEnvironmentVariable(StalledEnvVar), out var m) && m is >= 1 and <= 1440
            ? TimeSpan.FromMinutes(m) : DefaultStalledAfter;

    /// <summary>The group a kind label (and the CI runner's labels) puts a run in.</summary>
    public static string GroupOfKind(string? kind, IReadOnlyDictionary<string, string>? labels)
    {
        if (kind == "ci" || labels is not null && (labels.ContainsKey("runner") || labels.ContainsKey("job"))) return "ci";
        return kind switch
        {
            "build" => "build",
            "test" or "lint" or "e2e" or "review" => "test",
            _ => "other",
        };
    }

    /// <summary>
    /// A hold booked for a container (<c>kind=container</c>) for as long as it stands: room taken, no work done. Fourteen
    /// supporting containers read as fourteen "other runs" under way that never ended.
    /// </summary>
    public static bool IsStandingHold(bool hold, IReadOnlyDictionary<string, string>? labels) =>
        hold && labels?.GetValueOrDefault("kind") == "container";

    /// <summary>The group of an allocation that is a run, or null when it is not one (see the class remarks).</summary>
    public static string? GroupOf(FleetAllocationWire a)
    {
        if (a.Source == "lease" || a.Service || IsStandingHold(a.Hold, a.Labels)) return null;
        if (a.Kind is "agent" or "subagent" || a.Queue == FleetAllocations.AgentsQueue) return null;
        if (a.State is not ("running" or "held" or "waiting")) return null;
        return GroupOfKind(a.Kind, a.Labels);
    }

    /// <summary>
    /// Marks each run with its group and, when it has waited past <paramref name="stalledAfter"/>, <c>stalled</c>;
    /// and sums them per host (<paramref name="hostOf"/>: machine → host). Returns the annotated allocations
    /// and each host's summary (hosts with no runs are absent).
    /// </summary>
    public static (List<FleetAllocationWire> Allocations, Dictionary<string, FleetHostRunsWire> Hosts) Apply(
        IReadOnlyList<FleetAllocationWire> allocations, Func<string, string?> hostOf, DateTimeOffset now, TimeSpan stalledAfter)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        var stalledMs = (long)stalledAfter.TotalMilliseconds;
        var minutes = (int)Math.Round(stalledAfter.TotalMinutes);
        var result = new List<FleetAllocationWire>(allocations.Count);
        var hosts = new Dictionary<string, FleetHostRunsWire>(StringComparer.OrdinalIgnoreCase);
        // A run under way, by machine: what is nested in one is part of it. (An agent's slot is no run: the work in it counts.)
        var underWay = allocations.Where(a => a.Source == "tman" && a.State != "waiting" && GroupOf(a) is not null)
            .Select(a => (a.Machine, a.Id)).ToHashSet();
        var parents = allocations.Where(a => a.Source == "tman" && a.TmanParentId is not null).GroupBy(a => (a.Machine, a.Id)).ToDictionary(g => g.Key, g => g.First().TmanParentId!);
        bool InsideARun(FleetAllocationWire a)
        {
            // Through what is no run itself (a service a run started): the work inside is still that run's. Bounded, whatever a tman reports.
            var at = a.TmanParentId;
            for (var i = 0; i < 16 && at is not null; i++)
            {
                if (underWay.Contains((a.Machine, at))) return true;
                at = parents.GetValueOrDefault((a.Machine, at));
            }
            return false;
        }
        foreach (var a in allocations)
        {
            var group = a.State != "waiting" && InsideARun(a) ? null : GroupOf(a);
            if (group is null) { result.Add(a); continue; }
            var waiting = a.State == "waiting";
            var stalled = waiting && a.QueuedAt is { } q && nowMs - q >= stalledMs;
            result.Add(a with { Group = group, Attention = stalled ? "stalled" : null });

            if (hostOf(a.Machine) is not { } host) continue;
            var h = hosts.GetValueOrDefault(host) ?? new FleetHostRunsWire(new(), new(), null, null, minutes);
            if (waiting)
            {
                var oldest = a.QueuedAt is { } since && (h.OldestWaitSince is null || since < h.OldestWaitSince) ? since : h.OldestWaitSince;
                h = h with { Waiting = h.Waiting.Add(group), OldestWaitSince = oldest, Attention = stalled ? "stalled" : h.Attention };
            }
            else h = h with { Running = h.Running.Add(group) };
            hosts[host] = h;
        }
        return (result, hosts);
    }
}
