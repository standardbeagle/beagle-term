using BeagleTerm.Utilities;
using System.Text.Json;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// One FINISHED tman run as <c>tman ls --all --json</c> reports it (tman keeps a record per run in
/// <c>~/.tman/runs</c> for about a day): what the history counts. Only the program-free facts — no command
/// line, no working directory — are read; arguments can carry tokens and never leave <see cref="Parse"/>.
/// </summary>
internal sealed record TmanRunRecord(
    string Id,
    IReadOnlyDictionary<string, string> Labels,
    string? Queue,
    DateTimeOffset? QueuedAt,
    DateTimeOffset? AdmittedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset EndedAt,
    double? QueuedSeconds,
    double? WallSeconds,
    double CpuSeconds,
    double? AdmittedCores,
    int? ExitCode,
    string? EndReason,
    bool Hold,
    bool Service,
    bool Nested,
    bool Cancelled = false,
    string? WrapperId = null,
    string? KillReason = null,
    bool IsTestwalk = false,
    RunOutcome? RecordedOutcome = null,
    double? AdmittedMemMb = null,
    double? PeakMemMb = null,
    string? ExitHint = null)
{
    /// <summary>How it ended, in the fleet's vocabulary (<see cref="FleetRunOutcome"/>).</summary>
    public RunOutcome Outcome => FleetRunOutcome.Of(this);

    /// <summary>The kind label as given (<c>build</c>, <c>test</c>, <c>ci</c>, …), or null.</summary>
    public string? Kind => Labels.GetValueOrDefault("kind");

    /// <summary>How long it waited for admission: tman's <c>queuedSeconds</c>, else admitted − queued; null when it never queued.</summary>
    public double? WaitSeconds =>
        QueuedSeconds is { } q && q >= 0 ? q
        : QueuedAt is { } qa && AdmittedAt is { } aa && aa >= qa ? (aa - qa).TotalSeconds
        : null;

    /// <summary>How long it ran: tman's <c>wallSeconds</c>, else ended − started (holds report no wall).</summary>
    public double Wall =>
        WallSeconds is { } w && w >= 0 ? w
        : StartedAt is { } s && EndedAt >= s ? (EndedAt - s).TotalSeconds
        : 0;
}

/// <summary>
/// One tman listing: its finished runs, and the wrapper ids its runs name (<c>wrapperId</c>) — live runs' too,
/// so a wrapper that ends before the work it wraps is not counted while that work still runs.
/// </summary>
internal sealed record TmanRunListing(IReadOnlyList<TmanRunRecord> Finished, IReadOnlySet<string> WrappersNamedByLiveRuns);

/// <summary>Reads <c>tman ls --all --json</c> (schema 1, camelCase) — and tman's own record files (Schema 2, PascalCase) alike.</summary>
internal static class TmanRunRecords
{
    /// <summary>Records read from one listing; a listing larger than this is not one machine's day.</summary>
    internal const int MaxRecords = 50_000;

    /// <summary>The finished runs of a listing, or null when the text is not one (an older tman, an error page).</summary>
    public static IReadOnlyList<TmanRunRecord>? Parse(string json) => ParseListing(json)?.Finished;

