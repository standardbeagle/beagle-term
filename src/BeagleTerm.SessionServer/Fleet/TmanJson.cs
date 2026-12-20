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
    int? PredictedRuns = null);    // how many past runs that prediction is made from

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
    IReadOnlyList<TmanEntry> Entries);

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

/// <summary><c>tman queue --json</c>, read tolerantly: every field added since schema 1 is optional.</summary>
internal sealed record TmanQueueReport(
    int Schema,
    double? HostCores,
    long? HostMemMb,
    TmanCost? UserReserve,
    IReadOnlyList<TmanQueue> Queues,
    TmanPhysical? Physical = null)
{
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
    internal const int MaxEntries = 512;

    public static TmanQueueReport? ParseQueue(string json)
    {
        using var doc = TryParse(json);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        var root = doc.RootElement;
        var schema = Int(root, "schema") ?? 1;
        double? hostCores = null;
        long? hostMem = null;
        TmanCost? reserve = null;
        TmanPhysical? physical = null;
        if (root.TryGetProperty("host", out var host) && host.ValueKind == JsonValueKind.Object)
        {
            hostCores = Num(host, "cores");
            hostMem = Long(host, "memMb");
            reserve = Cost(host, "userReserve");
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
                        if (entries.Count < MaxEntries && Entry(e, state, name) is { } entry) entries.TryAdd(entry.Id, entry);
                }
                AddAll(Prop(q, "admitted"), "admitted");
                AddAll(Prop(q, "waiting"), "waiting");
                AddAll(Prop(q, "holds"), "admitted");
                if (topHolds is { } holds)
                    foreach (var e in holds.EnumerateArray())
                        if (Str(e, "queue") == name && entries.Count < MaxEntries && Entry(e, "admitted", name) is { } he)
                            entries.TryAdd(he.Id, he);
                queues.Add(new TmanQueue(name,
                    Cost(q, "budget") ?? new TmanCost(0, 0),
                    Cost(q, "booked") ?? new TmanCost(0, 0),
                    Cost(q, "free") ?? new TmanCost(0, 0),
                    Cost(q, "unattributed"),
                    Cost(q, "effective") ?? Cost(q, "effectiveBudget"),
                    Bool(q, "exclusiveHeld"),
                    Int(q, "admittedCount") ?? entries.Values.Count(e => e.State != "waiting"),
                    Int(q, "waitingCount") ?? entries.Values.Count(e => e.State == "waiting"),
                    entries.Values.ToList()));
            }
        }
        return new TmanQueueReport(schema, hostCores, hostMem, reserve, queues, physical);
    }

    /// <summary><c>tman ls --json</c>: the live runs and holds (finished ones are dropped).</summary>
    public static IReadOnlyList<TmanEntry>? ParseLs(string json)
    {
        using var doc = TryParse(json);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        var list = new List<TmanEntry>();
        void AddAll(string prop)
        {
            if (!doc.RootElement.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            foreach (var e in arr.EnumerateArray())
            {
                if (list.Count >= MaxEntries) return;
                if (Entry(e, null, null) is { } entry && entry.State != "exited" && list.All(x => x.Id != entry.Id)) list.Add(entry);
            }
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
            Predicted(e) is { } pr ? pr.Wall : null,
            Predicted(e) is { } pr2 ? pr2.Runs : null);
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
    /// segment of its project root or working directory — a name, never the path.
    /// </summary>
    internal static string? RepoOf(IReadOnlyDictionary<string, string> labels, string? projectRoot)
    {
        if (labels.TryGetValue("repo", out var repo) && repo.Length > 0) return Bound(repo, 128);
        if (string.IsNullOrWhiteSpace(projectRoot)) return null;
        var trimmed = projectRoot.TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(['/', '\\']);
        var name = cut >= 0 ? trimmed[(cut + 1)..] : trimmed;
        return name.Length > 0 ? Bound(name, 128) : null;
    }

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
