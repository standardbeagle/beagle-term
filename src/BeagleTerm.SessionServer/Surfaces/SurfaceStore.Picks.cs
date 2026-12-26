using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Surfaces;

/// <summary>The waits for ticked rows (<see cref="SurfacePick"/>): how one starts, how it ends, and who hears of it.</summary>
internal sealed partial class SurfaceStore
{
    /// <summary>
    /// How long a wait stands with nobody waiting on it. A waiter comes back within seconds after a live upgrade or a lost
    /// connection; one that was killed never does, and its table must not go on offering to send rows nowhere.
    /// </summary>
    internal static readonly TimeSpan PickGrace = TimeSpan.FromSeconds(45);

    /// <summary>Ended waits remembered so that their waiter hears how they ended; past it the oldest are forgotten.</summary>
    internal const int MaxEndedPicks = 256;

    internal const string PickClosed = "closed";
    internal const string PickUnknown = "unknown";

    /// <summary>
    /// How a wait stands: <see cref="SurfacePick"/>'s states, <see cref="PickClosed"/>, or <see cref="PickUnknown"/> — this
    /// daemon never held it, so the one that did is gone. <see cref="Reason"/> says why it closed or was cancelled.
    /// </summary>
    internal sealed record PickEnd(string State, IReadOnlyList<string>? Rows = null, string? Reason = null);

    internal enum PickUse { Done, NoSurface, Ended, BadRows }

    /// <summary>
    /// How long after a live upgrade the donor's window counts as open before it has subscribed here. The programs that
    /// wait are often back sooner than it, and would be told that the user had closed it.
    /// </summary>
    internal static readonly TimeSpan WindowReturns = TimeSpan.FromSeconds(15);

    /// <summary>Whether a window that shows this daemon's tables is connected.</summary>
    internal Func<bool> WindowConnected { get; set; } = () => false;

    /// <summary>Whether the user has such a window: a connected one, or the donor's, which is on its way.</summary>
    internal bool HasWindow
    {
        get { lock (_lock) if (_windowDue is not null) return true; return WindowConnected(); }
    }

    private ITimer? _windowDue;

    /// <summary>This daemon took over from one that had a window.</summary>
    internal void ExpectWindow()
    {
        lock (_lock)
            _windowDue ??= PickClock.CreateTimer(CallbackGuard.ForTimer("window after an upgrade", m => ServerLog.Log(m), WindowSettled, PickClock),
                null, WindowReturns, Timeout.InfiniteTimeSpan);
    }

    /// <summary>A window has subscribed, or the donor's did not come back in time: from now on the connections say.</summary>
    internal void WindowSettled()
    {
        lock (_lock)
        {
            _windowDue?.Dispose();
            _windowDue = null;
        }
        PicksMoved();
    }

    /// <summary>The clock of <see cref="PickGrace"/> and <see cref="WindowReturns"/>.</summary>
    internal TimeProvider PickClock { get; set; } = TimeProvider.System;

    /// <summary>An ended wait as a live upgrade hands it over.</summary>
    internal sealed record EndedPick(string Id, PickEnd End);

    private sealed class PickWaiter
    {
        public int Waiting;
        public ITimer? Grace;
    }

