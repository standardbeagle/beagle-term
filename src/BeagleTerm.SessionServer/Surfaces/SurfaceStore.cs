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
/// <para><see cref="PageHash"/>: SHA-256 of a frame's page (<c>data.html</c>), so a window fetches a large one once and in
/// parts instead of with every change (<c>page.read</c>). <see cref="PageOnShelf"/>: a large one is not in <see cref="Data"/> but on
/// disk (<see cref="Pages.PageShelf"/>), and <see cref="SurfaceStore.Whole"/> puts it back for whoever needs all of it.</para>
/// <para><see cref="AnsweredAt"/>: since when it has its answer and asks nothing more (<see cref="IsAnswered"/>); it then closes itself
/// (<see cref="ClosesAt"/>) unless its emitter keeps it, and says why (<see cref="Keep"/>).</para>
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
    bool Published = false,
    string? PageHash = null,
    int PageBytes = 0,
    SurfacePick? Pick = null,
    SurfaceChoice? Chosen = null,
    DateTime? AnsweredAt = null,
    string? Keep = null)
{
    /// <summary>How long an answered page stays: time to see that the answer arrived, and to change it.</summary>
    internal static readonly TimeSpan AnsweredFor = TimeSpan.FromMinutes(2);
    /// <summary>The same for an interview: its agent may be preparing the next round, which carries on the page's history.</summary>
    internal static readonly TimeSpan InterviewAnsweredFor = TimeSpan.FromHours(1);

    /// <summary>
    /// Whether it has its answer and asks nothing more: submitted, a button pressed, or an interview between rounds or finished.
    /// Never one its terminal waits on, and never a published widget, whose buttons are its controls.
    /// </summary>
    internal bool IsAnswered => !Published && Review is not { State: SurfaceReview.Pending }
        && (Review is { State: SurfaceReview.Submitted } || Chosen is not null || Rests);

    /// <summary>An interview whose round was answered (<c>thinking</c>) or that is finished (<c>done</c>).</summary>
    internal bool Rests => Finished || InterviewStatus(Kind, Data) == "thinking";

    /// <summary>When it closes itself; null while it asks, or when its emitter keeps it.</summary>
    internal DateTime? ClosesAt => Keep is null && AnsweredAt is { } at
        ? at + (InterviewStatus(Kind, Data) is null ? AnsweredFor : InterviewAnsweredFor) : null;

    /// <summary>
    /// An interview that has its answer. No wait puts it up again, only its emitter does: a second wait, or one that had
    /// not heard of a newer round, showed the user the page they had just answered.
    /// </summary>
    internal bool IsAnsweredInterview => InterviewStatus(Kind, Data) is not null && (Review is { State: SurfaceReview.Submitted } || Rests);

    /// <summary>The round an interview's page is on; null for any other surface.</summary>
    internal int? InterviewRound => InterviewStatus(Kind, Data) is not null
        && Data.TryGetProperty("round", out var round) && round.ValueKind == JsonValueKind.Number && round.TryGetInt32(out var n) ? n : null;

    public string Key => SurfaceStore.KeyOf(OwnerProcessId, Id);

    /// <summary>The terminal it is about, when its emitter named one; null: the emitter's own.</summary>
    public Posts.PostTerminal? Terminal { get; init; }

    /// <summary>It has a page, and the page's text is not in its data: it is on disk, or gone from there.</summary>
    internal bool PageOnShelf => PageHash is not null && !Data.TryGetProperty("html", out _);

    /// <summary>Whether <paramref name="other"/> asks the same: a redrawn surface keeps its id and may ask something else.</summary>
    internal bool StillAsks(SurfaceRecord other) => ReferenceEquals(this, other)
        // By what the data says, not by how it is spelled: an update that keeps its values writes the JSON anew.
        || (Kind == other.Kind && Title == other.Title && PageHash == other.PageHash && Actions.SequenceEqual(other.Actions)
            && SameData(other));

    /// <summary>Whether both show the same values and page, wherever the page's text is.</summary>
    internal bool SameData(SurfaceRecord other) => PageHash == other.PageHash && (PageOnShelf == other.PageOnShelf
        ? JsonElement.DeepEquals(Data, other.Data)
        : JsonElement.DeepEquals(Pages.PageJson.WithoutHtml(Data), Pages.PageJson.WithoutHtml(other.Data)));

    /// <summary>bctl's interview app (<c>bctl interview</c>, the <c>interview_*</c> MCP tools).</summary>
    internal const string InterviewApp = "beagle-interview/1";

    /// <summary>
    /// Its emitter says it asks nothing more: an interview redrawn as finished (<c>interview_done</c>, data
    /// <c>status: "done"</c>). A finished surface is not waiting on the user, whatever its last wait left behind.
    /// </summary>
    public bool Finished => IsFinished(Kind, Data);

    /// <summary><see cref="Finished"/>, for a surface held in another form (a post keeps its own copy).</summary>
    internal static bool IsFinished(string kind, JsonElement data) => InterviewStatus(kind, data) == "done";

    /// <summary>What an interview's page says it is doing; null for any other surface.</summary>
    private static string? InterviewStatus(string kind, JsonElement data) =>
        kind == "frame" && data.ValueKind == JsonValueKind.Object
        && data.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.String && app.GetString() == InterviewApp
            ? data.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String ? status.GetString() : ""
            : null;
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

/// <summary>
/// The button the user pressed on a surface (one of its declared <c>event</c> actions), kept with it so every window shows the
/// answer was given, also after a reload. While it stands, another press is refused (<c>answer-given</c>) unless the user
/// says it is a change of mind (<c>surface.action {change: true}</c>). It goes when the surface asks something else, and when its emitter
/// has heard the press and posts the surface again, or waits on it anew.
/// </summary>
/// <param name="EventId">The act that told the emitter.</param>
/// <param name="Before">The button this one replaced, when the user changed their mind.</param>
/// <param name="Label">Its words when it was pressed; <paramref name="BeforeLabel"/> those of the one it replaced.</param>
/// <param name="Values">What was sent with it, masked fields left out: for the record made when the page closes.</param>
/// <param name="Filed">A post has this answer already.</param>
internal sealed record SurfaceChoice(string ActionId, DateTime At, string EventId, string? Label = null, string? Before = null, string? BeforeLabel = null,
    JsonElement? Values = null, bool Filed = false);

/// <summary>
/// A user act on a surface, queued for its owner (<c>surface.waitEvent</c>). Its id is random and never changes: it is
/// what a client acknowledges, across a restart or a live upgrade too. <see cref="Saved"/>: it is on disk
/// (<see cref="Posts.UnheardAnswers"/>), which then decides whether it is still unheard. <see cref="Withheld"/>: the
/// masked fields whose values were not written there (<see cref="Posts.MaskedValues"/>).
/// </summary>
internal sealed record SurfaceEvent(
    string EventId, string SurfaceId, string Type, string? ActionId, JsonElement? Values, DateTime At,
    bool Saved = false, IReadOnlyList<string>? Withheld = null)
{
    /// <summary>The masked fields among <see cref="Values"/>, which hold their values: this daemon's memory is the only place they are.</summary>
    public IReadOnlyList<string>? Masked { get; init; }

    /// <summary>A piece of an answer (an interview's upload), which completes nothing by itself.</summary>
    public bool Partial { get; init; }

    /// <summary>
    /// Saved by a daemon that hands on what nobody hears (<see cref="Posts.AnswerHandoff"/>). What an older one kept may be long settled:
    /// it waits for a resume, as the user was told then.
    /// </summary>
    public bool HandsOn { get; init; }
}

/// <summary>A heard act kept for its masked value only, and since when (<see cref="SurfaceStore.ReadInMailbox"/>).</summary>
internal sealed record HeldValue(SurfaceEvent Act, DateTime Since);

/// <summary>
/// The daemon's surfaces (<see cref="SurfaceRpcHandler"/>): records keyed by owner process and
/// emitter-chosen id, the events users raise on them, and the clients that watch them.
///
/// <para>
/// In memory (a large page's text on disk, held by its surface) and bounded, the way <see cref="ProcessMailboxes"/> is: every limit is checked before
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
internal sealed partial class SurfaceStore
{
    internal const int MaxPayloadBytes = 64 * 1024;
    /// <summary>A published widget's cap: a typed table of up to 500 rows is bigger than a note.</summary>
    internal const int MaxPublishedBytes = 256 * 1024;
    /// <summary>A frame's page sent inside the request itself. A larger one is uploaded in parts (<see cref="Pages.PageUploads"/>).</summary>
    internal const int MaxFrameBytes = 512 * 1024;
    /// <summary>A frame with an uploaded page: the largest page, and the room any surface has beside it.</summary>
    internal const int MaxPagedFrameBytes = Pages.PageUploads.MaxPageBytes + MaxFrameBytes;
    internal const int MaxPerOwner = 32;
    internal const long MaxTotalBytes = 48L * 1024 * 1024;
    internal const int MaxActions = 16;
    internal const int MaxEventsPerOwner = 64;
    internal const int MaxValuesBytes = 16 * 1024;
    internal const double RatePerSecond = 5;
    internal const double RateBurst = 20;
    /// <summary>Most ended records (a gone owner's pinned surfaces) kept at once; the oldest go first.</summary>
    internal const int MaxEnded = 64;
    /// <summary>How long an ended record is kept after its owner went.</summary>
    internal static readonly TimeSpan EndedTtl = TimeSpan.FromHours(24);
    /// <summary>How long a masked value waits for the wait its mail named, from when that mail was read.</summary>
    internal static readonly TimeSpan ValueTtl = TimeSpan.FromHours(1);
    /// <summary>Most such values kept for one owner; the oldest goes first.</summary>
    internal const int MaxHeldValues = 8;

    internal enum PutResult { Ok, TooLarge, TooMany, StoreFull, RateLimited, Closed, PageGone }

    private sealed class Owner
    {
        public readonly Dictionary<string, SurfaceRecord> Surfaces = new(StringComparer.Ordinal);
        public readonly List<SurfaceEvent> Events = [];
        /// <summary>Heard acts whose masked value no wait has returned yet (<see cref="ReadInMailbox"/>), oldest first.</summary>
        public readonly List<HeldValue> Values = [];
        /// <summary>Events in a reply now being written to a client that does not acknowledge; nobody else gets them.</summary>
        public readonly HashSet<string> Claimed = new(StringComparer.Ordinal);
        public TaskCompletionSource Arrived = NewSignal();
        /// <summary>Waits now open, by the surface they wait on ("" for any): an act one of them will take is not mailed.</summary>
        public readonly Dictionary<string, int> WaitingOn = new(StringComparer.Ordinal);
        public double Tokens = RateBurst;
        public DateTime Refilled = DateTime.UtcNow;
        public bool Gone;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Owner> _owners = new(StringComparer.Ordinal);
    private long _totalBytes;
    private long _seq;
    private readonly Func<DateTime> _now;

    /// <summary>
    /// Held over every change that touches the disk and the queue together, so a read of the disk never brings back an
    /// act acknowledged meanwhile. Taken before <see cref="_lock"/>, never inside it.
    /// </summary>
    private readonly object _unheardGate = new();
    /// <summary>Acknowledged acts whose rows could not be removed yet, by owner: never returned again, removal retried.</summary>
    private readonly Dictionary<string, HashSet<string>> _removals = new(StringComparer.Ordinal);

    /// <summary>The acts on disk that no terminal has acknowledged (<see cref="Posts.AnswerDelivery"/> sets it).</summary>
    internal Posts.UnheardAnswers Unheard { get; set; } = new(null);

    /// <summary>Where the text of a large page is while its surface is up (<see cref="Posts.AnswerDelivery"/> sets it).</summary>
    internal Pages.PageShelf Shelf { get; set; } = new(null);

    /// <summary>
    /// The record as it is stored: a large page's text on the shelf, held for it, when it could be saved there. Every record stored has
    /// one hold, which <see cref="LetPageGo"/> ends when it is replaced, removed or was refused. Outside the lock: it writes the page.
    /// </summary>
    private SurfaceRecord Shelve(SurfaceRecord r)
    {
        if (r.PageHash is not { } hash) return r;
        if (r.PageOnShelf) Shelf.Hold(hash);
        else if (r.PageBytes > Pages.PageShelf.MaxInMemory && r.Data.GetProperty("html").GetString() is { } text && Shelf.Hold(hash, text))
            return r with { Data = Pages.PageJson.WithoutHtml(r.Data) };
        return r;
    }

    private void LetPageGo(SurfaceRecord? r)
    {
        if (r is { PageOnShelf: true }) Shelf.LetGo(r.PageHash!);
    }

    /// <summary>The record with its page in its data, read from the disk when it is there; without one when it is gone.</summary>
    internal SurfaceRecord Whole(SurfaceRecord r) =>
        r.PageOnShelf && Shelf.Read(r.PageHash!) is { } html
            ? r with { Data = Pages.PageJson.WithHtml(System.Text.Json.Nodes.JsonNode.Parse(r.Data.GetRawText())!.AsObject(), html) } : r;

    /// <summary>
    /// Whether an ended process ran an agent that can be resumed (<see cref="ConversationFollow.AwaitsResume"/>): an act for
    /// it is saved, and given to the process that resumes it. Must not call back here.
    /// </summary>
    internal Func<string, bool> Awaits { get; set; } = _ => false;

    /// <summary>Acts given to another process (<see cref="Follow"/>), by id: an acknowledgement that comes late still counts.</summary>
    private readonly Dictionary<string, string> _givenTo = new(StringComparer.Ordinal);
    private const int MaxGivenRemembered = 1024;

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
    /// replacement keeps the prior record's review state, which the emitter does not send. <paramref name="update"/>: the emitter
    /// changed part of what is up (<c>surface.update</c>), so what still asks the same is not asked anew.
    /// </summary>
    public (PutResult Result, SurfaceRecord Stored) PutAndGet(SurfaceRecord record, bool byUser = false, bool update = false)
    {
        if (IsTooLarge(record)) return (PutResult.TooLarge, record);
        List<SurfaceRecord> expired = [];
        PutResult result;
        lock (_lock)
            // Before its page is written, which one that is refused again and again would do each time. PutLocked decides.
            if (_owners.TryGetValue(record.OwnerProcessId, out var known) && ((RefusedLocked(known, record.Id, byUser)
                ?? (byUser || Refilled(known) >= 1 ? null : PutResult.RateLimited)) is { } refused)) return (refused, record);
        // An update that leaves the page where it is: only while the surface still shows it is the page sure to be there.
        var leaves = record.PageOnShelf ? record.PageHash : null;
        record = Shelve(record);
        SurfaceRecord? replaced;
        lock (_lock)
        {
            replaced = null;
            result = leaves is not null && PageLocked(record) != leaves ? PutResult.PageGone
                : PutLocked(ref record, byUser, update, expired, out replaced);
            ArmAnsweredLocked();
        }
        LetPageGo(result == PutResult.Ok ? replaced : record);
        Expired(expired, "store full or aged out");
        if (result == PutResult.Ok) Changed?.Invoke(record);
        return (result, record);
    }

    /// <summary>What a stored surface of this kind may weigh. Whether a page came in one request or in parts is the handler's check.</summary>
    internal static int LimitOf(SurfaceRecord r) =>
        r.Kind == "frame" ? MaxPagedFrameBytes : r.Published ? MaxPublishedBytes : MaxPayloadBytes;

    /// <summary>Over its kind's limit; a frame's other data has its own, so a small page leaves no room for a large rest.</summary>
    internal static bool IsTooLarge(SurfaceRecord r) =>
        r.Bytes > LimitOf(r) || r.Kind == "frame" && r.Bytes - r.PageBytes > MaxPagedFrameBytes - Pages.PageUploads.MaxPageBytes;

    internal bool ShowsPage(string hash)
    {
        lock (_lock) return _owners.Values.Any(o => o.Surfaces.Values.Any(r => r.PageHash == hash));
    }

    /// <summary>The page of a surface up now, by its hash (<c>page.read</c>); null when none shows it, or it is gone from the disk.</summary>
    internal string? PageOf(string hash)
    {
        SurfaceRecord? shows;
        lock (_lock) shows = _owners.Values.SelectMany(o => o.Surfaces.Values).FirstOrDefault(r => r.PageHash == hash);
        return shows is null ? null : shows.PageOnShelf ? Shelf.Read(hash) : shows.Data.GetProperty("html").GetString();
    }

    /// <summary>
    /// Changes one surface's review state (<see cref="SurfaceReview"/>) and announces it. Returns the
    /// record before and after, or null when there is no such surface or nothing changed.
    /// </summary>
    public (SurfaceRecord Before, SurfaceRecord After)? SetReview(string ownerProcessId, string id,
        Func<SurfaceRecord, SurfaceReview?> change, bool announce = true) =>
        Change(ownerProcessId, id, r => r with { Review = change(r) }, announce);

    /// <summary>Changes what the user's side of one surface says (<see cref="SurfaceRecord.Review"/>, <see cref="SurfaceRecord.Chosen"/>); as <see cref="SetReview"/>.</summary>
    internal (SurfaceRecord Before, SurfaceRecord After)? Change(string ownerProcessId, string id,
        Func<SurfaceRecord, SurfaceRecord> change, bool announce = true)
    {
        SurfaceRecord before, after;
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerProcessId, out var owner) || !owner.Surfaces.TryGetValue(id, out before!))
                return null;
            var next = change(before);
            if (Equals(next.Review, before.Review) && Equals(next.Chosen, before.Chosen)) return null;
            after = before with { Review = next.Review, Chosen = next.Chosen, Seq = NextSeq() };
            after = after with { AnsweredAt = after.IsAnswered ? _now() : null };
            owner.Surfaces[id] = after;
            ArmAnsweredLocked();
        }
        if (announce) Announce(after);
        return (before, after);
    }

    /// <summary>Tells the windows a surface changed. Never under a lock: it sends.</summary>
    internal void Announce(SurfaceRecord changed) => Changed?.Invoke(changed);

    private string? PageLocked(SurfaceRecord r) =>
        _owners.TryGetValue(r.OwnerProcessId, out var owner) && owner.Surfaces.TryGetValue(r.Id, out var up) ? up.PageHash : null;

    private static PutResult? RefusedLocked(Owner owner, string id, bool byUser) =>
        owner.Gone && !byUser ? PutResult.Closed
        : owner.Surfaces.Count >= MaxPerOwner && !owner.Surfaces.ContainsKey(id) ? PutResult.TooMany : null;

    /// <param name="replaced">What <paramref name="record"/> took the place of, for the caller to let its page go outside the lock.</param>
    private PutResult PutLocked(ref SurfaceRecord record, bool byUser, bool update, List<SurfaceRecord> expired, out SurfaceRecord? replaced)
    {
        replaced = null;
        PruneEndedLocked(expired);
        if (!_owners.TryGetValue(record.OwnerProcessId, out var owner))
        {
            owner = new Owner();
            _owners[record.OwnerProcessId] = owner;
        }
        if (RefusedLocked(owner, record.Id, byUser) is { } refused) return refused;
        owner.Surfaces.TryGetValue(record.Id, out var prior);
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
        // A redraw of the same page before its emitter heard the press keeps the answer on it, and so does an update that asks the
        // same. One that asks something else is a new question, and so is one posted after the press was heard, or answered on its review.
        if (record.Chosen is null && prior is { Chosen: { } chosen, Review: not { State: SurfaceReview.Submitted } } && record.StillAsks(prior)
            && (update || UnheardLocked(owner, chosen.EventId)))
            record = record with { Chosen = chosen, AnsweredAt = prior.AnsweredAt };
        // An update that asks the same (a title's state, a reason to keep it) leaves a submitted answer as it was given.
        else if (update && record.Review is null && prior is { Review.State: SurfaceReview.Submitted } && record.StillAsks(prior))
            record = record with { Review = prior.Review, Chosen = prior.Chosen, AnsweredAt = prior.AnsweredAt };
        // Every redraw of an interview that asks nothing starts its time again: its agent is at work, or has just said its last words.
        record = record with { AnsweredAt = record.IsAnswered ? record.AnsweredAt ?? _now() : null };
        owner.Surfaces[record.Id] = record;
        replaced = prior;
        PickStoredLocked(record, prior);
        _closedAnswered.Remove(record.Key);
        _totalBytes += record.Bytes - (prior?.Bytes ?? 0);
        return PutResult.Ok;
    }

    /// <summary>The act being saved now: it is on its surface already, and joins its owner's queue next (<c>Raise</c>).</summary>
    private string? _joining;

    private bool UnheardLocked(Owner owner, string eventId) => _joining == eventId || owner.Events.Exists(e => e.EventId == eventId);

    /// <summary>Whether this act has not been heard yet; asked under the lock that queues acts, or for one surface's change.</summary>
    internal bool IsUnheard(string ownerProcessId, string eventId)
    {
        lock (_lock) return _owners.TryGetValue(ownerProcessId, out var owner) && UnheardLocked(owner, eventId);
    }

    /// <summary>
    /// Its emitter waits on a surface: it asks the user now. A press it has not heard answers that wait, so that one is left as it
    /// stands, also when it came after the wait looked for one.
    /// </summary>
    internal void Asks(string ownerProcessId, string id, Func<SurfaceReview> review) =>
        Change(ownerProcessId, id, r => r.Review is { State: SurfaceReview.Pending } || (r.Chosen is { } c && IsUnheard(ownerProcessId, c.EventId))
            ? r : r with { Review = review(), Chosen = null });

    /// <summary>Whether <paramref name="ownerProcessId"/> has gone and left surfaces behind.</summary>
    public bool IsOwnerGone(string ownerProcessId)
    {
        lock (_lock) return _owners.TryGetValue(ownerProcessId, out var o) && o.Gone;
    }

    /// <summary>A chat that had ended runs again under its id: it posts again, and what it left pinned stays, closed.</summary>
    internal void RunsAgain(string ownerId)
    {
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerId, out var ended) || !ended.Gone) return;
            // Another owner, not this one revived: a wait of before must still find its own gone.
            var owner = new Owner();
            foreach (var (id, r) in ended.Surfaces) owner.Surfaces[id] = r;
            _owners[ownerId] = owner;
        }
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
        foreach (var r in expired)
        {
            LetPageGo(r);
            Removed?.Invoke(r.OwnerProcessId, r.Id, "expired");
        }
    }

    private bool TakeToken(Owner owner)
    {
        if (Refilled(owner) < 1) return false;
        owner.Tokens -= 1;
        return true;
    }

    private double Refilled(Owner owner)
    {
        var now = _now();
        var elapsed = (now - owner.Refilled).TotalSeconds;
        if (elapsed > 0)
        {
            owner.Tokens = Math.Min(RateBurst, owner.Tokens + elapsed * RatePerSecond);
            owner.Refilled = now;
        }
        return owner.Tokens;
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
        SurfaceRecord? r;
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerProcessId, out var owner) || !owner.Surfaces.Remove(id, out r)) return false;
            _totalBytes -= r.Bytes;
            PickEndedLocked(r, new(PickClosed, Reason: reason));
            if (owner.Gone && owner.Surfaces.Count == 0) _owners.Remove(ownerProcessId);
        }
        LetPageGo(r);
        Removed?.Invoke(ownerProcessId, id, reason);
        return true;
    }

    // ---- answered pages close themselves -----------------------------------------------------------

    private Timer? _answeredTimer;

    /// <summary>The surfaces that closed themselves last, by key: a wait on one would wait for a page nobody sees.</summary>
    private readonly HashSet<string> _closedAnswered = new(StringComparer.Ordinal);
    private const int MaxClosedRemembered = 1024;

    /// <summary>Whether this surface was answered and closed itself, and was not posted again since.</summary>
    internal bool ClosedAnswered(string ownerProcessId, string id)
    {
        lock (_lock) return _closedAnswered.Contains(KeyOf(ownerProcessId, id));
    }

    /// <summary>
    /// An owner's surfaces (or only <paramref name="id"/>) with a press no post has yet, for the caller to file. They count as filed from
    /// here on, so a page that closes itself at this moment does not file the same answer again.
    /// </summary>
    internal IReadOnlyList<SurfaceRecord> TakeUnfiled(string ownerProcessId, string? id = null)
    {
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerProcessId, out var o)) return [];
            List<SurfaceRecord> taken = [.. o.Surfaces.Values.Where(r => !r.Published && r.Chosen is { Filed: false } && (id is null || r.Id == id))];
            foreach (var r in taken) o.Surfaces[r.Id] = r with { Chosen = r.Chosen! with { Filed = true } };
            return taken;
        }
    }

    /// <summary>Some answered surface's time is over (<see cref="Posts.AnswerDelivery.CloseAnswered"/>). Outside the locks.</summary>
    internal Action? AnsweredOver { get; set; }

    /// <summary>Looks again when the next answered surface is due, whether or not its terminal or agent is still there.</summary>
    private void ArmAnsweredLocked()
    {
        DateTime? next = null;
        foreach (var owner in _owners.Values)
            foreach (var r in owner.Surfaces.Values)
                if (r.ClosesAt is { } at && (next is null || at < next)) next = at;
        if (next is not { } due) return;
        _answeredTimer ??= new Timer(BeagleTerm.Utilities.CallbackGuard.ForTimer("answered pages", m => ServerLog.Log(m), () =>
        {
            try { AnsweredOver?.Invoke(); }
            finally { lock (_lock) ArmAnsweredLocked(); }
        }), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var left = due - _now();
        _answeredTimer.Change(left < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : left, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The answered surfaces whose time is over.</summary>
    internal IReadOnlyList<SurfaceRecord> AnsweredDue()
    {
        lock (_lock)
        {
            var now = _now();
            return [.. _owners.Values.SelectMany(o => o.Surfaces.Values).Where(r => r.ClosesAt <= now)];
        }
    }

    /// <summary>
    /// Closes an answered surface, but only as it was seen: one posted again, waited on or answered anew since is another question,
    /// and stays. <paramref name="record"/> files its answer first where no post has it. No answer is being saved meanwhile.
    /// </summary>
    internal bool CloseAnswered(SurfaceRecord seen, Action record)
    {
        lock (_unheardGate)
        {
            lock (_lock)
            {
                if (!_owners.TryGetValue(seen.OwnerProcessId, out var owner) || !owner.Surfaces.TryGetValue(seen.Id, out var now)
                    || !ReferenceEquals(now, seen)) return false;
                owner.Surfaces.Remove(seen.Id);
                if (_closedAnswered.Count >= MaxClosedRemembered) _closedAnswered.Clear();
                _closedAnswered.Add(seen.Key);
                _totalBytes -= seen.Bytes;
                if (owner.Gone && owner.Surfaces.Count == 0) _owners.Remove(seen.OwnerProcessId);
            }
        }
        try { record(); }
        finally
        {
            // After its answer is filed: that post shows the same page.
            LetPageGo(seen);
            Removed?.Invoke(seen.OwnerProcessId, seen.Id, "answered");
        }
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
            if (owner.Events.Count(e => e.Saved) is > 0 and var unheard)
                ServerLog.Log($"surface: {ownerProcessId} ended with {unheard} unread act(s) of the user's; they stay on disk");
            owner.Events.Clear();
            owner.Values.Clear();
            wake = owner.Arrived;
            foreach (var r in owner.Surfaces.Values.ToList())
            {
                PickEndedLocked(r, new(PickClosed, Reason: "owner-exited"));
                if (r.Placement == "pinned" || r.Published)
                {
                    // Nothing is waiting on an ended record: the handler archived a pending review first.
                    var c = r with { State = "closed", Actions = [], Seq = NextSeq(), UpdatedAt = _now(), Review = null, Pick = null };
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
        foreach (var r in removed)
        {
            LetPageGo(r);
            Removed?.Invoke(ownerProcessId, r.Id, "owner-exited");
        }
        foreach (var c in closed.Where(c => !expired.Contains(c))) Changed?.Invoke(c);
        Expired(expired, "over the cap");
    }

    internal enum RaiseResult { Queued, NoOwner, Full, NotSaved, Answered, Changed }

    /// <summary>Queues a user act for the owner, in memory only. False when the owner is gone or its queue is full.</summary>
    public bool Raise(string ownerProcessId, string surfaceId, string type, string? actionId, JsonElement? values, bool liveOwner = false) =>
        Raise(ownerProcessId, surfaceId, type, actionId, values, liveOwner, save: null) == RaiseResult.Queued;

    /// <summary>
    /// Queues a user act for the owner.
    /// <paramref name="liveOwner"/>: the caller knows the process is alive (a notice's answer, whose poster may
    /// never have posted a surface), so an owner with nothing here yet gets a queue; its exit removes it as any.
    /// <paramref name="save"/> writes it to disk first; when that fails nothing is queued, unless
    /// <paramref name="mustSave"/> is false. <paramref name="wake"/> false: the caller wakes the waiters
    /// (<see cref="Wake"/>) once the rest of what the act means is recorded.
    /// <paramref name="ownerNow"/>, asked once no hand-over of acts can come in between (<see cref="Follow"/>): whose the
    /// act is now, when its question may have moved to the process that resumed the one that asked.
    /// An ended owner whose agent can be resumed (<see cref="Awaits"/>) has no queue: the act is only saved.
    /// <paramref name="answered"/>, asked under the same lock that queues the act: whether the owner's question has its
    /// answer already. Of two answers at once, the second one to get here finds the first one's and is not queued.
    /// <paramref name="masked"/>, asked once it is saved: the fields whose values were left out there.
    /// </summary>
    internal RaiseResult Raise(string ownerProcessId, string surfaceId, string type, string? actionId, JsonElement? values, bool liveOwner,
        Func<SurfaceEvent, Posts.UnheardAnswers.AddResult>? save, bool mustSave = true, bool wake = true, Func<string>? ownerNow = null,
        Func<string, bool>? answered = null, Func<IReadOnlyList<string>?>? masked = null)
    {
        var e = new SurfaceEvent("e-" + Guid.NewGuid().ToString("N")[..16], surfaceId, type, actionId, values?.Clone(), _now());
        lock (_unheardGate)
        {
            if (ownerNow?.Invoke() is { } now && now != ownerProcessId) (ownerProcessId, liveOwner) = (now, true);
            if (answered?.Invoke(ownerProcessId) == true) return RaiseResult.Answered;
            if (save is not null && Unheard.IsDurable && Awaits(ownerProcessId))
                return AfterSave(save(e));
            SyncLocked(ownerProcessId, create: liveOwner);
            lock (_lock)
            {
                if (!_owners.TryGetValue(ownerProcessId, out var owner))
                {
                    if (!liveOwner) return RaiseResult.NoOwner;
                    _owners[ownerProcessId] = owner = new Owner();
                }
                if (owner.Gone) return RaiseResult.NoOwner;
                if (owner.Events.Count >= MaxEventsPerOwner) return RaiseResult.Full;
            }
            if (save is not null)
            {
                Posts.UnheardAnswers.AddResult saved;
                lock (_lock) _joining = e.EventId;
                try { saved = save(e); }
                catch
                {
                    lock (_lock) _joining = null;
                    throw;
                }
                if (saved == Posts.UnheardAnswers.AddResult.Added) e = e with { Saved = Unheard.IsDurable, Masked = masked?.Invoke() };
                else if (mustSave)
                {
                    lock (_lock) _joining = null;
                    return AfterSave(saved);
                }
            }
            lock (_lock)
            {
                _joining = null;
                // An owner that went while it was written cannot hear it; what was saved stays on disk.
                if (_owners.TryGetValue(ownerProcessId, out var owner) && !owner.Gone) owner.Events.Add(e);
            }
        }
        if (wake) Wake(ownerProcessId);
        return RaiseResult.Queued;
    }

    /// <summary>Reads once no act is being saved: one that began before this is recorded in all it changes.</summary>
    internal T WithAnswersSaved<T>(Func<T> read) { lock (_unheardGate) return read(); }

    private static RaiseResult AfterSave(Posts.UnheardAnswers.AddResult saved) => saved switch
    {
        Posts.UnheardAnswers.AddResult.Added => RaiseResult.Queued,
        Posts.UnheardAnswers.AddResult.Full => RaiseResult.Full,
        Posts.UnheardAnswers.AddResult.Changed => RaiseResult.Changed,
        _ => RaiseResult.NotSaved,
    };

    /// <summary>Wakes whoever waits on this owner's acts.</summary>
    internal void Wake(string ownerProcessId)
    {
        TaskCompletionSource arrived;
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerProcessId, out var owner)) return;
            arrived = owner.Arrived;
            owner.Arrived = NewSignal();
        }
        arrived.TrySetResult();
    }

    /// <summary>
    /// Brings this owner's queue in step with the disk: acts saved by a daemon before this one (a crash, a live
    /// upgrade) are queued, and ones acknowledged there are dropped. Under <see cref="_unheardGate"/>.
    /// <paramref name="create"/> false: a process with nothing here (it has ended) gets no queue back.
    /// </summary>
    private void SyncLocked(string ownerProcessId, bool create = true)
    {
        if (!Unheard.IsDurable) return;
        if (_removals.TryGetValue(ownerProcessId, out var failed) && Unheard.Remove(ownerProcessId, failed))
        {
            _removals.Remove(ownerProcessId);
            failed = null;
        }
        if (Unheard.Read(ownerProcessId) is not { } rows) return;
#if STATEWALK_SEAMS
        StatewalkSeams.At("surface.unheard.read");
#endif
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerProcessId, out var owner))
            {
                if (rows.Count == 0 || !create) return;
                _owners[ownerProcessId] = owner = new Owner();
            }
            if (owner.Gone) return;
            var onDisk = rows.Select(r => r.EventId).ToHashSet(StringComparer.Ordinal);
            owner.Events.RemoveAll(e => e.Saved && !onDisk.Contains(e.EventId));
            var held = owner.Events.Select(e => e.EventId).ToHashSet(StringComparer.Ordinal);
            var missing = rows.Where(r => !held.Contains(r.EventId) && failed?.Contains(r.EventId) != true).ToList();
            if (missing.Count == 0) return;
            owner.Events.AddRange(missing);
            var ordered = owner.Events.OrderBy(e => e.At).ToList();
            owner.Events.Clear();
            owner.Events.AddRange(ordered);
        }
    }

    /// <summary>
    /// The owner's unheard acts (only those for <paramref name="surfaceId"/> when given), in the order the user did
    /// them. With <paramref name="wait"/>, waits for the first; empty on timeout or once the owner is gone. They STAY
    /// queued until <see cref="Heard"/>. <paramref name="claim"/>: for a client that never acknowledges: nobody else
    /// gets them until the caller says how its reply went, <see cref="Heard"/> or <see cref="Release"/>.
    /// </summary>
    internal async Task<IReadOnlyList<SurfaceEvent>> OfferEventsAsync(string ownerProcessId, string? surfaceId,
        TimeSpan wait, bool claim, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + wait;
        lock (_unheardGate) SyncLocked(ownerProcessId);
        var on = surfaceId ?? "";
        Owner? counted = null;
        try
        {
        while (true)
        {
            Task arrived;
            lock (_lock)
            {
                // Its owner ended while it waited. The store may have let go of it since, and must not begin a new one here.
                if (counted is { Gone: true }) return [];
                if (!_owners.TryGetValue(ownerProcessId, out var owner))
                {
                    if (wait <= TimeSpan.Zero) return [];
                    owner = new Owner();
                    _owners[ownerProcessId] = owner;
                }
                if (owner.Gone) return [];
                if (counted is null && wait > TimeSpan.Zero)
                {
                    counted = owner;
                    owner.WaitingOn[on] = owner.WaitingOn.GetValueOrDefault(on) + 1;
                }
                var offered = owner.Events.Where(e => (surfaceId is null || e.SurfaceId == surfaceId) && !owner.Claimed.Contains(e.EventId)).ToList();
                if (surfaceId is not null && owner.Values.Count > 0)
                {
                    ExpireValuesLocked();
                    offered.AddRange(owner.Values.Select(v => v.Act).Where(e => e.SurfaceId == surfaceId && !owner.Claimed.Contains(e.EventId)));
                    offered.Sort((a, b) => a.At.CompareTo(b.At));
                }
                if (offered.Count > 0)
                {
                    if (claim) owner.Claimed.UnionWith(offered.Select(e => e.EventId));
                    return offered;
                }
                // Out of time: it stops counting as open in the same step as it looked, so an act after this look is mailed.
                if (DateTime.UtcNow >= deadline)
                {
                    LeaveLocked();
                    return [];
                }
                arrived = owner.Arrived.Task;
            }
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) continue;
            try { await arrived.WaitAsync(remaining, ct).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
        }
        finally
        {
            lock (_lock) LeaveLocked();
        }

        void LeaveLocked()
        {
            if (counted is null) return;
            if (counted.WaitingOn.GetValueOrDefault(on) <= 1) counted.WaitingOn.Remove(on);
            else counted.WaitingOn[on]--;
            counted = null;
        }
    }

    /// <summary>Whether a wait is open now that will take an act on <paramref name="surfaceId"/> of <paramref name="ownerProcessId"/>.</summary>
    internal bool IsWaitedOn(string ownerProcessId, string surfaceId)
    {
        lock (_lock)
            return _owners.TryGetValue(ownerProcessId, out var o) && (o.WaitingOn.ContainsKey(surfaceId) || o.WaitingOn.ContainsKey(""));
    }

    /// <summary>Raised, outside the lock, with acts whose reply was lost (<see cref="Release"/>): nobody is waiting for them now.</summary>
    internal Action<string, IReadOnlyList<SurfaceEvent>>? ReleasedActs { get; set; }

    /// <summary>
    /// Raised, outside every lock, with acts their owner has now heard here (a wait, an ack, a drain): the copy of each in its
    /// mailbox (<see cref="Posts.AnswerMail"/>) is not news any more.
    /// </summary>
    internal Action<string, IReadOnlyCollection<string>>? HeardActs { get; set; }

    /// <summary>Whether the owner, a live process, still has this act to hear.</summary>
    internal bool Holds(string ownerProcessId, string eventId)
    {
        lock (_unheardGate)
        {
            SyncLocked(ownerProcessId);
            lock (_lock) return _owners.TryGetValue(ownerProcessId, out var o) && o.Events.Exists(e => e.EventId == eventId);
        }
    }

    /// <summary>The owner has these acts: they are never offered again. Ids it does not hold are ignored.</summary>
    internal void Heard(string ownerProcessId, IReadOnlyCollection<string> eventIds)
    {
        if (eventIds.Count == 0) return;
        lock (_unheardGate) // whole, against ReadInMailbox: it must not keep the value of an act that is acknowledged meanwhile
        {
            lock (_lock)
                foreach (var o in _owners.Values) o.Values.RemoveAll(v => eventIds.Contains(v.Act.EventId));
            HeardLocked(ownerProcessId, eventIds);
        }
        HeardActs?.Invoke(ownerProcessId, eventIds);
    }

    /// <summary>
    /// The owner read these acts as mail (<see cref="Posts.AnswerMail"/>): they are heard, here and on disk. The message only names
    /// a masked field, and this memory is the only place its value is. So the value stays for the wait the message names, one on
    /// that very surface, until it is returned, the surface is posted again, or <see cref="ValueTtl"/> is over.
    /// </summary>
    internal void ReadInMailbox(string ownerProcessId, IReadOnlyList<string> eventIds)
    {
        if (eventIds.Count == 0) return;
        lock (_unheardGate)
        {
            List<(Owner Owner, SurfaceEvent Act)> masked;
            lock (_lock)
                masked = [.. _owners.Values.SelectMany(o => o.Events.Where(e => e.Masked is { Count: > 0 } && eventIds.Contains(e.EventId)).Select(e => (o, e)))];
            HeardLocked(ownerProcessId, eventIds);
            lock (_lock)
            {
                foreach (var (owner, act) in masked)
                    if (!owner.Gone) HoldValueLocked(owner, new(act with { Saved = false }, _now()));
                ExpireValuesLocked();
            }
            // A wait that began while the act was gone and its value not yet kept looks again.
            if (masked.Count > 0) Wake(ownerProcessId);
        }
        HeardActs?.Invoke(ownerProcessId, eventIds);
    }

    private static void HoldValueLocked(Owner owner, HeldValue value)
    {
        owner.Values.Add(value);
        if (owner.Values.Count > MaxHeldValues) owner.Values.RemoveAt(0);
    }

    /// <summary>
    /// The surface asks something new: a wait on it must not take the value given before. An act whose mail is not read yet
    /// stays unheard, but reading that mail then keeps nothing (<see cref="SurfaceEvent.Masked"/> empty, not null: null is
    /// an older donor's, which <see cref="ImportEvents"/> fills in).
    /// </summary>
    internal void DropValues(string ownerProcessId, string surfaceId)
    {
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerProcessId, out var owner)) return;
            owner.Values.RemoveAll(v => v.Act.SurfaceId == surfaceId);
            for (var i = 0; i < owner.Events.Count; i++)
                if (owner.Events[i] is { Masked.Count: > 0 } e && e.SurfaceId == surfaceId) owner.Events[i] = e with { Masked = [] };
        }
    }

    /// <summary>Whether this act was heard as mail and only its masked value is still here.</summary>
    internal bool IsHeldValue(string ownerProcessId, string eventId)
    {
        lock (_lock) return _owners.TryGetValue(ownerProcessId, out var o) && o.Values.Exists(v => v.Act.EventId == eventId);
    }

    private Timer? _valueTimer;

    /// <summary>Drops the values nobody waited for in time, and looks again when the next one is due.</summary>
    private void ExpireValuesLocked()
    {
        var now = _now();
        DateTime? oldest = null;
        foreach (var (id, owner) in _owners)
        {
            var late = owner.Values.RemoveAll(v => v.Since <= now - ValueTtl);
            if (late > 0) ServerLog.Log($"surface: dropped {late} masked value(s) given to {id}: no wait took them within {ValueTtl.TotalMinutes:0} minutes of their mail being read");
            foreach (var v in owner.Values)
                if (oldest is null || v.Since < oldest) oldest = v.Since;
        }
        if (oldest is not { } since) return;
        var due = since + ValueTtl - now;
        _valueTimer ??= new Timer(BeagleTerm.Utilities.CallbackGuard.ForTimer("masked value expiry", m => ServerLog.Log(m), () => { lock (_lock) ExpireValuesLocked(); }), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _valueTimer.Change(due < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : due > ValueTtl ? ValueTtl : due, Timeout.InfiniteTimeSpan);
    }

    private void HeardLocked(string ownerProcessId, IReadOnlyCollection<string> eventIds)
    {
        lock (_unheardGate)
        {
            foreach (var given in eventIds.Where(id => _givenTo.TryGetValue(id, out var to) && to != ownerProcessId)
                         .GroupBy(id => _givenTo[id]).ToList())
                HeardLocked(given.Key, given.ToArray());
            // An id this daemon does not hold may still be on disk (acknowledged right after a restart).
            HashSet<string> saved;
            lock (_lock)
                saved = eventIds.Where(id => !_owners.TryGetValue(ownerProcessId, out var o)
                    || o.Events.FirstOrDefault(e => e.EventId == id) is not { Saved: false }).ToHashSet(StringComparer.Ordinal);
            if (saved.Count > 0 && Unheard.IsDurable && !Unheard.Remove(ownerProcessId, saved))
            {
                if (_removals.TryGetValue(ownerProcessId, out var waiting)) waiting.UnionWith(saved);
                else _removals[ownerProcessId] = saved;
            }
            lock (_lock)
            {
                if (!_owners.TryGetValue(ownerProcessId, out var owner)) return;
                owner.Events.RemoveAll(e => eventIds.Contains(e.EventId));
                owner.Claimed.ExceptWith(eventIds);
            }
        }
    }

    /// <summary>The reply that claimed these acts was lost: they are offered again.</summary>
    internal void Release(string ownerProcessId, IReadOnlyCollection<string> eventIds)
    {
        List<SurfaceEvent> released;
        lock (_lock)
        {
            if (!_owners.TryGetValue(ownerProcessId, out var owner)) return;
            owner.Claimed.ExceptWith(eventIds);
            released = owner.Events.FindAll(e => eventIds.Contains(e.EventId));
        }
        Wake(ownerProcessId);
        if (released.Count > 0) ReleasedActs?.Invoke(ownerProcessId, released);
    }

    /// <summary>
    /// What the user did on one surface id is about to be written to who waits for it: until the result says how that went
    /// (<see cref="Given.Heard"/>, <see cref="Given.Lost"/>) nobody else is given it, here or in the mailbox. A reader of the reply may ask at once.
    /// </summary>
    internal Given Giving(string ownerProcessId, string surfaceId)
    {
        string[] ids;
        lock (_unheardGate)
        {
            SyncLocked(ownerProcessId, create: false);
            lock (_lock)
            {
                if (!_owners.TryGetValue(ownerProcessId, out var owner)) return new(this, ownerProcessId, []);
                ids = owner.Events.Where(e => e.SurfaceId == surfaceId && !owner.Claimed.Contains(e.EventId)).Select(e => e.EventId).ToArray();
                owner.Claimed.UnionWith(ids);
            }
        }
        return new(this, ownerProcessId, ids);
    }

    /// <summary>Acts already claimed (<see cref="OfferEventsAsync"/>) are about to be written: as <see cref="Giving(string, string)"/>.</summary>
    internal Given Giving(string ownerProcessId, string[] claimed) => new(this, ownerProcessId, claimed);

    /// <summary>
    /// Acts in a reply that is being written. It ends with exactly the acts it began with: their owner may end meanwhile, and
    /// another wait may be giving others.
    /// </summary>
    internal sealed class Given
    {
        private readonly SurfaceStore _store;
        private readonly string _owner;
        private readonly string[] _ids;
        private readonly IDisposable? _mail;

        internal Given(SurfaceStore store, string owner, string[] ids)
        {
            (_store, _owner, _ids) = (store, owner, ids);
            _mail = ids.Length > 0 ? store.HoldMail?.Invoke(ids) : null;
        }

        /// <summary>The reply was read: the acts are heard, and their messages are not news any more.</summary>
        internal void Heard()
        {
            _store.Heard(_owner, _ids);
            _mail?.Dispose();
        }

        /// <summary>The reply reached nobody: the acts are offered again, and mailed. The mailbox takes them again first.</summary>
        internal void Lost()
        {
            _mail?.Dispose();
            if (_ids.Length > 0) _store.Release(_owner, _ids);
        }
    }

    /// <summary>Keeps these acts out of the mailbox until disposed (<see cref="Given"/>). Called outside the lock.</summary>
    internal Func<IReadOnlyCollection<string>, IDisposable>? HoldMail { get; set; }

    /// <summary>Whether a reply carrying this act is being written now: it is mailed if that reply is lost (<see cref="ReleasedActs"/>).</summary>
    internal bool IsBeingGiven(string ownerProcessId, string eventId)
    {
        lock (_lock) return _owners.TryGetValue(ownerProcessId, out var o) && o.Claimed.Contains(eventId);
    }

    /// <summary>A wait on one surface id ended with nobody to give its outcome to: what no other wait is giving is mailed (<see cref="ReleasedActs"/>).</summary>
    internal void NotHeard(string ownerProcessId, string surfaceId)
    {
        List<SurfaceEvent> left;
        lock (_unheardGate)
        {
            SyncLocked(ownerProcessId, create: false);
            lock (_lock)
                left = _owners.TryGetValue(ownerProcessId, out var owner)
                    ? owner.Events.FindAll(e => e.SurfaceId == surfaceId && !owner.Claimed.Contains(e.EventId)) : [];
        }
        if (left.Count > 0) ReleasedActs?.Invoke(ownerProcessId, left);
    }

    /// <summary>Takes the owner's acts and counts them as heard at once (<see cref="OfferEventsAsync"/>, then <see cref="Heard"/>).</summary>
    public async Task<IReadOnlyList<SurfaceEvent>> TakeEventsAsync(string ownerProcessId, string? surfaceId,
        TimeSpan wait, CancellationToken ct)
    {
        var taken = await OfferEventsAsync(ownerProcessId, surfaceId, wait, claim: true, ct).ConfigureAwait(false);
        Heard(ownerProcessId, taken.Select(e => e.EventId).ToArray());
        return taken;
    }

    /// <summary>Removes the owner's queued events for one surface id, unread (a question taken back, or its answer read elsewhere).</summary>
    /// <param name="keepMail">The question was asked again (same key): a wait must not take the old answer, but the asker still
    /// reads it in its mailbox, said to answer the earlier question (<see cref="Posts.AnswerMail"/>).</param>
    public int Drain(string ownerProcessId, string surfaceId, bool keepMail = false)
    {
        string[] ids;
        lock (_unheardGate)
        {
            SyncLocked(ownerProcessId);
            lock (_lock)
                ids = _owners.TryGetValue(ownerProcessId, out var owner)
                    ? owner.Events.Where(e => e.SurfaceId == surfaceId).Select(e => e.EventId).ToArray() : [];
            DropValues(ownerProcessId, surfaceId);
            if (ids.Length > 0) HeardLocked(ownerProcessId, ids);
        }
        if (ids.Length > 0 && !keepMail) HeardActs?.Invoke(ownerProcessId, ids);
        return ids.Length;
    }

    /// <summary>Whether a surface of another terminal, still up, is about <paramref name="processId"/>.</summary>
    internal bool LeadsTo(string processId)
    {
        lock (_lock)
            return _owners.Any(o => o.Key != processId && !o.Value.Gone && o.Value.Surfaces.Values.Any(r => r.Terminal?.ProcessId == processId));
    }

    /// <summary>
    /// What <paramref name="from"/> asked the user and has not heard becomes <paramref name="to"/>'s, the process that
    /// resumed its agent (<see cref="ConversationFollow"/>): its open questions and their answers, on disk first
    /// (<see cref="Posts.PostStore.Follow"/>), under the gate every answer is saved in, so one that is being given goes to
    /// whoever has the question. False when nothing was moved: it could not be saved, or a reply carrying an act to
    /// <paramref name="from"/> is being written.
    /// </summary>
    internal bool Follow(string from, string to, Posts.PostStore posts, string? paneId)
    {
        IReadOnlyList<Posts.Post> changed;
        List<string> surfaces = [];
        List<(string Owner, string Id)> about = [];
        lock (_unheardGate)
        {
            lock (_lock)
                if (_owners.TryGetValue(from, out var busy) && busy.Claimed.Count > 0) return false;
            if (_removals.TryGetValue(from, out var heard))
            {
                if (!Unheard.Remove(from, heard)) return false;
                _removals.Remove(from);
            }
            SyncLocked(from, create: false);
            SyncLocked(to);
            if (posts.Follow(from, to, paneId) is not { } moved) return false;
            changed = moved;
            moved = [.. moved.Where(p => p.From.ProcessId == to)]; // the rest are others', which only name their earlier asker
            lock (_lock)
            {
                if (_owners.TryGetValue(from, out var source))
                {
                    var asksAgain = moved.Where(p => p.State == Posts.Post.Withdrawn).Select(p => p.AnswerThread).ToHashSet(StringComparer.Ordinal);
                    var acts = source.Events.Where(e => e.Saved && !asksAgain.Contains(e.SurfaceId)).ToList();
                    source.Events.RemoveAll(e => e.Saved);
                    var values = source.Values.Where(v => !asksAgain.Contains(v.Act.SurfaceId)).ToList();
                    source.Values.Clear();
                    if (acts.Count + values.Count > 0)
                    {
                        if (!_owners.TryGetValue(to, out var target)) _owners[to] = target = new Owner();
                        foreach (var v in values) HoldValueLocked(target, v);
                        var all = target.Events.Concat(acts).OrderBy(e => e.At).ToList();
                        target.Events.Clear();
                        target.Events.AddRange(all);
                        if (_givenTo.Count + acts.Count > MaxGivenRemembered) _givenTo.Clear();
                        foreach (var e in acts) _givenTo[e.EventId] = to;
                    }
                    if (!source.Gone) surfaces = [.. moved.Select(p => p.AnswerThread).Where(source.Surfaces.ContainsKey)];
                }
                // Whoever shows it: a surface about the terminal that ended is about the one its agent goes on in.
                foreach (var (process, owner) in _owners)
                    foreach (var r in owner.Surfaces.Values.Where(r => r.Terminal?.ProcessId == from).ToList())
                    {
                        owner.Surfaces[r.Id] = r with { Terminal = r.Terminal! with { ProcessId = to, PaneId = paneId }, Seq = NextSeq() };
                        about.Add((process, r.Id));
                    }
            }
            SyncLocked(to);
        }
        // The question is in the Inbox, answerable; its old place beside a terminal whose agent has left is not.
        foreach (var id in surfaces) Remove(from, id, "withdrawn");
        foreach (var p in changed) posts.Announce(p);
        foreach (var (owner, id) in about)
            if (Get(owner, id) is { } now) Announce(now); // as it is now: one closed meanwhile stays closed
        Wake(from);
        Wake(to);
        return true;
    }

    /// <summary>Whether an ended owner still has this act to hear: not when a reply carries it, nor when it was heard and only its row is left.</summary>
    internal bool Owes(string ownerProcessId, string eventId)
    {
        lock (_unheardGate)
        {
            if (_removals.TryGetValue(ownerProcessId, out var heard) && heard.Contains(eventId)) return false;
            lock (_lock) return !_owners.TryGetValue(ownerProcessId, out var o) || !o.Claimed.Contains(eventId);
        }
    }

    /// <summary>
    /// Acts of <paramref name="from"/>, which has ended, went on to a backlog item (<see cref="Posts.AnswerHandoff"/>): on disk first, under
    /// the gate every act is saved and heard in, and then nobody is offered them. False when it could not be saved.
    /// </summary>
    internal bool HandOn(string from, IReadOnlyCollection<string> acts, Posts.PostStore posts, IReadOnlyCollection<string> answered, Posts.PostHanded to)
    {
        IReadOnlyList<Posts.Post> changed;
        lock (_unheardGate)
        {
            if (posts.HandOn(from, acts, answered, to) is not { } marked) return false;
            changed = marked;
            lock (_lock)
                if (_owners.TryGetValue(from, out var owner))
                {
                    owner.Events.RemoveAll(e => acts.Contains(e.EventId));
                    owner.Values.RemoveAll(v => acts.Contains(v.Act.EventId));
                }
        }
        foreach (var p in changed) posts.Announce(p);
        HeardActs?.Invoke(from, acts);
        return true;
    }

    /// <summary>
    /// The terminals were served by a daemon that knows nothing of the acts on disk (an older build, after a rollback):
    /// what it handed over is the truth, and rows left from before it may have been heard there.
    /// </summary>
    internal void ForgetSaved(IEnumerable<string> ownerProcessIds)
    {
        if (!Unheard.IsDurable) return;
        lock (_unheardGate)
            foreach (var id in ownerProcessIds)
                if (Unheard.Read(id) is { Count: > 0 } rows && Unheard.RemoveOwner(id))
                    ServerLog.Log($"live-upgrade: dropped {rows.Count} saved act(s) for {id}: the server that held it did not keep them in step");
    }

    /// <summary>
    /// A live upgrade's copy of one owner's surfaces and the acts queued for it, or null when it has none. The donor
    /// keeps its own: until the successor serves, the handover can still fall back. Pages go along whole, as an older successor
    /// expects them; one that has a shelf puts them there again.
    /// </summary>
    internal LiveUpgrade.HandedSurfaceOwner? ExportOwner(string ownerProcessId) =>
        DescribeOwner(ownerProcessId) is { } owner ? owner with { Records = [.. owner.Records.Select(Whole)] } : null;

    private LiveUpgrade.HandedSurfaceOwner? DescribeOwner(string ownerProcessId)
    {
        lock (_lock)
        {
            var endedPicks = EndedPicksLocked(ownerProcessId);
            if (!_owners.TryGetValue(ownerProcessId, out var owner))
                return endedPicks is null ? null : new LiveUpgrade.HandedSurfaceOwner(ownerProcessId, [], []) { EndedPicks = endedPicks };
            if (owner.Gone) return null;
            if (owner.Surfaces.Count == 0 && owner.Events.Count == 0 && owner.Values.Count == 0 && endedPicks is null) return null;
            return new LiveUpgrade.HandedSurfaceOwner(ownerProcessId,
                owner.Surfaces.Values.OrderBy(r => r.Seq).ToList(), owner.Events.ToList())
            { Values = owner.Values.Count > 0 ? owner.Values.ToList() : null, EndedPicks = endedPicks };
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
        List<SurfaceRecord> expired = [], left = [];
        // Whoever waited for the answer to a consent question was connected to the donor, so here nobody could take it.
        List<SurfaceRecord> records = [.. handed.Records.Where(r => r is not null && r.OwnerProcessId == handed.OwnerProcessId && !UserConsent.IsConsent(r))
            .Select(Shelve)];
        lock (_lock)
        {
            foreach (var p in handed.EndedPicks ?? []) RememberEndLocked(handed.OwnerProcessId, p.Id, p.End);
            foreach (var r in records)
            {
                var record = r with { Seq = NextSeq() };
                // An older donor does not say so, but what was submitted is on its post.
                if (record is { Review.State: SurfaceReview.Submitted, Chosen: { Filed: false } given }) record = record with { Chosen = given with { Filed = true } };
                if (IsTooLarge(record) || PutLocked(ref record, byUser: true, update: false, expired, out var replaced) != PutResult.Ok)
                {
                    left.Add(r);
                    ServerLog.Log($"live-upgrade: surface {r.Id} of {handed.OwnerProcessId} did not fit; not carried");
                    continue;
                }
                stored.Add(record);
                if (replaced is not null) left.Add(replaced);
            }
            ArmAnsweredLocked();
        }
        foreach (var r in left) LetPageGo(r);
        ImportEvents(handed);
        Expired(expired, "store full or aged out");
        foreach (var r in stored) Changed?.Invoke(r);
        return stored.Count;
    }

    /// <summary>
    /// The handed acts, under the ids they had. For one the donor saved, the disk decides: no longer there means it was
    /// acknowledged after the donor described it. The handed copy is still the one used, since it has the masked
    /// values the disk does not. The rest (a part of an upload, an older donor's) are queued in memory as they came.
    /// </summary>
    private void ImportEvents(LiveUpgrade.HandedSurfaceOwner handed)
    {
        if (handed.Events.Count == 0 && handed.Values is not { Count: > 0 }) return;
        lock (_unheardGate)
        {
            SyncLocked(handed.OwnerProcessId);
            lock (_lock)
            {
                if (!_owners.TryGetValue(handed.OwnerProcessId, out var owner)) _owners[handed.OwnerProcessId] = owner = new Owner();
                foreach (var e in handed.Events)
                {
                    var at = owner.Events.FindIndex(x => x.EventId == e.EventId);
                    // An older donor does not say which values are masked; the row does.
                    if (at >= 0) owner.Events[at] = e with { Saved = owner.Events[at].Saved, Masked = e.Masked ?? owner.Events[at].Withheld };
                    else if (e.Saved && Unheard.IsDurable)
                    {
                        // Heard on the donor after it exported: by a wait, which has the value, or as mail, whose value stayed there.
                        // Which one is not known, and a used password must not be given out again, so it is not kept.
                        if (e.Masked is { Count: > 0 })
                            ServerLog.Log($"live-upgrade: an act on {handed.OwnerProcessId}/{e.SurfaceId} was heard during the upgrade; its masked value is not carried");
                        continue;
                    }
                    else if (owner.Events.Count < MaxEventsPerOwner) owner.Events.Add(e with { Saved = false });
                    else ServerLog.Log($"live-upgrade: an act on {handed.OwnerProcessId}/{e.SurfaceId} did not fit; not carried");
                }
                var ordered = owner.Events.OrderBy(e => e.At).ToList();
                owner.Events.Clear();
                owner.Events.AddRange(ordered);
                foreach (var v in handed.Values ?? []) HoldValueLocked(owner, v);
                ExpireValuesLocked();
            }
        }
        Wake(handed.OwnerProcessId);
    }

    /// <summary>Test seam: bytes held.</summary>
    internal long TotalBytes { get { lock (_lock) return _totalBytes; } }

    /// <summary>Test seam: queued events for an owner.</summary>
    internal int EventCount(string ownerProcessId)
    {
        lock (_lock) return _owners.TryGetValue(ownerProcessId, out var o) ? o.Events.Count : 0;
    }
}
