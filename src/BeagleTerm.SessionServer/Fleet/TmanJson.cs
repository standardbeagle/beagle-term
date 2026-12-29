using System.Text.Json;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>A cost or a budget in tman's units. <see cref="Slots"/> is null where tman has no count budgets.</summary>
internal sealed record TmanCost(double Cores, long MemMb, int? Slots = null);

/// <summary>A run or hold as tman reports it — the program NAME only, never its arguments.</summary>
internal sealed record TmanEntry(
    string Id,
    string State,          // waiting | running | held (an admitted hold) | exited — tman's "queued" is waiting
    string? Name,
    string? Program,
    string? Queue,
    double? Cores,
    long? MemMb,
    int? Slots,
    double? PeakCores,
    long? PeakMemMb,
    DateTimeOffset? QueuedAt,
    DateTimeOffset? AdmittedAt,
    int? Position,
    bool Hold,
    bool Service,
    bool Exclusive,
    IReadOnlyDictionary<string, string> Labels,
    string? AgentSession,
    int? Pid,
    double? CurrentCores = null,   // cores the run's process tree kept busy over tman's latest 1s sample
    double? CpuSeconds = null,     // cpu the tree used since its first sample (ls --json); the mean over a poll interval is its delta
    string? Repo = null,           // the run's repository: its `repo` label, else the last segment of its project root or cwd
    int? RunnerPid = null,         // the `tman run` process that supervises it (its environment is the starter's too)
    long? CurrentMemMb = null,     // the tree's memory at tman's latest sample
    string? ParentId = null,       // the run this one is nested in (a `tman run` inside another run's tree: the tman shims)
    string? ProjectRoot = null,    // its project root, else its cwd, on its machine: the daemon's own (the over-use
                                   // incident's fleet-caps scan), never on the wire
    double? PredictedWallSeconds = null, // tman's prediction from this work's history (`predicted.wallSeconds`, p90 × factor)
    int? PredictedRuns = null,     // how many past runs that prediction is made from
    TmanQueueing? Queueing = null, // a waiter's place and its controls, a running job's remaining need (tman 0.24+)
    string? WrapperId = null)      // the run that wraps this one un-nested (TmanRunRecords.WrapperOf)
{
    public TmanEntry Shifted(TimeSpan by) => this with
    {
        QueuedAt = TmanJson.Moved(QueuedAt, by),
        AdmittedAt = TmanJson.Moved(AdmittedAt, by),
        Queueing = Queueing is { } q ? q with
        {
            MeasuredSince = TmanJson.Moved(q.MeasuredSince, by), StartNowAt = TmanJson.Moved(q.StartNowAt, by),
            PredictedStartAt = TmanJson.Moved(q.PredictedStartAt, by), PredictedEndAt = TmanJson.Moved(q.PredictedEndAt, by),
            ReservedUntil = TmanJson.Moved(q.ReservedUntil, by),
        } : null,
    };
}

/// <summary>
/// What tman 0.24+ says about a run's place in line and what the user may do about it — read as reported, decided
/// nowhere here. A waiter: how long it has waited, its priority (-9..9, <c>tman prio</c>), <see cref="MeasuredSince"/>
/// (it fits the room the machine really has but waits on bookings: a false bottleneck), a start-now request
/// (<c>tman start-now</c>: when, by whom, and <see cref="WaitingOn"/> — the guard's reason it cannot start yet), and
/// tman's predicted cost and start. A running job: when it is expected to end and what memory it may still add.
/// </summary>
internal sealed record TmanQueueing(
    double? WaitedSeconds = null,
    int? Priority = null,
    DateTimeOffset? MeasuredSince = null,
    DateTimeOffset? StartNowAt = null,
    string? StartNowBy = null,
    string? WaitingOn = null,
    long? PredictedMemMb = null,
    double? PredictedCores = null,
    DateTimeOffset? PredictedStartAt = null,
    DateTimeOffset? PredictedEndAt = null,
    long? ToComeMb = null,
    long? RestPeakMb = null,
    // This tman gives the one start it shows people (`expectedStartAt`): PredictedStartAt is that, and null means it has none.
    bool SaysStart = false,
    // It holds the queue's reservation (later arrivals that would delay it wait), and until when at the latest.
    bool Reserved = false,
    DateTimeOffset? ReservedUntil = null)
{
    public bool IsEmpty => this == new TmanQueueing();
}

