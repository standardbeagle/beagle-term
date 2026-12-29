using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// An agent terminal's slot while its agent rests (docs/features/fleet-allocation.md, "A resting agent books nothing"). A
/// slot counts work that uses this host, by the rule the backlog has for its own count (<see cref="BacklogSlot"/>, DESIGN.md
/// §5.2). Before this the booking in tman lasted as long as the terminal: agents that had finished days ago filled the
/// <c>agents</c> queue, and nothing could start although the backlog counted none running.
/// Every agent terminal is looked at, whoever started it: one whose backlog item was cleared holds a booking just the same.
/// </summary>
internal sealed partial class FleetAllocations
{
    internal static readonly TimeSpan RestEvery = TimeSpan.FromSeconds(15);

    /// <summary>How long after a booking that came to nothing the next is tried.</summary>
    internal static readonly TimeSpan RebookEvery = TimeSpan.FromMinutes(1);

    /// <summary>A slot given back at rest, and the booking made for it since the agent went on, until tman admits that.</summary>
    private sealed record SlotAtRest(HandedAgentSlot Slot, FleetHold? Hold = null, DateTimeOffset? BookedAt = null);

    // Process id → the slot its resting agent gave back. Only what was given back here is booked again.
    private readonly ConcurrentDictionary<string, SlotAtRest> _resting = new(StringComparer.Ordinal);
    // Process id → its rest as last seen. Under _restLook.
    private readonly Dictionary<string, BacklogSlot> _rests = new(StringComparer.Ordinal);
    private readonly Lock _restLook = new();
    private ITimer? _restTimer;

    /// <summary>
    /// Starts looking at the agents that hold a slot. <paramref name="factsOf"/> says what is known about one (null: its
    /// terminal is gone), <paramref name="stillRunning"/> whether its terminal lives. An agent that waits for a run booked in a
    /// machine's queue is told by <paramref name="waits"/> from now on.
    /// </summary>
    internal void StartRestCheck(Func<string, BacklogAgentFacts?> factsOf, Func<string, bool> stillRunning, BacklogWaitWatch waits)
    {
        waits.Add(BookedRunWaits.All);
        _restTimer = _time.CreateTimer(CallbackGuard.ForTimer("agent slot rest", m => ServerLog.Log(m),
            () => LookAtRests(factsOf, stillRunning)), null, RestEvery, RestEvery);
    }

    /// <summary>Gives back the slot of every agent that has come to rest, and books one again for each that went on.</summary>
    internal void LookAtRests(Func<string, BacklogAgentFacts?> factsOf, Func<string, bool> stillRunning)
    {
        // A look that takes longer than the time between two is not joined by the next.
        if (!_restLook.TryEnter()) return;
        try
        {
            var booked = Holds.List().Where(h => h is { BoundProcessId: not null, Spec.Kind: "agent" } && h.State != "ended")
                .Select(h => h.BoundProcessId!).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in _rests.Keys.Where(id => !booked.Contains(id) && !_resting.ContainsKey(id)).ToList()) _rests.Remove(gone);
            foreach (var id in booked.Union(_resting.Keys).ToList())
            {
                BacklogAgentFacts? facts;
                try { facts = factsOf(id); }
                catch (Exception ex)
                {
                    // Unread says nothing: what is booked stays booked, what was given back stays so until the next look.
                    ServerLog.Log($"fleet: reading the agent of terminal {Short(id)} failed ({ex.GetType().Name})");
                    continue;
                }
                if (facts is null)
                {
                    // Its exit ends the booking (OnProcessGone); a slot given back in the same moment is forgotten here.
                    if (!stillRunning(id)) ForgetRest(id);
                    continue;
                }
                var slot = BacklogSlot.Next(_rests.GetValueOrDefault(id), facts, _time.GetUtcNow().UtcDateTime, BacklogService.IdleGrace);
                if (slot is null) _rests.Remove(id);
                else _rests[id] = slot;
                if (slot is { Free: true }) GiveBackAtRest(id, slot);
                else BookAfterRest(id, stillRunning);
            }
        }
        finally { _restLook.Exit(); }
    }

    private void GiveBackAtRest(string processId, BacklogSlot slot)
    {
        if (_slotsToBook.ContainsKey(processId)) return;
        var holds = Holds.List().Where(h => h.BoundProcessId == processId && h.Spec.Kind == "agent" && h.State != "ended").ToList();
        if (holds.Count == 0 || AgentSlotFor(processId) is not { } held) return;
        // Known as resting before the booking ends: a hand-over in between still hands the slot on.
        _resting[processId] = new SlotAtRest(held with { TmanId = null, HoldLabel = null, Resting = false });
        foreach (var hold in holds) Holds.Release(hold.Id, "agent-rests");
        ServerLog.Log($"fleet: the agent of terminal {Short(processId)} rests ({slot.Why ?? "its turn is over"}); its slot is free, its terminal stays");
        MarkDirty();
    }

    /// <summary>
    /// The agent works already, so it never waits for the slot: its booking stands in tman's line until one frees, as that of
    /// a terminal the user started does, and the work agents launch waits behind it. A booking tman ended before it admitted
    /// it (refused, or too long in line) is made again; one the user cancelled is not.
    /// </summary>
    private void BookAfterRest(string processId, Func<string, bool> stillRunning)
    {
        if (!_resting.TryGetValue(processId, out var rest)) return;
        if (rest.Hold is { } hold)
        {
            if (hold.State == "waiting") return;
            if (hold.State == "held" || hold.EndedWhy is not ("refused" or "tman-ended"))
            {
                ForgetRest(processId);
                return;
            }
        }
        var now = _time.GetUtcNow();
        if (rest.BookedAt is { } at && now - at < RebookEvery) return;
        var booked = BookRunning(processId, rest.Slot, stillRunning, "a rest");
        // An exit meanwhile has forgotten the slot: it is not put back.
        _resting.TryUpdate(processId, rest with { Hold = booked, BookedAt = now }, rest);
    }

    /// <summary>The adopter: a slot its donor's agent had given back. Nothing is booked, and its rest goes on where it was.</summary>
    private void AdoptAtRest(string processId, HandedAgentSlot slot)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_restLook)
        {
            _resting[processId] = new SlotAtRest(slot with { Resting = false });
            _rests[processId] = new BacklogSlot(BacklogSlotKind.Done, null, now, now, Finished: false, Free: true);
        }
    }

    private void ForgetRest(string processId) => _resting.TryRemove(processId, out _);

    private static string Short(string processId) => processId[..Math.Min(8, processId.Length)];
}
