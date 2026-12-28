using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Telemetry;

/// <summary>The stored answer and the random install ids. <c>state.json</c> under the telemetry directory.</summary>
internal sealed record TelemetryState
{
    public const string Allowed = "allowed";
    public const string Declined = "declined";
    /// <summary>The question was closed without an answer: neither a yes nor a no, and it is not asked again.</summary>
    public const string Closed = "closed";

    [JsonPropertyName("decision")] public string? Decision { get; init; }
    [JsonPropertyName("decidedAt")] public DateTimeOffset? DecidedAt { get; init; }
    [JsonPropertyName("decidedVersion")] public string? DecidedVersion { get; init; }
    [JsonPropertyName("decidedMajor")] public int DecidedMajor { get; init; }
    [JsonPropertyName("decidedFingerprint")] public string? DecidedFingerprint { get; init; }

    /// <summary>32 random hex digits; made at the first yes, never before. Rotated every <see cref="TelemetryStore.IdLifetime"/>.</summary>
    [JsonPropertyName("installId")] public string? InstallId { get; init; }
    [JsonPropertyName("installIdCreated")] public DateTimeOffset? InstallIdCreated { get; init; }

    /// <summary>Earlier ids whose rows the collector may still hold: kept only so "Delete my data" can name them.</summary>
    [JsonPropertyName("retiredIds")] public List<RetiredId> RetiredIds { get; init; } = [];

    public sealed record RetiredId([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("retiredAt")] DateTimeOffset RetiredAt);
}

/// <summary>One line of the local log of what was sent (or would have been).</summary>
internal sealed record SentEntry(DateTimeOffset At, string Kind, string Outcome, string? Day, int? Status, JsonNode? Payload)
{
    public JsonObject ToJson() => new()
    {
        ["at"] = At.ToString("o", CultureInfo.InvariantCulture),
        ["kind"] = Kind,
        ["outcome"] = Outcome,
        ["day"] = Day,
        ["status"] = Status,
        ["payload"] = Payload?.DeepClone(),
    };
}

/// <summary>
/// The telemetry directory's files, all bounded:
/// <list type="bullet">
///   <item><c>state.json</c> — the answer, or that the question was closed without one, and the install ids (owner-only).</item>
///   <item><c>current.json</c> — today's counts so far, written only after a yes, so a restart does not lose the day.</item>
///   <item><c>queue/&lt;day&gt;.json</c> — finished days waiting to be sent, at most <see cref="MaxQueuedDays"/>.</item>
///   <item><c>sent.jsonl</c> — every payload sent or dropped, the newest <see cref="MaxLogEntries"/>, shown in Settings.</item>
/// </list>
/// Every write is atomic (temp + rename) and every failure is swallowed and logged without its
/// message: statistics must never be the reason anything else fails.
/// </summary>
internal sealed class TelemetryStore
{
    public const int MaxQueuedDays = 14;
    public const int MaxLogEntries = 100;
    public const long MaxLogBytes = 2 * 1024 * 1024;
    public const int MaxFileBytes = 256 * 1024;

    /// <summary>An install id is replaced after this long; the collector keeps raw rows for the same 90 days.</summary>
    public static readonly TimeSpan IdLifetime = TimeSpan.FromDays(90);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly string _dir;
    private readonly object _logLock = new();

    public TelemetryStore(string? directory = null) => _dir = directory ?? BeagleTermPaths.TelemetryDirectory;

    public string Directory => _dir;
    private string StatePath => Path.Combine(_dir, "state.json");
    private string CurrentPath => Path.Combine(_dir, "current.json");
    private string QueueDir => Path.Combine(_dir, "queue");
    private string LogPath => Path.Combine(_dir, "sent.jsonl");