/// <summary>
/// A queue's <c>measured</c> (tman 0.24+): what the machine really has free, in use and still to come, the margin kept,
/// the trust switch (<see cref="Mode"/>: <c>on</c> | <c>observe</c> | <c>off</c>) and <see cref="Closed"/> — the
/// pressure guard's reason it admits nothing now, or null. Plus its <c>probe</c>: whether a default-sized run would
/// be admitted now by bookings, by measure, and in fact.
/// </summary>
internal sealed record TmanQueueMeasured(
    string? Mode, double? FreeCores, long? FreeMemMb, long? InUseMb, double? BusyCores, long? ToComeMb, double? ToComeCores,
    long? MarginMb, double? Margin, string? Closed,
    bool? BookedAdmitsNow = null, bool? MeasuredAdmitsNow = null, bool? AdmitsNow = null,
    // The part of the host's use the user's reserve covers, left out of BusyCores and InUseMb (tman 0.26+): the host uses the two together.
    double? ReserveCores = null, long? ReserveMb = null);

internal sealed record TmanQueue(
    string Name,
    TmanCost Budget,
    TmanCost Booked,
    TmanCost Free,
    TmanCost? Unattributed,
    TmanCost? Effective,
    bool ExclusiveHeld,
    int AdmittedCount,
    int WaitingCount,
    IReadOnlyList<TmanEntry> Entries,
    TmanQueueMeasured? Measured = null);

/// <summary>
/// <c>host.physical</c> of <c>tman queue --json</c> (tman 0.10+): the physical machine this surface shares
/// with a peer surface, this surface's <see cref="Share"/> of it, what this surface's queues may book now
/// (<see cref="Surface"/>), and what it read of its peer (<see cref="Peer"/>).
/// </summary>
/// <para><see cref="Measured"/> (a newer tman): what this surface's host measurably uses, when tman measures it.</para>
internal sealed record TmanPhysical(string? Name, double? Cores, long? MemMb, double? Share, TmanCost? Surface, TmanPeer? Peer,
    TmanCost? Measured = null);

/// <summary>A newer tman's <c>peer.measured</c>: the peer's published host-load reading as it was read.</summary>
internal sealed record TmanPeerMeasured(string? Os, double? HostCores, long? HostMemMb, double? BookedCores, long? BookedMemMb,
    DateTimeOffset? At, double? AgeSeconds);

/// <summary>
/// The peer surface as this one read it: its bookings, the WSL VM's memory (a Windows surface reads it),
/// the peer host's load beyond its bookings (<see cref="Outside"/> — null when its published reading is
/// absent or older than tman's two minutes), and when that reading was taken (<see cref="LoadAt"/>).
/// </summary>
/// <para>A newer tman adds <see cref="Reading"/> (<c>fresh</c> | <c>stale</c> | <c>missing</c>) and <see cref="Measured"/>;
/// 0.10 has neither, and its <c>loadAt</c> is the reading's time.</para>
internal sealed record TmanPeer(bool Reachable, TmanCost? Booked, long? VmMemMb, TmanCost? Outside, DateTimeOffset? LoadAt, string? Error,
    string? Reading = null, TmanPeerMeasured? Measured = null);

/// <summary>
/// <c>host.pressure</c> (tman 0.24+): whether jobs on the machine are losing time NOW, by tman's own judge — memory: some
/// task waited on memory for over 10% of 30 s; cpu: over two threads queued per CPU and three times the usual switching.
/// Each stays on until a quiet minute has passed. High use alone sets neither.
/// </summary>
internal sealed record TmanPressure(bool Memory, bool Cpu);

