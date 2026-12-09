using System.Text.Json;

namespace BeagleTerm.SessionServer.Surfaces;

/// <summary>
/// What one action on a surface does (docs/features/surfaces.md). <c>event</c> goes back to the
/// emitter; <c>open</c> and <c>command</c> are carried out by the GUI, never by the daemon.
/// </summary>
internal sealed record SurfaceEffect(string Type, string? Target, string? Command);

internal sealed record SurfaceAction(string Id, string Label, string? Key, SurfaceEffect Effect, string? Style);

/// <summary>Who posted a surface. Filled by the daemon from the resolved owner; never from the caller.</summary>
internal sealed record SurfaceEmitter(string ProcessId, string Name, string? PaneId);

/// <summary>
/// One surface: something a program asked BeagleTerm to show beside its terminal or chat.
/// Immutable; an update replaces the record and bumps <see cref="Seq"/>.
/// <para><see cref="Published"/>: a published widget (<see cref="PublishedWidget"/>) — its data was
/// validated and rebuilt by the daemon, only a republish changes it, and it outlives its owner as an
/// ended record the way a pin does.</para>
/// </summary>
internal sealed record SurfaceRecord(
    string Id,
    string OwnerProcessId,
    SurfaceEmitter Emitter,
    string Carrier,
    string Kind,
    string? Title,
    string Placement,
    JsonElement Data,
    IReadOnlyList<SurfaceAction> Actions,
    string State,
    long Seq,
    DateTime UpdatedAt,
    int Bytes,
    SurfaceReview? Review = null,
    bool Published = false)
{
    public string Key => SurfaceStore.KeyOf(OwnerProcessId, Id);

    /// <summary>beaglectl's interview app (<c>beaglectl interview</c>, the <c>interview_*</c> MCP tools).</summary>
    internal const string InterviewApp = "beagle-interview/1";

    /// <summary>
    /// Its emitter says it asks nothing more: an interview redrawn as finished (<c>interview_done</c>, data
    /// <c>status: "done"</c>). A finished surface is not waiting on the user, whatever its last wait left behind.
    /// </summary>
    public bool Finished =>
        Kind == "frame" && Data.ValueKind == JsonValueKind.Object
        && Data.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.String && app.GetString() == InterviewApp
        && Data.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() == "done";
}

/// <summary>
/// A surface the user is asked to answer: a review panel. The daemon decides it, from its own
/// evidence — the emitter WAITED on this surface (<c>surface.waitEvent</c> with its id), the same act
/// that already makes the terminal "needs input" — never from a flag a caller sets.
/// <para>
/// <c>pending</c>: waiting on the user, listed under To review. <c>submitted</c>: the user answered;
/// the answer is recorded on its post (<see cref="Posts.PostStore"/>) and the surface leaves the strip until its
/// emitter publishes it again (an interview's next round), which clears the mark; its next wait makes
/// it pending once more.
/// </para>
/// <para><see cref="Cwd"/> and <see cref="Repo"/> are where its terminal ran when it started asking:
/// the project it is listed under, read once so it stays put when the terminal moves on.</para>
/// </summary>
internal sealed record SurfaceReview(string State, DateTime Since, string? Cwd, BeagleTerm.Capabilities.RepoIdentity? Repo)
{
    internal const string Pending = "pending";
    internal const string Submitted = "submitted";
}

/// <summary>A user act on a surface, queued for its owner (<c>surface.waitEvent</c>).</summary>
internal sealed record SurfaceEvent(
    string EventId, string SurfaceId, string Type, string? ActionId, JsonElement? Values, DateTime At);

