using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.MachineOutlook;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>A weekly (or, without a day, daily) time a machine is taken for maintenance, as the inventory gives it.</summary>
internal sealed record FleetWindow(DayOfWeek? Day, TimeOnly At, int Minutes, string? What, TimeZoneInfo Zone)
{
    /// <summary>The window's times that end after <paramref name="now"/> and start within <paramref name="ahead"/>.</summary>
    public IEnumerable<(DateTimeOffset From, DateTimeOffset Until)> Next(DateTimeOffset now, TimeSpan ahead)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Zone).DateTime);
        for (var date = today.AddDays(-1); ; date = date.AddDays(1))
        {
            var local = date.ToDateTime(At);
            if (Zone.IsInvalidTime(local)) local = local.AddHours(1); // the hour the clocks skip
            var from = new DateTimeOffset(local, Zone.GetUtcOffset(local));
            if (from > now + ahead) yield break;
            if ((Day is null || Day == date.DayOfWeek) && from.AddMinutes(Minutes) > now) yield return (from, from.AddMinutes(Minutes));
        }
    }
}

/// <summary>
/// The fleet as <c>machines.outlook</c> shows it: every machine of the inventory with its runs, from the snapshot the
/// pollers keep. A machine that does not answer keeps its last known runs, without the times expected of them.
/// </summary>
internal sealed class FleetMachineOutlook(FleetAllocations allocations, TimeProvider? time = null) : IMachineOutlookSource
{
    internal const int MaxRuns = 200;
    internal static readonly TimeSpan Ahead = TimeSpan.FromDays(7);

    public MachineOutlookReading? Read() =>
        From(allocations.Snapshot(), allocations.Machines.ToDictionary(m => m.Name, StringComparer.OrdinalIgnoreCase),
            (time ?? TimeProvider.System).GetUtcNow());

    /// <summary>Null when the only machine is this one and nothing schedules on it: then what it measures of itself says more.</summary>
    internal static MachineOutlookReading? From(FleetSnapshotWire snap, IReadOnlyDictionary<string, FleetMachineSpec> specs, DateTimeOffset now)
    {
        var runs = snap.Allocations.Where(IsRun).ToLookup(a => a.Machine, StringComparer.OrdinalIgnoreCase);
        var noBasis = FleetEstimates.QueuesWithoutBasis(snap.Allocations, now);
        if (snap.Machines.Count == 0
            || snap.Machines is [{ Reach: "local" } only] && (only.State is "no-tman" or "unknown" || WorkQueue(only) is null && !runs.Contains(only.Name))) return null;
        var machines = snap.Machines.Select(m =>
        {
            var state = m.State switch { "ok" => OutlookMachineStates.Ok, "stale" or "unreachable" or "asleep" => OutlookMachineStates.Away, _ => OutlookMachineStates.Unknown };
            var here = runs[m.Name].ToList();
            var ids = here.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            // A run inside another uses that one's booking.
            here.RemoveAll(a => a.TmanParentId is { } parent && ids.Contains(parent));
            var listed = here.Select(a => Run(a, state == OutlookMachineStates.Ok, !noBasis.Contains((a.Machine, a.Queue)), now))
                .OrderBy(r => r.State switch { OutlookRunStates.Running => 0, OutlookRunStates.Held => 1, _ => 2 }).ThenBy(r => r.Place ?? int.MaxValue)
                .ThenBy(r => r.ExpectedEndAt ?? long.MaxValue).ThenBy(r => r.StartedAt ?? r.QueuedAt).ThenBy(r => r.Id, StringComparer.Ordinal)
                .ToList();
            var (cores, mem, full) = state == OutlookMachineStates.Ok ? Free(m) : (null, null, null);
            var spec = specs.GetValueOrDefault(m.Name);
            return new OutlookMachine(m.Name, state, Join(WhyAway(m) ?? m.Error ?? m.NoCoresWhy, full, spec?.MaintenanceProblem), state == OutlookMachineStates.Ok ? m.PolledAt : m.AnsweredAt,
                m.Capacity?.Cores, m.Capacity?.MemMb, cores, mem, listed.Take(MaxRuns).ToList(), listed.Count,
                (spec?.Maintenance ?? []).SelectMany(w => w.Next(now, Ahead).Select(t =>
                        new OutlookMaintenance(t.From.ToUnixTimeMilliseconds(), t.Until.ToUnixTimeMilliseconds(), w.What)))
                    .OrderBy(w => w.From).ToList(), m.Host, m.Os);
        }).ToList();
        var text = Join(snap.InventoryProblem, snap.AllocationsOmitted is { } n ? $"{n} more runs are not listed" : null);
        return new MachineOutlookReading(machines, text);
    }