/// <summary><c>tman queue --json</c>, read tolerantly: every field added since schema 1 is optional.</summary>
internal sealed record TmanQueueReport(
    int Schema,
    double? HostCores,
    long? HostMemMb,
    TmanCost? UserReserve,
    IReadOnlyList<TmanQueue> Queues,
    TmanPhysical? Physical = null,
    TmanPressure? Pressure = null,
    DateTimeOffset? Now = null,      // the machine's own clock when it answered
    string? HostName = null,         // what the machine calls itself: a window's grant for a run there names it
    bool TakesWindowGrants = false,  // it holds a window's public key, and lets only that window start a run past a protected waiter
    IReadOnlySet<string>? Features = null)  // the parts of tman a caller may build on, by name; null from a tman that has no such list
{
    /// <summary>The report with every time in it moved by <paramref name="by"/>: a machine whose clock is wrong wrote them all by it.</summary>
    public TmanQueueReport Shifted(TimeSpan by) => this with
    {
        Now = TmanJson.Moved(Now, by),
        Queues = Queues.Select(q => q with { Entries = q.Entries.Select(e => e.Shifted(by)).ToList() }).ToList(),
        Physical = Physical is { Peer: { } peer } p
            ? p with { Peer = peer with { LoadAt = TmanJson.Moved(peer.LoadAt, by), Measured = peer.Measured is { } m ? m with { At = TmanJson.Moved(m.At, by) } : null } }
            : Physical,
    };

    /// <summary>Whether this tman budgets admissions by count (<c>slots</c>) anywhere.</summary>
    public bool HasSlots => Queues.Any(q => q.Budget.Slots is not null);

    public TmanQueue? Queue(string name) => Queues.FirstOrDefault(q => string.Equals(q.Name, name, StringComparison.Ordinal));
}

/// <summary>
/// Parses tman's JSON (tman docs/json.md; <c>"schema": N</c> on every shape). Old tmans — no
/// <c>slots</c>, no <c>holds</c>, no <c>userReserve</c> — read as their absence, never as an error.
/// A command line tman reports (<c>queue --json</c> gives the full line) is reduced to its program
/// name here, at ingestion: arguments can carry tokens and never leave this class.
/// </summary>
internal static class TmanJson
{
    /// <summary>A time moved by <paramref name="by"/>; one at the edge of the calendar (a date never set) as it is.</summary>
    internal static DateTimeOffset? Moved(DateTimeOffset? t, TimeSpan by) => t is not { Year: > 2000 and < 9000 } at ? t : at + by;