/// <summary>
/// The daemon's surfaces (<see cref="SurfaceRpcHandler"/>): records keyed by owner process and
/// emitter-chosen id, the events users raise on them, and the clients that watch them.
///
/// <para>
/// In memory and bounded, the way <see cref="ProcessMailboxes"/> is: every limit is checked before
/// anything is stored, and a post over a limit is REFUSED with a reason — the emitter learns its
/// surface did not land rather than an older one silently vanishing. A surface lives as long as its
/// owner process, except a pinned one or a published widget, which outlives it as a closed, read-only record until the
/// user dismisses it (<see cref="OwnerGone"/>). A daemon restart takes every surface with it, but it
/// also takes every owner; the GUI keeps its own copy of what it pinned.
/// </para>
/// <para>
/// Those ended records are incidental data, so they are bounded: at most <see cref="MaxEnded"/>, each
/// for at most <see cref="EndedTtl"/>, and the first to go when the store is full. A removal for any
/// of those reasons is announced (<c>surface.removed {reason:"expired"}</c>) and logged — nothing
/// disappears without a trace. Before this a pinned card whose terminal had exited could not be
/// closed by anyone but its (gone) owner, and nothing ever removed it.
/// </para>
/// </summary>
internal sealed class SurfaceStore
{
    internal const int MaxPayloadBytes = 64 * 1024;
    /// <summary>A published widget's cap: a typed table of up to 500 rows is bigger than a note.</summary>
    internal const int MaxPublishedBytes = 256 * 1024;
    internal const int MaxFrameBytes = 512 * 1024;
    internal const int MaxPerOwner = 32;
    internal const long MaxTotalBytes = 8L * 1024 * 1024;
    internal const int MaxActions = 16;
    internal const int MaxEventsPerOwner = 64;
    internal const int MaxValuesBytes = 16 * 1024;
    internal const double RatePerSecond = 5;
    internal const double RateBurst = 20;
    /// <summary>Most ended records (a gone owner's pinned surfaces) kept at once; the oldest go first.</summary>
    internal const int MaxEnded = 64;
    /// <summary>How long an ended record is kept after its owner went.</summary>
    internal static readonly TimeSpan EndedTtl = TimeSpan.FromHours(24);

    internal enum PutResult { Ok, TooLarge, TooMany, StoreFull, RateLimited, Closed }

    private sealed class Owner
    {
        public readonly Dictionary<string, SurfaceRecord> Surfaces = new(StringComparer.Ordinal);
        public readonly List<SurfaceEvent> Events = [];
        public TaskCompletionSource Arrived = NewSignal();
        public double Tokens = RateBurst;
        public DateTime Refilled = DateTime.UtcNow;
        public bool Gone;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Owner> _owners = new(StringComparer.Ordinal);
    private long _totalBytes;
    private long _seq;
    private long _eventSeq;
    private readonly Func<DateTime> _now;

    /// <summary>Raised after a record is stored or replaced. Outside the lock.</summary>
    internal Action<SurfaceRecord>? Changed { get; set; }

    /// <summary>Raised after a record is removed: (owner, id, reason). Outside the lock.</summary>
    internal Action<string, string, string>? Removed { get; set; }

    public SurfaceStore(Func<DateTime>? now = null) => _now = now ?? (() => DateTime.UtcNow);

    internal static string KeyOf(string owner, string id) => owner + "\u001f" + id;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal long NextSeq() => Interlocked.Increment(ref _seq);

    /// <summary>
    /// Stores <paramref name="record"/>, replacing one with the same owner and id. Rate-limited per
    /// owner unless <paramref name="byUser"/> (a placement move or dismissal is the user's, not the
    /// emitter's, and must never be refused for the emitter's flood).
    /// </summary>
    public PutResult Put(SurfaceRecord record, bool byUser = false) => PutAndGet(record, byUser).Result;

    /// <summary>
    /// Stores <paramref name="record"/> as <see cref="Put"/> does and returns what was stored: a
    /// replacement keeps the prior record's review state, which the emitter does not send.
    /// </summary>
    public (PutResult Result, SurfaceRecord Stored) PutAndGet(SurfaceRecord record, bool byUser = false)
    {
        var limit = record.Kind == "frame" ? MaxFrameBytes : record.Published ? MaxPublishedBytes : MaxPayloadBytes;
        if (record.Bytes > limit) return (PutResult.TooLarge, record);
        List<SurfaceRecord> expired = [];
        PutResult result;
        lock (_lock) result = PutLocked(ref record, byUser, expired);
        Expired(expired, "store full or aged out");
        if (result == PutResult.Ok) Changed?.Invoke(record);
        return (result, record);
    }

