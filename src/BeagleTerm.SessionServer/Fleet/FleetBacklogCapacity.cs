using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The fleet's answer to the backlog's capacity seam (<see cref="IBacklogCapacity"/>, docs/design/backlog/DESIGN.md §4):
/// room is a free agent slot in this host's tman <c>agents</c> queue with nobody already waiting for one (a backlog
/// item never jumps the line of a terminal the user started), or — on a tman that budgets the queue by cores and memory
/// rather than slots — the item's estimate fitting what the queue has free. No tman, or a machine not polled yet, is
/// <c>unknown</c>: the backlog's own running cap decides. A start books the slot exactly as an agent terminal the user
/// starts does (<see cref="FleetAllocations.AdmitAgentAsync"/>), and the hold is bound to the terminal it started.
/// </summary>
internal sealed class FleetBacklogCapacity(FleetAllocations allocations) : IBacklogCapacity
{
    public string Name => "tman";

    public BacklogRoom Check(BacklogItem item)
    {
        var machine = allocations.LocalMachine;
        var poll = allocations.Poller(machine)?.Last;
        if (poll is null || !poll.Caps.HasTman || poll.State != "ok" || poll.Queue is not { } report) return BacklogRoom.Unlimited;
        return report.Queue(FleetAllocations.AgentsQueue) is { } q ? RoomIn(q, machine, item, FleetAllocations.GateEnabled) : BacklogRoom.Unlimited;
    }

    /// <param name="books">A start takes a slot there. Without that the queue never sees the backlog's agents, so what it has free says nothing of
    /// how many more may start; neither does a queue without slots for an item that names no cores or memory.</param>
    internal static BacklogRoom RoomIn(TmanQueue q, string machine, BacklogItem item, bool books)
    {
        if (q.ExclusiveHeld) return new BacklogRoom(BacklogRoom.Full, $"{machine}'s agents queue is held exclusively");
        if (q.WaitingCount > 0)
            return new BacklogRoom(BacklogRoom.Full, $"{q.WaitingCount} agent{(q.WaitingCount == 1 ? "" : "s")} already waiting for a slot on {machine}");
        if (q.Budget.Slots is { } budget)
        {
            var free = q.Free.Slots ?? (q.Booked.Slots is { } booked ? budget - booked : (int?)null);
            if (free is { } f && f < 1)
                return new BacklogRoom(BacklogRoom.Full, $"{budget - f} of {budget} agent slots busy on {machine}");
            return !books ? BacklogRoom.Unlimited : new BacklogRoom(BacklogRoom.Free, free is { } left ? $"{left} of {budget} agent slots free on {machine}" : null);
        }
        var cores = item.Estimate?.Cores ?? 0;
        var mem = item.Estimate?.MemMb ?? 0;
        if (cores > q.Free.Cores + 1e-9 || mem > q.Free.MemMb)
            return new BacklogRoom(BacklogRoom.Full, $"{q.Free.Cores:0.#} cores and {q.Free.MemMb / 1024.0:0.#} GB free on {machine}");
        return books && (cores > 0 || mem > 0) ? new BacklogRoom(BacklogRoom.Free, null) : BacklogRoom.Unlimited;
    }

    public async Task<IBacklogGrant?> AcquireAsync(BacklogItem item, CancellationToken ct)
    {
        var outcome = await allocations.AdmitAgentAsync(item.Agent ?? BacklogAgents.Claude, BacklogNames.TerminalName(item), parent: null, holder: null,
            onWaiting: null, ct).ConfigureAwait(false);
        if (!outcome.Start) throw new OperationCanceledException("the agent slot wait ended: " + (outcome.Why ?? outcome.Refusal));
        return outcome.Hold is { } hold ? new Grant(allocations, hold) : null;
    }

    private sealed class Grant(FleetAllocations allocations, FleetHold hold) : IBacklogGrant
    {
        public void Bind(string processId) => allocations.Holds.Bind(hold, processId);
        public void Release(string why) => allocations.Holds.Release(hold.Id, why);
    }
}