    public static TmanQueueReport? ParseQueue(string json)
    {
        using var doc = TryParse(json);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        var root = doc.RootElement;
        // Every tman's report lists its queues. An object without them is something else (an error, a half answer),
        // and reading it as "no queues" would blank a machine that is busy.
        if (Prop(root, "queues") is not { ValueKind: JsonValueKind.Array }) return null;
        var schema = Int(root, "schema") ?? 1;
        double? hostCores = null;
        long? hostMem = null;
        TmanCost? reserve = null;
        string? hostName = null;
        var takesGrants = false;
        TmanPhysical? physical = null;
        TmanPressure? pressure = null;
        if (root.TryGetProperty("host", out var host) && host.ValueKind == JsonValueKind.Object)
        {
            hostCores = Num(host, "cores");
            hostMem = Long(host, "memMb");
            reserve = Cost(host, "userReserve");
            hostName = Bound(Str(host, "name"), 255);
            takesGrants = Bool(host, "takesWindowGrants");
            if (Prop(host, "pressure") is { ValueKind: JsonValueKind.Object } pr)
                pressure = new TmanPressure(Bool(pr, "memory"), Bool(pr, "cpu"));
            if (Prop(host, "physical") is { ValueKind: JsonValueKind.Object } ph)
            {
                TmanPeer? peer = Prop(ph, "peer") is { ValueKind: JsonValueKind.Object } pe
                    ? new TmanPeer(Bool(pe, "reachable"), Cost(pe, "booked"), Long(pe, "vmMemMb"), Cost(pe, "outside"),
                        Time(pe, "loadAt") ?? (Prop(pe, "measured") is { ValueKind: JsonValueKind.Object } m0 ? Time(m0, "at") : null),
                        Str(pe, "error") is { } err ? (err.Length > 300 ? err[..300] : err) : null,
                        Str(pe, "reading") is "fresh" or "stale" or "missing" ? Str(pe, "reading") : null,
                        Prop(pe, "measured") is { ValueKind: JsonValueKind.Object } pm
                            ? new TmanPeerMeasured(Str(pm, "os"), Num(pm, "hostCores"), Long(pm, "hostMemMb"), Num(pm, "bookedCores"),
                                Long(pm, "bookedMemMb"), Time(pm, "at"), Num(pm, "ageSeconds"))
                            : null)
                    : null;
                var share = Num(ph, "share");
                physical = new TmanPhysical(Str(ph, "name"), Num(ph, "cores"), Long(ph, "memMb"),
                    share is > 0 and <= 1 ? share : null, Cost(ph, "surface"), peer, Cost(ph, "measured"));
            }
        }
        reserve ??= Cost(root, "userReserve");

        var queues = new List<TmanQueue>();
        var topHolds = root.TryGetProperty("holds", out var th) && th.ValueKind == JsonValueKind.Array ? th : (JsonElement?)null;
        if (root.TryGetProperty("queues", out var qs) && qs.ValueKind == JsonValueKind.Array)
        {
            foreach (var q in qs.EnumerateArray())
            {
                if (q.ValueKind != JsonValueKind.Object || Str(q, "name") is not { } name) continue;
                var entries = new Dictionary<string, TmanEntry>(StringComparer.Ordinal);
                void AddAll(JsonElement? arr, string state)
                {
                    if (arr is not { ValueKind: JsonValueKind.Array } a) return;
                    foreach (var e in a.EnumerateArray())
                        if (Entry(e, state, name) is { } entry) entries.TryAdd(entry.Id, entry);
                }
                AddAll(Prop(q, "admitted"), "admitted");
                AddAll(Prop(q, "waiting"), "waiting");
                AddAll(Prop(q, "holds"), "admitted");
                if (topHolds is { } holds)
                    foreach (var e in holds.EnumerateArray())
                        if (e.ValueKind == JsonValueKind.Object && Str(e, "queue") == name && Entry(e, "admitted", name) is { } he)
                            entries.TryAdd(he.Id, he);
                if (Prop(q, "reservation") is { ValueKind: JsonValueKind.Object } held && Str(held, "holderId") is { } holder && entries.TryGetValue(holder, out var first))
                    entries[holder] = first with { Queueing = (first.Queueing ?? new TmanQueueing()) with { Reserved = true, ReservedUntil = When(held, "lapsesAt") } };
                queues.Add(new TmanQueue(name,
                    Cost(q, "budget") ?? new TmanCost(0, 0),
                    Cost(q, "booked") ?? new TmanCost(0, 0),
                    Cost(q, "free") ?? new TmanCost(0, 0),
                    Cost(q, "unattributed"),
                    Cost(q, "effective") ?? Cost(q, "effectiveBudget"),
                    Bool(q, "exclusiveHeld"),
                    Int(q, "admittedCount") ?? entries.Values.Count(e => e.State != "waiting"),
                    Int(q, "waitingCount") ?? entries.Values.Count(e => e.State == "waiting"),
                    entries.Values.ToList(),
                    MeasuredOf(q)));
            }
        }
        return new TmanQueueReport(schema, hostCores, hostMem, reserve, queues, physical, pressure, Time(root, "now"), hostName, takesGrants, Words(root, "features"));
    }

