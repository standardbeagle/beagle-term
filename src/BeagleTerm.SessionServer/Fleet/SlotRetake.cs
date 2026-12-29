namespace BeagleTerm.SessionServer.Fleet;

/// <summary>What a tman queue report says about room for one of our waiting bookings.</summary>
/// <param name="State">
/// <c>fits</c> — it and every waiter ahead of it fit in the queue's free budget, in arrival order;
/// <c>full</c> — they do not; <c>not-waiting</c> — tman lists it as admitted already;
/// <c>not-listed</c> — tman does not list it (yet); <c>no-queue</c> — the report has no such queue.
/// </param>
/// <param name="Position">Its place in line, as tman numbers it.</param>
/// <param name="BudgetSlots">The queue's slot budget as this report read it (null where it counts none).</param>
/// <param name="FreeSlots">Its free slots.</param>
/// <param name="NeedSlots">The slots it and the waiters ahead of it need.</param>
internal sealed record SlotRoom(string State, int? Position, int? BudgetSlots, int? FreeSlots, int? NeedSlots)
{
    public bool Fits => State == "fits";

    /// <summary>
    /// Whether the booking labelled <paramref name="label"/> would be admitted now if tman judged it
    /// against the budget THIS report was read with — a fresh <c>tman queue</c> reads the config anew,
    /// which a waiter of a tman up to 0.8.1 never does. FIFO is kept: it counts only when every
    /// waiter ahead of it fits too (their costs summed with its own), so a re-take never jumps the
    /// line — only the head, or as many as fit in arrival order, ever qualify.
    /// </summary>
    public static SlotRoom For(TmanQueueReport report, string queue, string label)
    {
        var q = report.Queue(queue);
        if (q is null) return new SlotRoom("no-queue", null, null, null, null);
        var budget = q.Budget.Slots;
        var free = q.Free.Slots ?? (budget is { } b && q.Booked.Slots is { } booked ? b - booked : null);
        var mine = q.Entries.FirstOrDefault(e => e.Labels.GetValueOrDefault("bthold") == label);
        if (mine is null) return new SlotRoom("not-listed", null, budget, free, null);
        if (mine.State != "waiting") return new SlotRoom("not-waiting", null, budget, free, null);
        if (q.ExclusiveHeld) return new SlotRoom("full", mine.Position, budget, free, null);

        var line = q.Entries.Where(e => e.State == "waiting")
            .OrderBy(e => e.Position ?? int.MaxValue)
            .ThenBy(e => e.QueuedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .ToList();
        var through = line.TakeWhile(e => !ReferenceEquals(e, mine)).Append(mine).ToList();

        bool fits;
        int? need = null;
        if (budget is not null)
        {
            need = through.Sum(e => Math.Max(e.Slots ?? 1, 1));
            // tman admits a lone booking whatever its size: with nothing booked the head always starts.
            fits = free is { } f && need <= f || q.Booked.Slots is 0 && through.Count == 1;
        }
        else
        {
            var cores = through.Sum(e => e.Cores ?? 0);
            var mem = through.Sum(e => e.MemMb ?? 0);
            fits = cores <= q.Free.Cores + 1e-9 && mem <= q.Free.MemMb;
        }
        return new SlotRoom(fits ? "fits" : "full", mine.Position, budget, free, need);
    }
}

/// <summary>
/// When the daemon re-takes a waiting agent slot on its own (docs/features/fleet-allocation.md,
/// "Agent slot"): the queue has had room for it — it and everyone ahead of it, in arrival order — for
/// <see cref="Grace"/> on every report in between, and tman has still not admitted it. A tman that
/// re-reads its budget admits such a waiter itself well inside the grace (its waiters re-check at
/// least every 10s), so against it this never fires; against one that judges a waiter by the budget
/// it started with (up to 0.8.1) it is the only way the waiter is ever admitted. A re-take puts the
/// booking at the back of tman's line, which is why it needs room for the whole line ahead: one that
/// would not be admitted at once would only lose its place. Bounded: <see cref="MaxAuto"/> re-takes
/// per wait, <see cref="Cooldown"/> apart — a waiter that stays stuck behind someone else's stale
/// booking (a plain <c>tman hold</c> nobody re-takes) does not churn tman for ever.
/// One per waiting spawn; not thread-safe (the gate's reporter loop owns it).
/// </summary>
/// <param name="firstBudget">
/// The queue's slot budget when the wait began. Null when no report had it yet: the first one observed counts instead.
/// </param>
internal sealed class SlotRetakePolicy(int? firstBudget = null)
{
    internal static readonly TimeSpan Grace = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);
    internal const int MaxAuto = 3;

    private DateTimeOffset? _roomSince;
    private DateTimeOffset? _lastRetake;
    private int? _firstBudget = firstBudget;

    public int Retakes { get; private set; }

    /// <summary>
    /// One report's verdict at <paramref name="now"/>: the reason to re-take now (<c>slots-added</c>
    /// when the slot budget is above the one the wait first saw, else <c>room</c>), or null.
    /// </summary>
    public string? Observe(SlotRoom room, DateTimeOffset now)
    {
        if (room.BudgetSlots is { } b && room.State is "fits" or "full") _firstBudget ??= b;
        if (!room.Fits)
        {
            _roomSince = null;
            return null;
        }
        _roomSince ??= now;
        if (now - _roomSince < Grace) return null;
        if (Retakes >= MaxAuto) return null;
        if (_lastRetake is { } last && now - last < Cooldown) return null;
        return Why(room);
    }

    /// <summary>The reason a re-take would give now (a manual one, too).</summary>
    public string Why(SlotRoom room) =>
        room.BudgetSlots is { } b && _firstBudget is { } first && b > first ? "slots-added" : "room";

    /// <summary>A re-take happened (by this policy or by hand): the room is judged afresh from here.</summary>
    public void Retaken(DateTimeOffset now, bool auto)
    {
        _roomSince = null;
        _lastRetake = now;
        if (auto) Retakes++;
    }
}