    public static string NewInstallId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static bool IsInstallId(string? id) =>
        id is { Length: 32 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // ---- state ----

    public TelemetryState LoadState()
    {
        try
        {
            var text = ReadBounded(StatePath);
            if (text is null) return new TelemetryState();
            var state = JsonSerializer.Deserialize<TelemetryState>(text) ?? new TelemetryState();
            // A hand-edited or damaged file never gets to choose what is sent as the id.
            if (state.InstallId is not null && !IsInstallId(state.InstallId)) state = state with { InstallId = null, InstallIdCreated = null };
            return state with { RetiredIds = state.RetiredIds.Where(r => IsInstallId(r.Id)).Take(16).ToList() };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log("state.json unreadable", ex);
            return new TelemetryState();
        }
    }

    public void SaveState(TelemetryState state)
    {
        try
        {
            PrivateDirectory.TryEnsure(_dir);
            WriteAtomic(StatePath, JsonSerializer.Serialize(state, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("state.json not written", ex);
        }
    }

    // ---- today's counts ----

    public void SaveCurrent(DateOnly day, JsonObject tallyWire)
    {
        try
        {
            PrivateDirectory.TryEnsure(_dir);
            var doc = new JsonObject { ["day"] = Day(day), ["tally"] = tallyWire };
            WriteAtomic(CurrentPath, doc.ToJsonString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("current.json not written", ex);
        }
    }

    public (DateOnly Day, JsonElement Tally)? LoadCurrent()
    {
        try
        {
            var text = ReadBounded(CurrentPath);
            if (text is null) return null;
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("day", out var d) && d.ValueKind == JsonValueKind.String
                && DateOnly.TryParseExact(d.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                && doc.RootElement.TryGetProperty("tally", out var t))
                return (day, t.Clone());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log("current.json unreadable", ex);
        }
        return null;
    }

    public void DeleteCurrent() => TryDelete(CurrentPath);

    // ---- queue ----

    /// <summary>Queues a finished day. The oldest days beyond <see cref="MaxQueuedDays"/> are dropped.</summary>
    public void Enqueue(DateOnly day, JsonObject batch)
    {
        try
        {
            PrivateDirectory.TryEnsure(QueueDir);
            var entry = new JsonObject { ["attempts"] = 0, ["batch"] = batch };
            WriteAtomic(Path.Combine(QueueDir, Day(day) + ".json"), entry.ToJsonString());
            foreach (var stale in QueuedFiles().SkipLast(MaxQueuedDays)) TryDelete(stale);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("queue entry not written", ex);
        }
    }

    public sealed record Queued(string Path, DateOnly Day, int Attempts, JsonObject Batch);

    /// <summary>Queued days, oldest first. An unreadable entry is deleted, never retried.</summary>
    public IReadOnlyList<Queued> ListQueue()
    {
        var list = new List<Queued>();
        foreach (var path in QueuedFiles())
        {
            try
            {
                var text = ReadBounded(path);
                var name = Path.GetFileNameWithoutExtension(path);
                if (text is not null
                    && DateOnly.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    && JsonNode.Parse(text) is JsonObject o && o["batch"] is JsonObject batch)
                {
                    list.Add(new Queued(path, day, o["attempts"]?.GetValue<int>() ?? 0, (JsonObject)batch.DeepClone()));
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
            {
                Log("queue entry unreadable", ex);
            }
            TryDelete(path);
        }
        return list;
    }

    public void SetAttempts(Queued q, int attempts)
    {
        try { WriteAtomic(q.Path, new JsonObject { ["attempts"] = attempts, ["batch"] = q.Batch.DeepClone() }.ToJsonString()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("queue entry not updated", ex); }
    }

    public void Dequeue(Queued q) => TryDelete(q.Path);

    public int QueueCount => QueuedFiles().Count;

    public void ClearQueue()
    {
        foreach (var f in QueuedFiles()) TryDelete(f);
    }

    private List<string> QueuedFiles()
    {
        try
        {
            if (!System.IO.Directory.Exists(QueueDir)) return [];
            return System.IO.Directory.GetFiles(QueueDir, "????-??-??.json").Order(StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // ---- the local log ----

    public void Append(SentEntry entry)
    {
        lock (_logLock)
        {
            try
            {
                PrivateDirectory.TryEnsure(_dir);
                File.AppendAllText(LogPath, entry.ToJson().ToJsonString() + "\n");
                var info = new FileInfo(LogPath);
                if (info.Length > MaxLogBytes || CountLines() > MaxLogEntries * 2) Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log("sent.jsonl not written", ex);
            }
        }
    }

    /// <summary>The newest entries first, at most <see cref="MaxLogEntries"/>.</summary>
    public IReadOnlyList<JsonObject> ReadLog()
    {
        lock (_logLock)
        {
            try
            {
                if (!File.Exists(LogPath)) return [];
                return File.ReadLines(LogPath).TakeLast(MaxLogEntries * 2).Reverse()
                    .Select(l => { try { return JsonNode.Parse(l) as JsonObject; } catch (JsonException) { return null; } })
                    .Where(o => o is not null).Take(MaxLogEntries).Cast<JsonObject>().ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }
    }

    public void ClearLog()
    {
        lock (_logLock) TryDelete(LogPath);
    }

    private int CountLines()
    {
        var n = 0;
        foreach (var _ in File.ReadLines(LogPath)) n++;
        return n;
    }

    private void Trim()
    {
        var keep = File.ReadLines(LogPath).TakeLast(MaxLogEntries).ToList();
        while (keep.Count > 1 && keep.Sum(l => (long)l.Length + 1) > MaxLogBytes) keep.RemoveAt(0);
        WriteAtomic(LogPath, string.Join("\n", keep) + "\n");
    }

    // ---- helpers ----

    public static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? ReadBounded(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        if (info.Length > MaxFileBytes) throw new IOException("telemetry file over its size bound");
        return File.ReadAllText(path, Encoding.UTF8);
    }

    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("file not deleted", ex); }
    }

    // The exception's type only: its message would name the path, which names the user.
    private static void Log(string what, Exception ex) => DiagnosticLog.Log($"[Telemetry] {what} ({ex.GetType().Name})");

    /// <summary>Deletes every file this store keeps.</summary>
    public void DeleteEverything()
    {
        ClearQueue();
        DeleteCurrent();
        ClearLog();
        TryDelete(StatePath);
    }
}