    /// <summary>A list of short words; null when there is none.</summary>
    private static IReadOnlySet<string>? Words(JsonElement o, string n) =>
        Prop(o, n) is { ValueKind: JsonValueKind.Array } list
            ? list.EnumerateArray().Take(64).Where(w => w.ValueKind == JsonValueKind.String).Select(w => w.GetString()!).Where(w => w.Length <= 64).ToHashSet(StringComparer.Ordinal)
            : null;

    /// <summary><c>tman ls --json</c>: the live runs and holds (finished ones are dropped).</summary>
    public static IReadOnlyList<TmanEntry>? ParseLs(string json)
    {
        using var doc = TryParse(json);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        var list = new List<TmanEntry>();
        if (Prop(doc.RootElement, "runs") is not { ValueKind: JsonValueKind.Array } && Prop(doc.RootElement, "holds") is not { ValueKind: JsonValueKind.Array }) return null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        void AddAll(string prop)
        {
            if (!doc.RootElement.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            foreach (var e in arr.EnumerateArray())
                if (Entry(e, null, null) is { } entry && entry.State != "exited" && ids.Add(entry.Id)) list.Add(entry);
        }
        AddAll("runs");
        AddAll("holds");
        return list;
    }

    /// <summary>A <c>tman watch --json</c> line's revision, or null when the line is not one.</summary>
    public static long? WatchRev(string line)
    {
        using var doc = TryParse(line);
        return doc?.RootElement.ValueKind == JsonValueKind.Object ? Long(doc.RootElement, "rev") : null;
    }

    /// <summary>
    /// What a line of <c>tman hold</c>'s output says about the hold: its id, its place, whether it
    /// was admitted. Reads both the JSON lines of a tman with <c>--json</c> and the one human line an
    /// older tman writes to stderr when it starts holding (<c>tman: holding …</c>).
    /// </summary>
    public static (string? Id, int? Position, bool Admitted, bool Ended) HoldLine(string line)
    {
        var t = line.Trim();
        if (t.StartsWith("tman: holding", StringComparison.Ordinal)) return (null, null, true, false);
        if (!t.StartsWith('{')) return (null, null, false, false);
        using var doc = TryParse(t);
        if (doc?.RootElement is not { ValueKind: JsonValueKind.Object } o) return (null, null, false, false);
        var state = Str(o, "state") ?? Str(o, "event");
        var admitted = state is "running" or "admitted" || Bool(o, "admitted");
        var ended = state is "exited" or "killed" or "released" or "ended";
        var id = Str(o, "id") ?? (o.TryGetProperty("hold", out var h) && h.ValueKind == JsonValueKind.Object ? Str(h, "id") : null);
        return (id, Int(o, "position"), admitted, ended);
    }

    private static TmanEntry? Entry(JsonElement e, string? state, string? queue)
    {
        if (e.ValueKind != JsonValueKind.Object || Str(e, "id") is not { Length: > 0 and <= 128 } id) return null;
        var raw = Str(e, "state");
        var hold = Bool(e, "hold");
        var st = raw switch
        {
            "queued" or "waiting" => "waiting",
            "running" or "admitted" or null => state == "waiting" ? "waiting" : "running",
            _ => "exited",
        };
        if (hold && st == "running") st = "held";
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (e.TryGetProperty("labels", out var ls) && ls.ValueKind == JsonValueKind.Object)
            foreach (var p in ls.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String && labels.Count < 32 && p.Name.Length <= 64)
                    labels[p.Name] = Bound(p.Value.GetString(), 256)!;
        var cost = Cost(e, "cost");
        return new TmanEntry(
            id, st,
            Bound(Str(e, "name"), 128),
            hold ? null : ProgramOf(Str(e, "command")),
            Str(e, "queue") ?? queue,
            Num(e, "admittedCores") ?? Num(e, "cores") ?? cost?.Cores,
            Long(e, "admittedMemMb") ?? Long(e, "memMb") ?? cost?.MemMb,
            Int(e, "slots") ?? Int(e, "admittedSlots") ?? cost?.Slots,
            Num(e, "peakCores"),
            Long(e, "peakMemMb"),
            Time(e, "queuedAt"),
            Time(e, "admittedAt"),
            Int(e, "position"),
            hold,
            Bool(e, "service"),
            Bool(e, "exclusive"),
            labels,
            Bound(Str(e, "agentSession"), 128),
            Int(e, "pid") is int pid and > 0 ? pid : null,
            Num(e, "currentCores") is { } cc and >= 0 ? cc : null,
            Num(e, "cpuSeconds") is { } cs and >= 0 ? cs : null,
            RepoOf(labels, Str(e, "projectRoot") ?? Str(e, "cwd")),
            Int(e, "runnerPid") is int rp and > 0 ? rp : null,
            Long(e, "currentMemMb") is long cm and >= 0 ? cm : null,
            Bound(Str(e, "parentId"), 128) is { Length: > 0 } parent ? parent : null,
            (Str(e, "projectRoot") ?? Str(e, "cwd")) is { Length: > 0 and <= 1024 } root ? root : null,
            Predicted(e) is { } pr ? pr.Wall : Num(e, "predictedWallSeconds") is { } pw and > 0 and <= 7 * 86400 ? pw : null,
            Predicted(e) is { } pr2 ? pr2.Runs : null,
            QueueingOf(e),
            TmanRunRecords.WrapperOf(e));
    }

    /// <summary>tman 0.24's per-run queueing fields, or null when it reports none (an older tman).</summary>
    internal static TmanQueueing? QueueingOf(JsonElement e)
    {
        var predicted = Prop(e, "predicted") is { ValueKind: JsonValueKind.Object } p ? p : (JsonElement?)null;
        var saysStart = Prop(e, "expectedStartAt") is not null;
        var q = new TmanQueueing(
            WaitedSeconds: Num(e, "waitedSeconds") is { } w and >= 0 ? w : null,
            Priority: Int(e, "priority") is int prio and >= -9 and <= 9 ? prio : null,
            MeasuredSince: When(e, "measuredSince"),
            StartNowAt: When(e, "startNowAt"),
            StartNowBy: Bound(Str(e, "startNowBy"), 128),
            WaitingOn: Bound(Str(e, "waitingOn"), 200),
            PredictedMemMb: predicted is { } pm && Long(pm, "memMb") is long mm and > 0 ? mm : null,
            PredictedCores: predicted is { } pc && Num(pc, "cores") is { } cc and > 0 ? cc : null,
            PredictedStartAt: When(e, saysStart ? "expectedStartAt" : "predictedStartAt"),
            PredictedEndAt: When(e, "predictedEndAt"),
            ToComeMb: Long(e, "toComeMb") is long tc and >= 0 ? tc : null,
            RestPeakMb: Long(e, "restPeakMb") is long rp and >= 0 ? rp : null,
            SaysStart: saysStart,
            Reserved: Bool(e, "holdsReservation"));
        return q.IsEmpty ? null : q;
    }

    /// <summary>A queue's <c>measured</c> and <c>probe</c> (tman 0.24+), or null when it reports neither.</summary>
    internal static TmanQueueMeasured? MeasuredOf(JsonElement q)
    {
        var m = Prop(q, "measured") is { ValueKind: JsonValueKind.Object } mv ? mv : (JsonElement?)null;
        var probe = Prop(q, "probe") is { ValueKind: JsonValueKind.Object } pv ? pv : (JsonElement?)null;
        if (m is null && probe is null) return null;
        bool? B(JsonElement? o, string n) => o is { } x && x.TryGetProperty(n, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.ValueKind == JsonValueKind.True : null;
        return new TmanQueueMeasured(
            m is { } a && Str(a, "mode") is { Length: > 0 and <= 32 } mode ? mode : null,
            m is { } b ? Num(b, "freeCores") : null,
            m is { } c ? Long(c, "freeMemMb") : null,
            m is { } d ? Long(d, "inUseMb") : null,
            m is { } f ? Num(f, "busyCores") : null,
            m is { } g ? Long(g, "toComeMb") : null,
            m is { } h ? Num(h, "toComeCores") : null,
            m is { } i ? Long(i, "marginMb") : null,
            m is { } j ? Num(j, "margin") : null,
            m is { } k ? Bound(Str(k, "closed"), 200) : null,
            B(probe, "bookedAdmitsNow"), B(probe, "measuredAdmitsNow"), B(probe, "admitsNow"),
            m is { } l ? Num(l, "reserveCores") : null,
            m is { } n2 ? Long(n2, "reserveMb") : null);
    }

    /// <summary>A time tman writes as ISO 8601 (or, tolerated, epoch seconds or milliseconds).</summary>
    private static DateTimeOffset? When(JsonElement o, string n)
    {
        if (Time(o, n) is { } t) return t;
        if (Num(o, n) is not { } d || d <= 0) return null;
        try { return d < 1e11 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(d * 1000)) : DateTimeOffset.FromUnixTimeMilliseconds((long)d); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>
    /// tman's <c>predicted</c> (tman 0.20+): how long this work has run here before — its p90 wall time and how many
    /// runs that is from. Null when tman predicts nothing (no history, a hold) or the numbers are not usable.
    /// </summary>
    internal static (double Wall, int Runs)? Predicted(JsonElement e)
    {
        if (!e.TryGetProperty("predicted", out var p) || p.ValueKind != JsonValueKind.Object) return null;
        var wall = Num(p, "wallSeconds");
        var runs = Int(p, "runs");
        if (wall is not { } w || w <= 0 || w > 7 * 86400 || runs is not { } n || n <= 0) return null;
        return (w, n);
    }

    /// <summary>
    /// A run's repository for the window: its <c>repo</c> label (fleet-run and CI set one), else the last
    /// segment of its project root or working directory — a name, never the path, and only a folder's
    /// (<see cref="NamesRepo"/>). None for an agent's place on a machine, whose folder is where BeagleTerm runs.
    /// </summary>
    internal static string? RepoOf(IReadOnlyDictionary<string, string> labels, string? projectRoot)
    {
        if (NamesRepo(labels)) return Bound(labels["repo"], 128);
        if (string.IsNullOrWhiteSpace(projectRoot) || labels.ContainsKey("agentkind") || labels.GetValueOrDefault("kind") is "agent" or "subagent") return null;
        var trimmed = projectRoot.TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(['/', '\\']);
        var name = cut >= 0 ? trimmed[(cut + 1)..] : trimmed;
        return name.Length > 0 ? Bound(name, 128) : null;
    }

    /// <summary>Whether a run says which project it is: what tman's <c>prio --label repo=</c> finds it by.</summary>
    internal static bool NamesRepo(IReadOnlyDictionary<string, string> labels) => labels.TryGetValue("repo", out var repo) && repo.Length > 0;

    /// <summary>The executable a command line starts with, without directory or extension.</summary>
    internal static string? ProgramOf(string? command) => Bound(ActivityClassifier.ProgramName(command), 64);

    private static JsonDocument? TryParse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 }); }
        catch (JsonException) { return null; }
    }

    private static JsonElement? Prop(JsonElement o, string name) => o.TryGetProperty(name, out var v) ? v : null;

    private static TmanCost? Cost(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var c) || c.ValueKind != JsonValueKind.Object) return null;
        return new TmanCost(Num(c, "cores") ?? 0, Long(c, "memMb") ?? 0, Int(c, "slots"));
    }

    internal static string? Bound(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
    private static string? Str(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Bool(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
    private static double? Num(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
    private static long? Long(JsonElement o, string n) => Num(o, n) is { } d && d is >= long.MinValue and <= long.MaxValue ? (long)d : null;
    private static int? Int(JsonElement o, string n) => Num(o, n) is { } d && d is >= int.MinValue and <= int.MaxValue ? (int)d : null;
    private static DateTimeOffset? Time(JsonElement o, string n) =>
        o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(v.GetString(),
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;
}