    private readonly Dictionary<string, PickWaiter> _pickWaiters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Owner, PickEnd End)> _endedPicks = new(StringComparer.Ordinal);
    private readonly Queue<string> _endedPickOrder = new();
    private TaskCompletionSource _picksMoved = NewSignal();

    internal static SurfacePick NewPick() => new("pick-" + Guid.NewGuid().ToString("N")[..16], SurfacePick.Waiting);

    /// <summary>A window came or went, or a wait ended: every waiter looks again.</summary>
    internal void PicksMoved()
    {
        TaskCompletionSource moved;
        lock (_lock) (moved, _picksMoved) = (_picksMoved, NewSignal());
        moved.TrySetResult();
    }

    /// <summary>A record that waits was stored: its grace runs until somebody waits on it.</summary>
    private void PickStoredLocked(SurfaceRecord stored, SurfaceRecord? prior)
    {
        if (prior?.Pick is { } old && old.Id != stored.Pick?.Id) PickEndedLocked(prior, new(PickClosed, Reason: "replaced"));
        if (stored.Pick is { Stands: true } pick && !_pickWaiters.ContainsKey(pick.Id))
        {
            var waiter = _pickWaiters[pick.Id] = new PickWaiter();
            StartGraceLocked(stored.OwnerProcessId, stored.Id, pick.Id, waiter);
        }
    }

    /// <summary>A record that waited is gone, or no longer waits: remembered, and its waiters woken.</summary>
    private void PickEndedLocked(SurfaceRecord record, PickEnd end)
    {
        if (record.Pick is not { } pick) return;
        if (_pickWaiters.Remove(pick.Id, out var waiter)) waiter.Grace?.Dispose();
        RememberEndLocked(record.OwnerProcessId, pick.Id, pick.Stands ? end : new(pick.State, pick.Rows));
        _picksMoved.TrySetResult();
        _picksMoved = NewSignal();
    }

    /// <summary>How it first ended stands: a table closed after its rows were returned still returned them.</summary>
    private void RememberEndLocked(string owner, string pickId, PickEnd end)
    {
        if (!_endedPicks.TryAdd(pickId, (owner, end))) return;
        _endedPickOrder.Enqueue(pickId);
        while (_endedPickOrder.Count > MaxEndedPicks) _endedPicks.Remove(_endedPickOrder.Dequeue());
    }

    /// <summary>The ended waits of one owner, for a live upgrade: the program may not have heard yet, and its table may be gone.</summary>
    private List<EndedPick>? EndedPicksLocked(string owner)
    {
        var ended = _endedPickOrder.Where(id => _endedPicks[id].Owner == owner).Select(id => new EndedPick(id, _endedPicks[id].End)).ToList();
        return ended.Count > 0 ? ended : null;
    }

    private void StartGraceLocked(string owner, string id, string pickId, PickWaiter waiter) =>
        waiter.Grace = PickClock.CreateTimer(CallbackGuard.ForTimer("abandoned table wait", m => ServerLog.Log(m), () => Abandoned(owner, id, pickId), PickClock),
            null, PickGrace, Timeout.InfiniteTimeSpan);

    private void Abandoned(string owner, string id, string pickId)
    {
        if (EndPick(owner, id, pickId, "abandoned", onlyUnwaited: true))
            ServerLog.Log($"surface: the wait for rows of {owner}/{id} ended: nobody had waited on it for {PickGrace.TotalSeconds:0}s");
    }

    /// <summary>
    /// The user pressed "Use ticked rows". <paramref name="rows"/> must name rows of the table, each once; they are kept in
    /// the table's own order. The first end wins: a press after Ctrl+C is refused and returns nothing.
    /// </summary>
    internal PickUse UsePick(string owner, string id, string pickId, IReadOnlyCollection<string> rows)
    {
        SurfaceRecord after;
        lock (_lock)
        {
            if (!_owners.TryGetValue(owner, out var o) || !o.Surfaces.TryGetValue(id, out var record)) return PickUse.NoSurface;
            if (record.Pick is not { Stands: true } pick || pick.Id != pickId) return PickUse.Ended;
            var wanted = rows.ToHashSet(StringComparer.Ordinal);
            var ordered = RowIds(record.Data).Where(wanted.Contains).ToArray();
            if (ordered.Length == 0 || ordered.Length != rows.Count) return PickUse.BadRows;
            after = EndPickLocked(o, record, new(SurfacePick.Returned, ordered));
        }
        Announce(after);
        return PickUse.Done;
    }

    /// <summary>The program gave up its wait. False when it had ended already.</summary>
    internal bool CancelPick(string owner, string id, string pickId) => EndPick(owner, id, pickId, "cancelled");

    private bool EndPick(string owner, string id, string pickId, string reason, bool onlyUnwaited = false)
    {
        SurfaceRecord after;
        lock (_lock)
        {
            if (!_owners.TryGetValue(owner, out var o) || !o.Surfaces.TryGetValue(id, out var record)
                || record.Pick is not { Stands: true } pick || pick.Id != pickId) return false;
            if (onlyUnwaited && _pickWaiters.TryGetValue(pickId, out var waiter) && waiter.Waiting > 0) return false;
            after = EndPickLocked(o, record, new(SurfacePick.Cancelled, Reason: reason));
        }
        Announce(after);
        return true;
    }

    private SurfaceRecord EndPickLocked(Owner owner, SurfaceRecord record, PickEnd end)
    {
        PickEndedLocked(record, end);
        var after = record with
        {
            // A wait that closed leaves an ordinary table.
            Pick = end.State == PickClosed ? null : record.Pick! with { State = end.State, Rows = end.Rows },
            Seq = NextSeq(),
        };
        owner.Surfaces[record.Id] = after;
        return after;
    }

    /// <summary>The desktop that showed these terminals was closed: their waits end with nothing returned, their tables stay.</summary>
    internal void ClosePicksOf(IEnumerable<string> owners)
    {
        List<SurfaceRecord> changed = [];
        lock (_lock)
            foreach (var id in owners)
                if (_owners.TryGetValue(id, out var owner))
                    foreach (var r in owner.Surfaces.Values.Where(r => r.Pick is { Stands: true }).ToList())
                        changed.Add(EndPickLocked(owner, r, new(PickClosed, Reason: "desktop-closed")));
        foreach (var r in changed) Announce(r);
    }

    /// <summary>
    /// How the wait stands, as soon as it differs from what the waiter knows: that it stands, and
    /// <paramref name="sawWindow"/>, whether the user has a window. Otherwise what stands after <paramref name="wait"/>.
    /// </summary>
    internal async Task<(PickEnd Pick, bool Window)> WaitPickAsync(string owner, string id, string pickId, bool? sawWindow,
        TimeSpan wait, CancellationToken ct)
    {
        PickWaiter? counted = null;
        lock (_lock)
            if (_pickWaiters.TryGetValue(pickId, out var waiter) && StandsLocked(owner, id, pickId))
            {
                (counted, waiter.Waiting) = (waiter, waiter.Waiting + 1);
                waiter.Grace?.Dispose();
                waiter.Grace = null;
            }
        try
        {
            var deadline = DateTime.UtcNow + wait;
            while (true)
            {
                Task moved;
                PickEnd now;
                lock (_lock) (now, moved) = (ReadPickLocked(owner, id, pickId), _picksMoved.Task);
                var window = HasWindow;
                var remaining = deadline - DateTime.UtcNow;
                if (now.State != SurfacePick.Waiting || (sawWindow is { } saw && saw != window) || remaining <= TimeSpan.Zero) return (now, window);
                try { await moved.WaitAsync(remaining, ct).ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
        }
        finally
        {
            if (counted is not null)
                lock (_lock)
                    if (--counted.Waiting == 0 && _pickWaiters.GetValueOrDefault(pickId) == counted)
                        StartGraceLocked(owner, id, pickId, counted);
        }
    }

    /// <summary>Whether somebody waits on it at this moment: its grace does not run.</summary>
    internal bool IsWaitedOn(string pickId)
    {
        lock (_lock) return _pickWaiters.TryGetValue(pickId, out var waiter) && waiter.Waiting > 0;
    }

    private bool StandsLocked(string owner, string id, string pickId) => ReadPickLocked(owner, id, pickId).State == SurfacePick.Waiting;

    private PickEnd ReadPickLocked(string owner, string id, string pickId)
    {
        if (_endedPicks.TryGetValue(pickId, out var ended) && ended.Owner == owner) return ended.End;
        // Not among the ended ones: standing, or ended before a live upgrade handed the record over.
        return _owners.TryGetValue(owner, out var o) && o.Surfaces.TryGetValue(id, out var r) && r.Pick is { } pick && pick.Id == pickId
            ? new(pick.State, pick.Rows) : new(PickUnknown);
    }

    /// <summary>The ids of a table's rows, in its order.</summary>
    internal static IEnumerable<string> RowIds(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray().Select(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String ? id.GetString()! : "").Where(id => id.Length > 0)
            : [];
}
