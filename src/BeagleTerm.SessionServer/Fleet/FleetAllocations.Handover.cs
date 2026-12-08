using System.Collections.Concurrent;
using BeagleTerm.SessionServer.LiveUpgrade;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// A terminal's tman bookings across a live upgrade (docs/design/live-upgrade.md §4): its agent slot (a hold bound
/// to it) and the reservations it took itself (holds it is the holder of). A tman hold is owned by this daemon's pid
/// (<c>--pid</c>), so it cannot move with the terminal: the donor gives each handed terminal's bookings back once
/// the successor serves it, and the adopter books them again, as work that is already running, once the donor has
/// gone. Each terminal is booked by exactly one daemon at a time, once. Before this the adopter booked nothing for
/// what it was handed while a donor that stayed alive kept everything booked: on one host the successor's agents
/// took eight holds for five agents beside the donor's five, and the <c>agents</c> queue starved.
/// </summary>
internal sealed partial class FleetAllocations
{
    /// <summary>How long the adopter waits for its donor to exit before it books what it was handed anyway.</summary>
    internal static readonly TimeSpan DonorExitWait = TimeSpan.FromSeconds(30);

    // Process id → the bookings an adopted terminal ran under that this daemon has not booked yet.
    private readonly ConcurrentDictionary<string, IReadOnlyList<HandedSlot>> _slotsToBook = new(StringComparer.Ordinal);

    /// <summary>Test seam: waits for the donor's exit (the real one waits for its pid).</summary>
    internal Func<int, TimeSpan, Task> WaitForDonorExit { get; set; } = LiveUpgradeAdopter.WaitForExitAsync;

    /// <summary>
    /// The bookings <paramref name="processId"/> runs under, for the manifest: those it was handed and this daemon
    /// has not booked yet (a second upgrade before the first adopter booked them — asked FIRST, so a booking in
    /// progress is never missed), else the live ones of this machine. Only this machine's: a booking on another
    /// machine is a remote tman's, reached over this daemon's ssh, and it is not carried. Null for none.
    /// </summary>
    internal List<HandedSlot>? HandoverSlotsOf(string processId)
    {
        if (_slotsToBook.TryGetValue(processId, out var pending)) return pending.ToList();
        var slots = LiveBookingsOf(processId)
            .Select(x => new HandedSlot(x.Hold.Spec.Kind, x.Hold.Spec.Queue, x.Hold.Spec.Cores, x.Hold.Spec.MemMb,
                x.Hold.Spec.Slots, x.Hold.Spec.Program, x.Hold.Spec.AgentLabel, x.Hold.Spec.Parent, x.Hold.Spec.AgentSession,
                x.Bound, x.Bound ? null : x.Hold.Spec.Holder!.Name))
            .ToList();
        return slots.Count > 0 ? slots : null;
    }

    private IEnumerable<(FleetHold Hold, bool Bound)> LiveBookingsOf(string processId) => Holds.List()
        .Where(h => h.State != "ended" && string.Equals(h.Spec.Machine, LocalMachine, StringComparison.OrdinalIgnoreCase))
        .Select(h => (Hold: h, Bound: h.BoundProcessId == processId,
            Held: h.Spec.Holder is { Host: FleetHolder.LocalHost } holder && holder.ProcessId == processId))
        .Where(x => x.Bound || x.Held)
        .Select(x => (x.Hold, x.Bound));

    /// <summary>
    /// The donor, once its successor serves a terminal: that terminal's bookings go back to tman now, not when this
    /// daemon exits, so the successor's booking never stands beside them — even if this daemon does not exit.
    /// </summary>
    internal void ReleaseHandedOver(IEnumerable<string> processIds)
    {
        foreach (var id in processIds)
        {
            _slotsToBook.TryRemove(id, out _);
            foreach (var (hold, _) in LiveBookingsOf(id).ToList()) Holds.Release(hold.Id, "handed-over");
        }
        MarkDirty();
    }

    /// <summary>
    /// The adopter: books the handed terminals' bookings once <paramref name="donorPid"/> has exited (it released
    /// them already; its holds end with it in any case) or <see cref="DonorExitWait"/> has passed. Booked
    /// <c>--running</c> where tman has it: the work is running, so the booking must not wait behind the cores and
    /// memory budget (a slot budget still binds). A booking of the same kind the terminal already holds here is not
    /// taken again; a terminal that has ended by then (<paramref name="stillRunning"/>) is not booked. Never throws:
    /// a booking that cannot be taken is logged, and the terminal runs on as on a host without tman. Returns the
    /// booking task (for tests; the caller does not wait).
    /// </summary>
    internal Task BookAdoptedAsync(IReadOnlyCollection<(string ProcessId, IReadOnlyList<HandedSlot> Slots)> handed, int donorPid,
        Func<string, bool> stillRunning)
    {
        if (handed.Count == 0) return Task.CompletedTask;
        foreach (var (id, slots) in handed) _slotsToBook[id] = slots;
        return Task.Run(async () =>
        {
            try { await WaitForDonorExit(donorPid, DonorExitWait).ConfigureAwait(false); }
            catch (Exception) { /* booked anyway */ }
            try
            {
                // A daemon that has only just started may not have asked its tman what it supports yet.
                if (Poller(LocalMachine) is { } poller && poller.Last.Caps.State == "unknown")
                    await poller.PollOnceAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) { /* Start says why below */ }
            foreach (var (id, _) in handed)
            {
                if (!_slotsToBook.TryRemove(id, out var slots) || !stillRunning(id)) continue;
                foreach (var slot in slots)
                {
                    try { BookAdopted(id, slot, stillRunning); }
                    catch (Exception ex) { ServerLog.Log($"fleet: {slot.Kind} booking of adopted terminal {Short(id)} not taken again: {ex.GetType().Name}"); }
                }
            }
            MarkDirty();
        });
    }

    private void BookAdopted(string processId, HandedSlot slot, Func<string, bool> stillRunning)
    {
        // Never a second booking of one kind for one terminal.
        if (LiveBookingsOf(processId).Any(x => x.Bound == slot.Bound && x.Hold.Spec.Kind == slot.Kind)) return;
        var spec = new ReserveSpec(LocalMachine, slot.Queue, slot.Kind, slot.Cores, slot.MemMb, slot.Slots,
            Reason: "live upgrade", Holder: slot.Bound ? null : new FleetHolder(FleetHolder.LocalHost, processId, slot.HolderName),
            AgentSession: slot.AgentSession, Program: slot.Program, AgentLabel: slot.AgentLabel, Parent: slot.Parent, Running: true);
        var (hold, error) = Holds.Start(spec);
        if (hold is null)
        {
            ServerLog.Log($"fleet: {slot.Kind} booking of adopted terminal {Short(processId)} not taken again ({error})");
            return;
        }
        if (slot.Bound) Holds.Bind(hold, processId);
        // Ended between the check and the booking: its exit found nothing to release, so it is released here.
        if (!stillRunning(processId))
        {
            Holds.Release(hold.Id, "holder-exited");
            return;
        }
        ServerLog.Log($"fleet: {slot.Kind} booking of adopted terminal {Short(processId)} taken again as {hold.Id} (live upgrade)");
    }

    /// <summary>An adopted terminal that ended before its bookings were taken again is not booked.</summary>
    private void ForgetSlotsToBook(string processId) => _slotsToBook.TryRemove(processId, out _);

    private static string Short(string id) => id[..Math.Min(8, id.Length)];
}