    /// <summary>
    /// Changes one surface's review state (<see cref="SurfaceReview"/>) and announces it. Returns the
    /// record before and after, or null when there is no such surface or nothing changed.
    /// </summary>
    public (SurfaceRecord Before, SurfaceRecord After)? SetReview(string ownerProcessId, string id,
        Func<SurfaceRecord, SurfaceReview?> change)
    {
        SurfaceRecord before, after;
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerProcessId, out var owner) || !owner.Surfaces.TryGetValue(id, out before!))
                return null;
            var next = change(before);
            if (Equals(next, before.Review)) return null;
            after = before with { Review = next, Seq = NextSeq() };
            owner.Surfaces[id] = after;
        }
        Changed?.Invoke(after);
        return (before, after);
    }

    private PutResult PutLocked(ref SurfaceRecord record, bool byUser, List<SurfaceRecord> expired)
    {
        PruneEndedLocked(expired);
        if (!_owners.TryGetValue(record.OwnerProcessId, out var owner))
        {
            owner = new Owner();
            _owners[record.OwnerProcessId] = owner;
        }
        if (owner.Gone && !byUser) return PutResult.Closed;
        owner.Surfaces.TryGetValue(record.Id, out var prior);
        if (prior is null && owner.Surfaces.Count >= MaxPerOwner) return PutResult.TooMany;
        // A live owner's surface outranks an ended one: make room from the ended records first.
        var bytes = record.Bytes;
        if (_totalBytes - (prior?.Bytes ?? 0) + bytes > MaxTotalBytes)
        {
            EvictEndedLocked(expired, () => _totalBytes - (prior?.Bytes ?? 0) + bytes <= MaxTotalBytes);
            if (prior is not null && !owner.Surfaces.ContainsKey(record.Id)) prior = null; // evicted itself
            _owners.TryAdd(record.OwnerProcessId, owner);
        }
        if (_totalBytes - (prior?.Bytes ?? 0) + record.Bytes > MaxTotalBytes) return PutResult.StoreFull;
        if (!byUser && !TakeToken(owner)) return PutResult.RateLimited;
        // A pending review survives the emitter redrawing it (a status line, a corrected question). An
        // answered one does not: an emitter that publishes the surface again after the answer has
        // something new to show (an interview's "thinking…", its next round), so it is back on the
        // strip as an ordinary surface until it waits on the user again.
        // A finished one is the exception: an interview's closing redraw (interview_done) says nothing waits any
        // more, and a round that went unanswered left its pending mark behind — kept, it listed the finished
        // interview under To review as "waiting for your answer".
        if (record.Review is null && prior?.Review is { State: SurfaceReview.Pending } review && !record.Finished)
            record = record with { Review = review };
        owner.Surfaces[record.Id] = record;
        _totalBytes += record.Bytes - (prior?.Bytes ?? 0);
        return PutResult.Ok;
    }

    /// <summary>Whether <paramref name="ownerProcessId"/> has gone and left surfaces behind.</summary>
    public bool IsOwnerGone(string ownerProcessId)
    {
        lock (_lock) return _owners.TryGetValue(ownerProcessId, out var o) && o.Gone;
    }

    /// <summary>Removes ended records past <see cref="EndedTtl"/> and beyond <see cref="MaxEnded"/>, oldest first.</summary>
    private void PruneEndedLocked(List<SurfaceRecord> expired)
    {
        var cutoff = _now() - EndedTtl;
        var ended = EndedLocked();
        foreach (var r in ended.Where(r => r.UpdatedAt < cutoff)) RemoveEndedLocked(r, expired);
        var left = ended.Where(r => r.UpdatedAt >= cutoff).ToList();
        foreach (var r in left.Take(Math.Max(0, left.Count - MaxEnded))) RemoveEndedLocked(r, expired);
    }

    private void EvictEndedLocked(List<SurfaceRecord> expired, Func<bool> enough)
    {
        foreach (var r in EndedLocked())
        {
            if (enough()) return;
            RemoveEndedLocked(r, expired);
        }
    }

    /// <summary>Every gone owner's record, oldest first.</summary>
    private List<SurfaceRecord> EndedLocked() =>
        _owners.Values.Where(o => o.Gone).SelectMany(o => o.Surfaces.Values).OrderBy(r => r.Seq).ToList();

    private void RemoveEndedLocked(SurfaceRecord r, List<SurfaceRecord> expired)
    {
        if (!_owners.TryGetValue(r.OwnerProcessId, out var owner) || !owner.Surfaces.Remove(r.Id)) return;
        _totalBytes -= r.Bytes;
        if (owner.Surfaces.Count == 0) _owners.Remove(r.OwnerProcessId);
        expired.Add(r);
    }

    private void Expired(List<SurfaceRecord> expired, string why)
    {
        if (expired.Count == 0) return;
        ServerLog.Log($"surface: removed {expired.Count} ended surface(s) of gone owners ({why}, keep {MaxEnded} for {EndedTtl.TotalHours:0}h)");
        foreach (var r in expired) Removed?.Invoke(r.OwnerProcessId, r.Id, "expired");
    }

    private bool TakeToken(Owner owner)
    {
        var now = _now();
        var elapsed = (now - owner.Refilled).TotalSeconds;
        if (elapsed > 0)
        {
            owner.Tokens = Math.Min(RateBurst, owner.Tokens + elapsed * RatePerSecond);
            owner.Refilled = now;
        }
        if (owner.Tokens < 1) return false;
        owner.Tokens -= 1;
        return true;
    }

    public SurfaceRecord? Get(string ownerProcessId, string id)
    {
        lock (_lock)
            return _owners.TryGetValue(ownerProcessId, out var o) && o.Surfaces.TryGetValue(id, out var r) ? r : null;
    }

    public IReadOnlyList<SurfaceRecord> List()
    {
        List<SurfaceRecord> expired = [], list;
        lock (_lock)
        {
            PruneEndedLocked(expired);
            list = _owners.Values.SelectMany(o => o.Surfaces.Values).OrderBy(r => r.Seq).ToList();
        }
        Expired(expired, "aged out");
        return list;
    }

    /// <summary>Removes one surface. False when there was none.</summary>
    public bool Remove(string ownerProcessId, string id, string reason)
    {
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerProcessId, out var owner) || !owner.Surfaces.Remove(id, out var r)) return false;
            _totalBytes -= r.Bytes;
            if (owner.Gone && owner.Surfaces.Count == 0) _owners.Remove(ownerProcessId);
        }
        Removed?.Invoke(ownerProcessId, id, reason);
        return true;
    }

    /// <summary>
    /// The owner process has exited. Its unpinned surfaces go; pinned ones and published widgets stay
    /// as closed, read-only records (bounded as every ended record is: <see cref="MaxEnded"/>, <see cref="EndedTtl"/>). Its queued events go too, and a waiter is woken so it returns rather than
    /// sleeping out its timeout.
    /// </summary>
    public void OwnerGone(string ownerProcessId)
    {
        List<SurfaceRecord> removed = [], closed = [], expired = [];
        TaskCompletionSource? wake;
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerProcessId, out var owner)) return;
            owner.Gone = true;
            owner.Events.Clear();
            wake = owner.Arrived;
            foreach (var r in owner.Surfaces.Values.ToList())
            {
                if (r.Placement == "pinned" || r.Published)
                {
                    // Nothing is waiting on an ended record: the handler archived a pending review first.
                    var c = r with { State = "closed", Actions = [], Seq = NextSeq(), UpdatedAt = _now(), Review = null };
                    owner.Surfaces[r.Id] = c;
                    closed.Add(c);
                }
                else
                {
                    owner.Surfaces.Remove(r.Id);
                    _totalBytes -= r.Bytes;
                    removed.Add(r);
                }
            }
            if (owner.Surfaces.Count == 0) _owners.Remove(ownerProcessId);
            PruneEndedLocked(expired);
        }
        wake.TrySetResult();
        foreach (var r in removed) Removed?.Invoke(ownerProcessId, r.Id, "owner-exited");
        foreach (var c in closed.Where(c => !expired.Contains(c))) Changed?.Invoke(c);
        Expired(expired, "over the cap");
    }

    /// <summary>
    /// Queues a user act for the owner. False when the owner is gone or its queue is full.
    /// <paramref name="liveOwner"/>: the caller knows the process is alive (a notice's answer, whose poster may
    /// never have posted a surface), so an owner with nothing here yet gets a queue; its exit removes it as any.
    /// </summary>
    public bool Raise(string ownerProcessId, string surfaceId, string type, string? actionId, JsonElement? values, bool liveOwner = false)
    {
        TaskCompletionSource arrived;
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerProcessId, out var owner))
            {
                if (!liveOwner) return false;
                owner = new Owner();
                _owners[ownerProcessId] = owner;
            }
            if (owner.Gone) return false;
            if (owner.Events.Count >= MaxEventsPerOwner) return false;
            owner.Events.Add(new SurfaceEvent("e" + Interlocked.Increment(ref _eventSeq), surfaceId, type, actionId,
                values?.Clone(), _now()));
            arrived = owner.Arrived;
            owner.Arrived = NewSignal();
        }
        arrived.TrySetResult();
        return true;
    }

    /// <summary>
    /// Takes the owner's queued events (only those for <paramref name="surfaceId"/> when given). With
    /// <paramref name="wait"/>, waits for the first; empty on timeout or once the owner is gone.
    /// </summary>
    public async Task<IReadOnlyList<SurfaceEvent>> TakeEventsAsync(string ownerProcessId, string? surfaceId,
        TimeSpan wait, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            Task arrived;
            lock (_lock)
            {
                if (!_owners.TryGetValue(ownerProcessId, out var owner))
                {
                    if (wait <= TimeSpan.Zero) return [];
                    owner = new Owner();
                    _owners[ownerProcessId] = owner;
                }
                if (owner.Gone) return [];
                var taken = owner.Events.Where(e => surfaceId is null || e.SurfaceId == surfaceId).ToList();
                if (taken.Count > 0)
                {
                    owner.Events.RemoveAll(taken.Contains);
                    return taken;
                }
                arrived = owner.Arrived.Task;
            }
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return [];
            try { await arrived.WaitAsync(remaining, ct).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    /// <summary>Removes the owner's queued events for one surface id, unread (a question taken back or re-asked).</summary>
    public int Drain(string ownerProcessId, string surfaceId)
    {
        lock (_lock)
            return _owners.TryGetValue(ownerProcessId, out var owner) ? owner.Events.RemoveAll(e => e.SurfaceId == surfaceId) : 0;
    }

    /// <summary>
    /// A live upgrade's copy of one owner's surfaces and the acts queued for it, or null when it has none. The donor
    /// keeps its own: until the successor serves, the handover can still fall back.
    /// </summary>
    internal LiveUpgrade.HandedSurfaceOwner? ExportOwner(string ownerProcessId)
    {
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerProcessId, out var owner) || owner.Gone) return null;
            if (owner.Surfaces.Count == 0 && owner.Events.Count == 0) return null;
            return new LiveUpgrade.HandedSurfaceOwner(ownerProcessId,
                owner.Surfaces.Values.OrderBy(r => r.Seq).ToList(), owner.Events.ToList());
        }
    }

    /// <summary>
    /// The adopter's half: the handed owner's surfaces as they were (review state included) and its queued acts, so a
    /// waiter that polls again finds its question and an answer already given. This store's own limits apply; what does
    /// not fit is logged and left out, never forced in. Announced like any store (<see cref="Changed"/>).
    /// </summary>
    internal int ImportOwner(LiveUpgrade.HandedSurfaceOwner handed)
    {
        var stored = new List<SurfaceRecord>();
        List<SurfaceRecord> expired = [];
        lock (_lock)
        {
            foreach (var r in handed.Records)
            {
                if (r is null || r.OwnerProcessId != handed.OwnerProcessId) continue;
                var limit = r.Kind == "frame" ? MaxFrameBytes : r.Published ? MaxPublishedBytes : MaxPayloadBytes;
                var record = r with { Seq = NextSeq() };
                if (record.Bytes > limit || PutLocked(ref record, byUser: true, expired) != PutResult.Ok)
                {
                    ServerLog.Log($"live-upgrade: surface {r.Id} of {handed.OwnerProcessId} did not fit; not carried");
                    continue;
                }
                stored.Add(record);
            }
            if (handed.Events.Count > 0)
            {
                if (!_owners.TryGetValue(handed.OwnerProcessId, out var owner)) _owners[handed.OwnerProcessId] = owner = new Owner();
                foreach (var e in handed.Events.Take(Math.Max(0, MaxEventsPerOwner - owner.Events.Count)))
                    owner.Events.Add(e with { EventId = "e" + Interlocked.Increment(ref _eventSeq) });
                var arrived = owner.Arrived;
                owner.Arrived = NewSignal();
                arrived.TrySetResult();
            }
        }
        Expired(expired, "store full or aged out");
        foreach (var r in stored) Changed?.Invoke(r);
        return stored.Count;
    }

    /// <summary>Test seam: bytes held.</summary>
    internal long TotalBytes { get { lock (_lock) return _totalBytes; } }

    /// <summary>Test seam: queued events for an owner.</summary>
    internal int EventCount(string ownerProcessId)
    {
        lock (_lock) return _owners.TryGetValue(ownerProcessId, out var o) ? o.Events.Count : 0;
    }
}
