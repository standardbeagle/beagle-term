namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Whether one more agent may start now, and why not (docs/design/backlog/DESIGN.md §4): asked for an item, a chat's thread and a plan
/// alike. The count and the accounts are in BacklogService.Limit.cs; what the machine has is <see cref="Capacity"/>'s word.
/// </summary>
internal sealed partial class BacklogService
{
    /// <summary>The answer for everything that asks in one look at the backlog. Made and used under <c>_gate</c>.</summary>
    /// <param name="items">All there are, as this look sees them.</param>
    /// <param name="ahead">How many others have their turn first.</param>
    private sealed class Admission(BacklogService backlog, IReadOnlyList<BacklogItem> items, int ahead)
    {
        private readonly int _running = backlog.SlotsHeld(items);
        private readonly Dictionary<string, string?> _noPlace = new(StringComparer.Ordinal);

        /// <summary>As many run, or go first, as may.</summary>
        public bool IsAtLimit => _running + ahead >= backlog.MaxRunning;

        /// <summary>Why <paramref name="asks"/> may not start as <paramref name="agent"/>; null: it may.</summary>
        /// <param name="isNext">It is the one that starts now, so the machine is asked for its room too. Full, that holds back whoever is behind it.</param>
        public (string Wait, string Text)? HeldBack(BacklogItem asks, string? agent, bool isNext) =>
            agent is null ? (BacklogWaits.NoAgent, NoAgentText)
            : (backlog.NoAccountFor(agent) ?? (asks.MayPassLimit ? null : NoPlaceFor(agent))) is { } full ? (BacklogWaits.RunningCap, full)
            : isNext ? backlog.NoRoomFor(asks) : null;

        /// <summary>It is the same for every item of an agent, and its text takes a walk through them all.</summary>
        private string? NoPlaceFor(string agent)
        {
            if (!_noPlace.TryGetValue(agent, out var full)) _noPlace[agent] = full = backlog.NoPlaceFor(agent, _running + ahead, _running, items);
            return full;
        }
    }

    /// <summary>Why the machine has no room for <paramref name="item"/>; null: it has, or nobody can tell.</summary>
    /// <param name="measured">Not known is no.</param>
    private (string Wait, string Text)? NoRoomFor(BacklogItem item, bool measured = false)
    {
        var room = RoomFor(item);
        return room.State == BacklogRoom.Full || measured && room.State != BacklogRoom.Free ? (BacklogWaits.Capacity, room.Text ?? "Waiting for capacity") : null;
    }

    private BacklogRoom RoomFor(BacklogItem item)
    {
        try { return Capacity?.Check(item) ?? BacklogRoom.Unlimited; }
        catch (Exception ex)
        {
            ServerLog.Log($"backlog: capacity check failed ({ex.GetType().Name}); deciding by the running cap alone");
            return BacklogRoom.Unlimited;
        }
    }

    /// <summary>
    /// Room for planning that nobody waits for: the machine is not full. A second plan at the same time only where its
    /// capacity is measured and free, so that what runs is not slowed by a guess.
    /// </summary>
    private bool RoomToPlan(BacklogItem item) => NoRoom is null && NoRoomFor(item, measured: _planning.Count > 0) is null;

    /// <summary>
    /// Why the machine has no room for the next item, as its capacity provider last said; null when it did not say so. Unlike
    /// <see cref="CapacityNow"/>, never the running cap, which the plan counts by itself.
    /// </summary>
    public string? NoRoom => _blocked is { Wait: BacklogWaits.Capacity } b ? b.Text ?? "the machine is full" : null;

    /// <summary>How many more agents this host could take, as it last looked: what a host with work to give away asks.</summary>
    public int FreePlaces => NoRoom is null ? Math.Max(0, MaxRunning - RunningCount) : 0;
}
