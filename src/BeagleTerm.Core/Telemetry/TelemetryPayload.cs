using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.Telemetry;

/// <summary>
/// Builds the JSON that leaves the machine (a day's batch) and the JSON the daemon hands the GUI
/// (a tally, exact counts, local only). Both are built from typed values that have already been
/// reduced to the schema's vocabulary; nothing here takes free text.
/// </summary>
public static class TelemetryPayload
{
    public static JsonObject App(AppFacts app) => new()
    {
        ["version"] = app.Version,
        ["channel"] = app.Channel,
        ["install"] = app.Install,
        ["os"] = app.Os,
        ["osVersion"] = app.OsVersion,
        ["arch"] = app.Arch,
    };

    /// <summary>One error signature with its count as a range.</summary>
    public static JsonObject Error(ErrorCount e) => new()
    {
        ["process"] = e.Signature.Process,
        ["type"] = e.Signature.Type,
        ["frames"] = new JsonArray(e.Signature.Frames.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
        ["count"] = Buckets.Count(e.Count) ?? "1",
    };

    /// <summary>
    /// A day's batch: counts become ranges, zero counts and empty sections are left out.
    /// <paramref name="installId"/> is the random id the user can reset (32 lowercase hex).
    /// </summary>
    public static JsonObject Batch(string installId, DateOnly day, AppFacts app, TallySnapshot tally)
    {
        var batch = new JsonObject
        {
            ["schema"] = 1,
            ["installId"] = installId,
            ["day"] = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            ["app"] = App(app),
        };
        var features = new JsonObject();
        foreach (var (k, n) in tally.Features.OrderBy(p => p.Key, StringComparer.Ordinal))
            if (Buckets.Count(n) is { } b) features[k] = b;
        if (features.Count > 0) batch["features"] = features;

        var perf = new JsonObject();
        foreach (var (metric, buckets) in tally.Perf.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var m = new JsonObject();
            foreach (var (bucket, n) in buckets.OrderBy(p => p.Key, StringComparer.Ordinal))
                if (Buckets.Count(n) is { } b) m[bucket] = b;
            if (m.Count > 0) perf[metric] = m;
        }
        if (perf.Count > 0) batch["perf"] = perf;

        if (tally.Errors.Count > 0)
            batch["errors"] = new JsonArray(tally.Errors.Take(TelemetryTally.MaxErrorSignatures).Select(e => (JsonNode)Error(e)).ToArray());
        return batch;
    }

    // ---- daemon → GUI: a tally with exact counts (local only, never sent as is) ----

    public static JsonObject TallyToWire(TallySnapshot s) => new()
    {
        ["features"] = new JsonObject(s.Features.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
        ["perf"] = new JsonObject(s.Perf.Select(p => KeyValuePair.Create(p.Key,
            (JsonNode?)new JsonObject(p.Value.Select(b => KeyValuePair.Create(b.Key, (JsonNode?)b.Value)))))),
        ["errors"] = new JsonArray(s.Errors.Select(e => (JsonNode)new JsonObject
        {
            ["process"] = e.Signature.Process,
            ["type"] = e.Signature.Type,
            ["frames"] = new JsonArray(e.Signature.Frames.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
            ["count"] = e.Count,
        }).ToArray()),
    };

    /// <summary>
    /// Reads a daemon's tally. Defensive: the daemon may be another build; any entry the schema would
    /// not allow is skipped, never stored (<see cref="TelemetryTally.Merge"/> checks again).
    /// </summary>
    public static TallySnapshot TallyFromWire(JsonElement wire, TelemetrySchema? schema = null)
    {
        schema ??= TelemetrySchema.Current;
        if (wire.ValueKind != JsonValueKind.Object) return TallySnapshot.Empty;
        var features = new Dictionary<string, int>(StringComparer.Ordinal);
        if (wire.TryGetProperty("features", out var f) && f.ValueKind == JsonValueKind.Object)
            foreach (var p in f.EnumerateObject().Take(256))
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var n) && n > 0) features[p.Name] = n;

        var perf = new Dictionary<string, IReadOnlyDictionary<string, int>>(StringComparer.Ordinal);
        if (wire.TryGetProperty("perf", out var pf) && pf.ValueKind == JsonValueKind.Object)
            foreach (var metric in pf.EnumerateObject().Take(32))
            {
                if (metric.Value.ValueKind != JsonValueKind.Object) continue;
                var buckets = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var b in metric.Value.EnumerateObject().Take(16))
                    if (b.Value.ValueKind == JsonValueKind.Number && b.Value.TryGetInt32(out var n) && n > 0) buckets[b.Name] = n;
                perf[metric.Name] = buckets;
            }

        var errors = new List<ErrorCount>();
        if (wire.TryGetProperty("errors", out var es) && es.ValueKind == JsonValueKind.Array)
            foreach (var e in es.EnumerateArray().Take(TelemetryTally.MaxErrorSignatures))
            {
                if (e.ValueKind != JsonValueKind.Object
                    || !e.TryGetProperty("count", out var c) || c.ValueKind != JsonValueKind.Number || !c.TryGetInt32(out var count) || count <= 0)
                    continue;
                // Held to the schema's own errorSignature shape, with the count as its range.
                var asSent = JsonNode.Parse(e.GetRawText())!.AsObject();
                asSent["count"] = Buckets.Count(count);
                using var doc = JsonDocument.Parse(asSent.ToJsonString());
                if (!schema.IsValid("errorSignature", doc.RootElement)) continue;
                var frames = e.GetProperty("frames").EnumerateArray().Select(x => x.GetString()!).ToList();
                errors.Add(new ErrorCount(new ErrorSignature(e.GetProperty("process").GetString()!, e.GetProperty("type").GetString()!, frames), count));
            }
        return new TallySnapshot(features, perf, errors);
    }
}