    /// <summary>A listing's finished runs and the wrappers its live runs name, or null when the text is not one.</summary>
    public static TmanRunListing? ParseListing(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 }); }
        catch (JsonException) { return null; }
        using (doc)
        {
            var root = doc.RootElement;
            JsonElement runs;
            if (root.ValueKind == JsonValueKind.Array) runs = root;
            else if (root.ValueKind == JsonValueKind.Object && Prop(root, "runs") is { ValueKind: JsonValueKind.Array } r) runs = r;
            else return null;
            var list = new List<TmanRunRecord>();
            var liveWrappers = new HashSet<string>(StringComparer.Ordinal);
            var read = 0;
            foreach (var e in runs.EnumerateArray())
            {
                if (read++ >= MaxRecords) break;
                if (Record(e) is { } rec) list.Add(rec);
                else if (e.ValueKind == JsonValueKind.Object && WrapperOf(e) is { } w) liveWrappers.Add(w);
            }
            return new TmanRunListing(list, liveWrappers);
        }
    }

    /// <summary>One run, when it is finished and has an id and an end; null otherwise.</summary>
    internal static TmanRunRecord? Record(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || Str(e, "id") is not { Length: > 0 and <= 128 } id) return null;
        var state = Str(e, "state");
        var finished = Bool(e, "isFinished") || state is "exited" or "Exited";
        // Schema 2's State is a number; 1 = exited there (with IsFinished true beside it).
        if (!finished) return null;
        var ended = Time(e, "endedAt") ?? Time(e, "heartbeatAt") ?? Time(e, "heartbeatUtc");
        if (ended is null) return null;
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Prop(e, "labels") is { ValueKind: JsonValueKind.Object } ls)
            foreach (var p in ls.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String && labels.Count < 32 && p.Name.Length <= 64)
                    labels[p.Name] = TmanJson.Bound(p.Value.GetString(), 256)!;
        var endReason = TmanJson.Bound(Str(e, "endReason"), 32);
        var exitCode = Num(e, "exitCode") is { } x && x is >= int.MinValue and <= int.MaxValue ? (int)x : (int?)null;
        return new TmanRunRecord(
            id, labels, TmanJson.Bound(Str(e, "queue"), 64),
            Time(e, "queuedAt") ?? Time(e, "queuedUtc"),
            Time(e, "admittedAt") ?? Time(e, "admittedUtc"),
            Time(e, "startedAt") ?? Time(e, "startedUtc"),
            ended.Value,
            Num(e, "queuedSeconds"),
            Num(e, "wallSeconds"),
            Num(e, "cpuSeconds") is { } cpu and >= 0 ? cpu : 0,
            Num(e, "admittedCores"),
            exitCode,
            endReason,
            Bool(e, "hold"),
            Bool(e, "service"),
            Bool(e, "isNested") || Str(e, "parentId") is { Length: > 0 },
            EndedBeforeItStarted(e, endReason, exitCode),
            WrapperOf(e),
            TmanJson.Bound(Str(e, "killReason"), 160),
            IsTestwalkProgram(Str(e, "command")),
            FleetRunOutcome.Recorded(Word(Str(e, "outcome")), Word(Str(e, "outcomeCause")), Word(Str(e, "cancelledBy"))),
            Num(e, "admittedMemMb") is { } am and > 0 ? am : null,
            Num(e, "peakMemMb") is { } pm and > 0 ? pm : null,
            Word(Str(e, "exitHint")));
    }

    /// <summary>
    /// Whether the run's program is testwalk, whose exits carry a verdict (1 fail) apart from its own faults (2, 3,
    /// 5-7). Only this bool leaves <see cref="Parse"/>: the command line itself never does.
    /// </summary>
    internal static bool IsTestwalkProgram(string? command)
    {
        if (string.IsNullOrEmpty(command)) return false;
        var name = command[(Math.Max(command.LastIndexOf('/'), command.LastIndexOf('\\')) + 1)..];
        return name is "testwalk" or "testwalk.exe";
    }

    /// <summary>A vocabulary word from tman (lower-case letters, digits, dashes; at most 40), or null.</summary>
    private static string? Word(string? s) =>
        s is { Length: > 0 and <= 40 } && s.All(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') ? s : null;

    /// <summary>
    /// The run ended while still queued, before anything was started for it — withdrawn (fleet-run moving it,
    /// <c>tman kill</c>), interrupted, or its caller or runner gone. tman 0.23 says so (<c>endReason</c>
    /// <c>cancelled</c>); an older one said <c>killed</c>, which with no <c>startedAt</c> (a run that never had a
    /// child; a hold reports its admission there) and no exit code is the same end. Nothing ran, so nothing failed.
    /// </summary>
    private static bool EndedBeforeItStarted(JsonElement e, string? endReason, int? exitCode) =>
        endReason == "cancelled"
        || endReason == "killed" && exitCode is null
           && e.TryGetProperty("startedAt", out var started) && started.ValueKind == JsonValueKind.Null;

    /// <summary>The run that wraps this one un-nested (tman's <c>wrapperId</c>, from <c>TMAN_WRAPPER_RUN</c>), or null.</summary>
    private static string? WrapperOf(JsonElement e) => Str(e, "wrapperId") is { Length: > 0 and <= 128 } w ? w : null;

    // camelCase first (ls --json), then PascalCase (the record files).
    private static JsonElement? Prop(JsonElement o, string camel)
    {
        if (o.TryGetProperty(camel, out var v)) return v;
        var pascal = char.ToUpperInvariant(camel[0]) + camel[1..];
        return o.TryGetProperty(pascal, out v) ? v : null;
    }

    private static string? Str(JsonElement o, string n) => Prop(o, n) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static bool Bool(JsonElement o, string n) => Prop(o, n) is { ValueKind: JsonValueKind.True };
    private static double? Num(JsonElement o, string n) =>
        Prop(o, n) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
    private static DateTimeOffset? Time(JsonElement o, string n) =>
        Str(o, n) is { } s && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var t) && t.Year > 2000 ? t : null;
}
