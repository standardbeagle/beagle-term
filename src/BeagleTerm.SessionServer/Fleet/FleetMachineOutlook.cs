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
        From(allocations.Snapshot(), allocations.Machines.ToDictionary(m => m.Name, m => m.Maintenance, StringComparer.OrdinalIgnoreCase),
            (time ?? TimeProvider.System).GetUtcNow());

    /// <summary>Null when the only machine is this one and nothing schedules on it: then what it measures of itself says more.</summary>
    internal static MachineOutlookReading? From(FleetSnapshotWire snap, IReadOnlyDictionary<string, IReadOnlyList<FleetWindow>> maintenance, DateTimeOffset now)
    {
        if (snap.Machines.Count == 0 || snap.Machines is [{ State: "no-tman" or "unknown", Reach: "local" }]) return null;
        var runs = snap.Allocations.Where(IsRun).ToLookup(a => a.Machine, StringComparer.OrdinalIgnoreCase);
        var machines = snap.Machines.Select(m =>
        {
            var state = m.State switch { "ok" => OutlookMachineStates.Ok, "stale" or "unreachable" or "asleep" => OutlookMachineStates.Away, _ => OutlookMachineStates.Unknown };
            var here = runs[m.Name].ToList();
            var ids = here.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            // A run inside another uses that one's booking.
            here.RemoveAll(a => a.TmanParentId is { } parent && ids.Contains(parent));
            var listed = here.Select(a => Run(a, state == OutlookMachineStates.Ok))
                .OrderBy(r => r.State == "running" ? 0 : 1).ThenBy(r => r.Place ?? int.MaxValue)
                .ThenBy(r => r.ExpectedEndAt ?? long.MaxValue).ThenBy(r => r.StartedAt ?? r.QueuedAt).ThenBy(r => r.Id, StringComparer.Ordinal)
                .ToList();
            var (cores, mem) = state == OutlookMachineStates.Ok ? Free(m) : (null, null);
            return new OutlookMachine(m.Name, state, m.Error ?? m.NoCoresWhy, state == OutlookMachineStates.Ok ? m.PolledAt : m.AnsweredAt,
                m.Capacity?.Cores, m.Capacity?.MemMb, cores, mem, listed.Take(MaxRuns).ToList(), listed.Count,
                (maintenance.GetValueOrDefault(m.Name) ?? []).SelectMany(w => w.Next(now, Ahead).Select(t =>
                        new OutlookMaintenance(t.From.ToUnixTimeMilliseconds(), t.Until.ToUnixTimeMilliseconds(), w.What)))
                    .OrderBy(w => w.From).ToList());
        }).ToList();
        var text = snap.InventoryProblem ?? (snap.AllocationsOmitted is { } n ? $"{n} more runs are not listed" : null);
        return new MachineOutlookReading(machines, text);
    }

    /// <summary>What takes a machine's room for a time: not a service, nor an agent's place in the agents line.</summary>
    private static bool IsRun(FleetAllocationWire a) =>
        !a.Service && a.Kind is not ("agent" or "subagent") && a.Queue != FleetAllocations.AgentsQueue;

    private static OutlookRun Run(FleetAllocationWire a, bool current)
    {
        var waiting = a.State is "waiting" or "queued";
        return new OutlookRun(a.Id, waiting ? "waiting" : "running",
            a.Name ?? a.Program ?? a.Reason ?? (a.Source == "lease" ? "reserved" : a.Kind), a.Kind,
            a.Origin?.Project ?? a.Repo,
            a.Origin is { ProcessId: not null } o ? new OutlookTerminal(o.Host, o.ProcessId, o.Name ?? o.Agent) : null,
            a.Cores, a.MemMb, a.QueuedAt, waiting ? null : a.AdmittedAt,
            waiting && current ? a.EstimatedStartAt : null, !waiting && current ? a.EstimatedEndAt : null,
            a.PredictedRuns, waiting ? a.Position : null, a.Priority, waiting ? a.WaitingOn ?? a.WaitReason : null,
            waiting && a.Reserved == true ? true : null, waiting && a.Reserved == true ? a.ReservedUntil : null);
    }

    /// <summary>What a new run could have: measured where the machine's tman admits by measure, else what is not booked.</summary>
    private static (double? Cores, long? MemMb) Free(FleetMachineWire m)
    {
        if (m.Queues.FirstOrDefault(q => q.Name != FleetAllocations.AgentsQueue) is not { } queue) return (null, null);
        var (cores, mem) = queue.Measured is { Mode: "on", FreeCores: { } c, FreeMemMb: { } mb } ? (c, mb) : (queue.Free.Cores, queue.Free.MemMb);
        return (Math.Max(0, cores), Math.Max(0, mem));
    }
}
