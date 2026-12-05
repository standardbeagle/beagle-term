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
    bool Nested)
{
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

/// <summary>Reads <c>tman ls --all --json</c> (schema 1, camelCase) — and tman's own record files (Schema 2, PascalCase) alike.</summary>
internal static class TmanRunRecords
{
    /// <summary>Records read from one listing; a listing larger than this is not one machine's day.</summary>
    internal const int MaxRecords = 50_000;

    /// <summary>The finished runs of a listing, or null when the text is not one (an older tman, an error page).</summary>
    public static IReadOnlyList<TmanRunRecord>? Parse(string json)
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
            foreach (var e in runs.EnumerateArray())
            {
                if (list.Count >= MaxRecords) break;
                if (Record(e) is { } rec) list.Add(rec);
            }
            return list;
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
            Num(e, "exitCode") is { } x && x is >= int.MinValue and <= int.MaxValue ? (int)x : null,
            TmanJson.Bound(Str(e, "endReason"), 32),
            Bool(e, "hold"),
            Bool(e, "service"),
            Bool(e, "isNested") || Str(e, "parentId") is { Length: > 0 });
    }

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
