using System.Collections.Concurrent;
using BeagleTerm.SessionServer.LiveUpgrade;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// An agent terminal's slot across a live upgrade (docs/design/live-upgrade.md §4). A slot is a tman hold this
/// daemon owns (<c>--pid</c> is its own pid), so it cannot move with the terminal: the donor gives each handed
/// terminal's slot back, and the adopter books it again, as work that is already running, once the donor has gone.
/// The terminal is booked by exactly one daemon at a time. Before this the adopter booked nothing for the agents it
/// was handed, and a donor that stayed alive kept theirs booked: on one host the successor's restarted agents took
/// eight holds for five agents while the donor's five stayed booked, and the <c>agents</c> queue starved.
/// </summary>
internal sealed partial class FleetAllocations
{
    /// <summary>How long the adopter waits for its donor to exit before it books the slots it was handed anyway.</summary>
    internal static readonly TimeSpan DonorExitWait = TimeSpan.FromSeconds(30);

    // Process id → the slot an adopted terminal ran under that this daemon has not booked yet.
    private readonly ConcurrentDictionary<string, HandedAgentSlot> _slotsToBook = new(StringComparer.Ordinal);

    /// <summary>Test seam: waits for the donor's exit (the real one waits for its pid).</summary>
    internal Func<int, TimeSpan, Task> WaitForDonorExit { get; set; } = LiveUpgradeAdopter.WaitForExitAsync;

    /// <summary>
    /// The agent slot <paramref name="processId"/> runs under, for the manifest: the one this daemon booked for it,
    /// else one it was handed and has not booked yet (a second upgrade before the first adopter booked it). Null for
    /// a terminal that holds no slot (no tman here, an agent the gate let start without one, not an agent).
    /// </summary>
    internal HandedAgentSlot? AgentSlotFor(string processId)
    {
        if (_slotsToBook.TryGetValue(processId, out var pending)) return pending;
        var hold = Holds.List().FirstOrDefault(h => h.BoundProcessId == processId && h.State != "ended" && h.Spec.Kind == "agent");
        return hold is null ? null : new HandedAgentSlot(hold.Spec.Program ?? hold.Spec.AgentLabel ?? "agent", hold.Spec.AgentLabel, hold.Spec.Parent);
    }

    /// <summary>
    /// The donor, once its successor serves: the slots of the terminals it handed over go back to tman now, not
    /// when this daemon exits, so the successor's booking never stands beside them.
    /// </summary>
    internal void ReleaseHandedOver(IEnumerable<string> processIds)
    {
        foreach (var id in processIds)
        {
            _slotsToBook.TryRemove(id, out _);
            foreach (var hold in Holds.List().Where(h => h.BoundProcessId == id))
                Holds.Release(hold.Id, "handed-over");
        }
        MarkDirty();
    }

    /// <summary>
    /// The adopter: books a slot for each handed agent terminal once <paramref name="donorPid"/> has exited (its
    /// holds end with it, and it released them already) or <see cref="DonorExitWait"/> has passed. Booked
    /// <c>--running</c> where tman has it: the agent is running, so the booking must not wait behind the cores and
    /// memory budget (the slot budget still binds). A terminal that has ended by then (<paramref name="stillRunning"/>) is
    /// not booked. Returns the booking task (for tests; the caller does not wait).
    /// </summary>
    internal Task BookAdoptedSlotsAsync(IReadOnlyCollection<(string ProcessId, HandedAgentSlot Slot)> slots, int donorPid,
        Func<string, bool> stillRunning)
    {
        if (slots.Count == 0) return Task.CompletedTask;
        foreach (var (id, slot) in slots) _slotsToBook[id] = slot;
        return Task.Run(async () =>
        {
            try { await WaitForDonorExit(donorPid, DonorExitWait).ConfigureAwait(false); }
            catch (Exception) { /* booked anyway */ }
            if (!GateEnabled || Poller(LocalMachine) is not { } poller) return;
            // A daemon that has only just started may not have asked its tman what it supports yet.
            if (poller.Last.Caps.State == "unknown")
            {
                try { await poller.PollOnceAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* Start says why below */ }
            }
            foreach (var (id, _) in slots)
            {
                if (_slotsToBook.TryRemove(id, out var slot) && stillRunning(id)) BookAdopted(id, slot, stillRunning);
            }
        });
    }

    private void BookAdopted(string processId, HandedAgentSlot slot, Func<string, bool> stillRunning)
    {
        // Never a second booking for one terminal.
        if (Holds.List().Any(h => h.BoundProcessId == processId && h.State != "ended")) return;
        var spec = new ReserveSpec(LocalMachine, AgentsQueue, "agent", Slots: 1, Program: slot.Program,
            AgentLabel: slot.AgentLabel ?? slot.Program, Parent: slot.Parent, Reason: "agent terminal (live upgrade)", Running: true);
        var (hold, error) = Holds.Start(spec);
        if (hold is null)
        {
            ServerLog.Log($"fleet: the agent slot of adopted terminal {processId[..Math.Min(8, processId.Length)]} was not booked ({error})");
            return;
        }
        Holds.Bind(hold, processId);
        // Ended between the check above and the bind: its exit found nothing bound, so it is released here.
        if (!stillRunning(processId))
        {
            Holds.Release(hold.Id, "holder-exited");
            return;
        }
        ServerLog.Log($"fleet: booked agent slot {hold.Id} for adopted terminal {processId[..Math.Min(8, processId.Length)]} (live upgrade)");
        MarkDirty();
    }

    /// <summary>An adopted terminal that ended before its slot was booked is not booked.</summary>
    private void ForgetSlotToBook(string processId) => _slotsToBook.TryRemove(processId, out _);
}
