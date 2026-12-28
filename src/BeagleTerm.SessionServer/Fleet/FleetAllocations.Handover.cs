using System.Collections.Concurrent;
using BeagleTerm.SessionServer.LiveUpgrade;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// An agent terminal's slot across a live upgrade (docs/design/live-upgrade.md §4). A slot is a tman hold this
/// daemon owns (<c>--pid</c> is its own pid). Where the machine's tman can hand a hold to another pid
/// (<c>tman hold transfer</c>, <see cref="TmanCaps.HoldTransfer"/>) and the adopter said it claims handed slots
/// (<see cref="HandoverManifest.SlotTransfer"/>), the donor moves each handed terminal's booking to the adopter's pid
/// once it serves, and the adopter claims it: the booking never leaves tman's queue, so no waiter takes the slot
/// in between. Otherwise the donor gives the slot back and the adopter books it again, as work that is already
/// running, once the donor has gone — which left that gap, and is now only the fallback for an older tman or peer.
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
        // Given back while its agent rests: the successor books it when the agent goes on.
        if (hold is null) return _resting.TryGetValue(processId, out var rest) ? rest.Slot with { Resting = true } : null;
        // the booking itself, when it is one tman can hand on: an admitted --wait hold with a tman id
        var movable = hold is { State: "held", Detached: true, TmanId: { } t } && TmanExec.IsPlainWord(t);
        return new HandedAgentSlot(hold.Spec.Program ?? hold.Spec.AgentLabel ?? "agent", hold.Spec.AgentLabel, hold.Spec.Parent,
            movable ? hold.TmanId : null, movable ? hold.Label : null, Origin: hold.Spec.Origin);
    }

    /// <summary>
    /// The donor, once its successor (<paramref name="adopterPid"/>) serves and before it lets go of the terminals:
    /// hands each booking the manifest named (<paramref name="tmanIds"/>) to the successor in tman. One it did not name, made
    /// or admitted since, is unknown to the successor: moved, it would stand booked for nobody. A booking that does not move (no tman
    /// support, a hold a <c>tman hold</c> process keeps, a failed transfer) stays here, and
    /// <see cref="ReleaseHandedOver"/> gives it back as before. Returns how many moved.
    /// </summary>
    internal async Task<int> TransferHandedOverAsync(IEnumerable<string> tmanIds, int adopterPid, CancellationToken ct)
    {
        var ids = tmanIds.ToHashSet(StringComparer.Ordinal);
        var moving = Holds.List().Where(h => h is { BoundProcessId: not null, TmanId: { } t, Spec.Kind: "agent" } && ids.Contains(t)).ToList();
        if (moving.Count == 0) return 0;
        var moved = await Task.WhenAll(moving.Select(h => Holds.TransferAwayAsync(h.Id, adopterPid, ct))).ConfigureAwait(false);
        var count = moved.Count(m => m);
        if (count > 0)
        {
            ServerLog.Log($"fleet: handed {count} agent slot(s) to pid {adopterPid} (live upgrade)");
            MarkDirty();
        }
        return count;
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
            ForgetRest(id);
            foreach (var hold in Holds.List().Where(h => h.BoundProcessId == id))
                Holds.Release(hold.Id, "handed-over");
        }
        MarkDirty();
    }

    /// <summary>
    /// The adopter: once <paramref name="donorPid"/> has exited or <see cref="DonorExitWait"/> has passed, takes a
    /// slot for each handed agent terminal. A slot whose booking the donor handed on (<see cref="HandedAgentSlot.TmanId"/>)
    /// is claimed as it stands (<see cref="FleetHolds.ClaimHandedAsync"/>); one that is gone — the donor gave it
    /// back, an older tman or donor — is booked again, <c>--running</c> where tman has it: the agent is running, so
    /// the booking must not wait behind the cores and memory budget (the slot budget still binds). A terminal that
    /// has ended by then (<paramref name="stillRunning"/>) is not booked, and a booking handed for it is given back.
    /// Returns the booking task (for tests; the caller does not wait).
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
            foreach (var (id, handed) in slots)
            {
                var pending = _slotsToBook.TryRemove(id, out var slot);
                if (pending && stillRunning(id))
                {
                    if (slot!.Resting)
                    {
                        AdoptAtRest(id, slot);
                        continue;
                    }
                    if (!await ClaimHandedAsync(id, slot!, stillRunning).ConfigureAwait(false)) BookRunning(id, slot!, stillRunning, "a live upgrade");
                }
                else if (handed.TmanId is not null && Holds.List().All(h => h.BoundProcessId != id))
                {
                    // Ended before its slot was taken: a booking the donor handed us for it goes back.
                    if (await Holds.ClaimHandedAsync(AdoptedSpec(handed), handed.TmanId, handed.HoldLabel ?? "", CancellationToken.None)
                            .ConfigureAwait(false) is { } orphan)
                        Holds.Release(orphan.Id, "holder-exited");
                }
            }
        });
    }

    private ReserveSpec AdoptedSpec(HandedAgentSlot slot) =>
        new(LocalMachine, AgentsQueue, "agent", Slots: 1, Program: slot.Program, AgentLabel: slot.AgentLabel ?? slot.Program,
            Parent: slot.Parent, Reason: "agent terminal (running already)", Running: true, Origin: slot.Origin);

    /// <summary>Claims the booking the donor handed on for <paramref name="processId"/>; false when there is none to claim.</summary>
    private async Task<bool> ClaimHandedAsync(string processId, HandedAgentSlot slot, Func<string, bool> stillRunning)
    {
        if (slot.TmanId is not { } tmanId || slot.HoldLabel is not { } label) return false;
        if (Holds.List().Any(h => h.BoundProcessId == processId && h.State != "ended")) return true;
        var hold = await Holds.ClaimHandedAsync(AdoptedSpec(slot), tmanId, label, CancellationToken.None).ConfigureAwait(false);
        if (hold is null)
        {
            ServerLog.Log($"fleet: the handed agent slot {tmanId} of terminal {processId[..Math.Min(8, processId.Length)]} is gone; booking it again");
            return false;
        }
        Holds.Bind(hold, processId);
        // Ended between the check above and the bind: its exit found nothing bound, so it is released here.
        if (!stillRunning(processId))
        {
            Holds.Release(hold.Id, "holder-exited");
            return true;
        }
        ServerLog.Log($"fleet: took over agent slot {tmanId} ({hold.Id}) for adopted terminal {processId[..Math.Min(8, processId.Length)]} (live upgrade)");
        MarkDirty();
        return true;
    }

    /// <summary>Books a slot for a terminal whose agent runs already, for the reason <paramref name="after"/> names.</summary>
    private FleetHold? BookRunning(string processId, HandedAgentSlot slot, Func<string, bool> stillRunning, string after)
    {
        // Never a second booking for one terminal.
        if (Holds.List().FirstOrDefault(h => h.BoundProcessId == processId && h.State != "ended") is { } booked) return booked;
        var (hold, error) = Holds.Start(AdoptedSpec(slot));
        if (hold is null)
        {
            ServerLog.Log($"fleet: the agent slot of terminal {Short(processId)} was not booked after {after} ({error})");
            return null;
        }
        Holds.Bind(hold, processId);
        // Ended between the check above and the bind: its exit found nothing bound, so it is released here.
        if (!stillRunning(processId))
        {
            Holds.Release(hold.Id, "holder-exited");
            return null;
        }
        ServerLog.Log($"fleet: booked agent slot {hold.Id} for terminal {Short(processId)} after {after}");
        MarkDirty();
        return hold;
    }

    /// <summary>An adopted terminal that ended before its slot was booked is not booked.</summary>
    private void ForgetSlotToBook(string processId) => _slotsToBook.TryRemove(processId, out _);
}