    /// <summary>
    /// In words for the user: what ssh said of it names addresses and says no more than that it is off. One that nobody here can ask, which was never
    /// polled, keeps its own reason.
    /// </summary>
    private static string? WhyAway(FleetMachineWire m) => m.State switch
    {
        "unreachable" when m.PolledAt is null => null,
        "unreachable" or "stale" when m.Answers == true => "It is on, but what it does could not be read",
        "unreachable" or "asleep" => "Off",
        "stale" => "Does not answer now",
        _ => null,
    };

    private static string? Join(params string?[] texts) => string.Join("; ", texts.Where(t => !string.IsNullOrEmpty(t))) is { Length: > 0 } text ? text : null;

    /// <summary>What takes a machine's room for a time: not what has ended, a service, nor an agent's place in the agents line.</summary>
    private static bool IsRun(FleetAllocationWire a) =>
        a.State != "exited" && !a.Service && a.Kind is not ("agent" or "subagent") && a.Queue != FleetAllocations.AgentsQueue;

    private static long? Usual(FleetAllocationWire a) =>
        a.PredictedRuns >= FleetEstimates.MinRuns && a.PredictedWallSeconds is { } wall ? (long)Math.Round(wall) : null;

    /// <summary>Its history still says when it ends (<see cref="FleetEstimates"/>).</summary>
    private static bool HasEnd(FleetAllocationWire a, DateTimeOffset now) => FleetEstimates.UsualEndOf(a) > now.ToUnixTimeMilliseconds();

    /// <summary>The name fleet-run was given for it, without its run number. fleet-run starts every run through <c>env</c>, so the program says nothing.</summary>
    private static string? GivenName(FleetAllocationWire a) => a.Labels.GetValueOrDefault("size.family") is { Length: > 0 } name ? name : null;

    /// <param name="aheadHasEnds">Every run its queue has under way has an end; without that, an older tman's start is a guess too.</param>
    private static OutlookRun Run(FleetAllocationWire a, bool current, bool aheadHasEnds, DateTimeOffset now)
    {
        var waiting = a.State is "waiting" or "queued";
        // A lease or a reservation takes the room without running anything, until it is released.
        var held = !waiting && (a.Hold || a.State == "held");
        var usual = Usual(a);
        var start = !waiting || !current ? null
            : a.StartsNow ? now.ToUnixTimeMilliseconds() / 60_000 * 60_000
            : a.SaysStart || aheadHasEnds ? a.EstimatedStartAt : null;
        var end = waiting ? start + usual * 1000 : current && !held && HasEnd(a, now) ? a.EstimatedEndAt : null;
        return new OutlookRun(a.Id, waiting ? OutlookRunStates.Waiting : held ? OutlookRunStates.Held : OutlookRunStates.Running,
            a.Name ?? GivenName(a) ?? a.Program ?? a.Reason ?? (a.Source == "lease" ? "reserved" : a.Kind), a.Kind,
            a.Origin?.Project ?? (a.RepoIsFolder == true ? null : a.Repo),   // a folder is not a project
            a.Origin is { ProcessId: not null } o ? new OutlookTerminal(o.Host, o.ProcessId, o.Name ?? o.Agent) : null,
            a.Cores, a.MemMb, a.QueuedAt, waiting ? null : a.AdmittedAt,
            start, end, usual, a.PredictedRuns, waiting ? a.Position : null, a.Priority, waiting ? a.WaitingOn ?? a.WaitReason : null,
            waiting && a.Reserved == true ? true : null, waiting && a.Reserved == true ? a.ReservedUntil : null);
    }

    private static FleetQueueWire? WorkQueue(FleetMachineWire m) => m.Queues.FirstOrDefault(q => q.Name != FleetAllocations.AgentsQueue);

    /// <summary>
    /// What a new run could have: measured where the machine's tman admits by measure, else what is not booked. Nothing,
    /// with the reason, while it lets no run in.
    /// </summary>
    private static (double? Cores, long? MemMb, string? Full) Free(FleetMachineWire m)
    {
        if (WorkQueue(m) is not { } queue) return (null, null, null);
        if (queue.ExclusiveHeld) return (0, 0, "a run holds the machine alone");
        if (queue.Measured is { Mode: "on", Closed: { } closed }) return (0, 0, "it lets no new run in: " + closed);
        var (cores, mem) = queue.Measured is { Mode: "on", FreeCores: { } c, FreeMemMb: { } mb } ? (c, mb) : (queue.Free.Cores, queue.Free.MemMb);
        return (Math.Max(0, cores), Math.Max(0, mem), null);
    }
}
