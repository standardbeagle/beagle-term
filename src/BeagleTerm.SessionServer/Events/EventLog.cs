using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Threading.Channels;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Events;

/// <summary>
/// The daemon's event log (docs/design/process-model §4.8): every event appended to
/// <c>&lt;dir&gt;/&lt;yyyy-mm-dd&gt;.jsonl</c> (UTC day) through one bounded writer.
///
/// <para>
/// This is <b>incidental</b> data, so it is bounded both ways: whole files older than
/// <see cref="Days"/> go, and so do the oldest files while the total is over <see cref="MaxBytes"/>.
/// An append that would still not fit is dropped and counted, as is one that a full queue or a disk
/// below its free-space floor cannot take. Transcripts and records are never touched by any of this.
/// <c>BEAGLE_EVENT_LOG=off</c> switches it off; <c>BEAGLE_EVENT_LOG_DAYS</c> and
/// <c>BEAGLE_EVENT_LOG_BYTES</c> move the bounds.
/// </para>
/// </summary>
internal sealed class EventLog : IAsyncDisposable
{
    internal const string EnabledEnvVar = "BEAGLE_EVENT_LOG";
    internal const string DaysEnvVar = "BEAGLE_EVENT_LOG_DAYS";
    internal const string BytesEnvVar = "BEAGLE_EVENT_LOG_BYTES";
    internal const int DefaultDays = 7;
    internal const long DefaultMaxBytes = 64L * 1024 * 1024;
    internal const int QueueCapacity = 4096;

    private readonly Channel<(DateOnly Day, string Line)?> _queue;
    private readonly Task _writer;
    private readonly TimeProvider _time;
    private readonly DiskSpaceGuard? _disk;
    private readonly SemaphoreSlim _flushed = new(0);
    private long _totalBytes = -1;
    private long _dropped;

    public string Directory { get; }
    public int Days { get; }
    public long MaxBytes { get; }

    /// <summary>Appends dropped since start: queue full, over the size bound, or disk low.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    public EventLog(string directory, int days = DefaultDays, long maxBytes = DefaultMaxBytes,
        TimeProvider? time = null, DiskSpaceGuard? disk = null)
    {
        Directory = directory;
        Days = Math.Max(1, days);
        MaxBytes = Math.Max(64 * 1024, maxBytes);
        _time = time ?? TimeProvider.System;
        _disk = disk;
        // Wait mode, so Append's TryWrite refuses (and counts) when full while FlushAsync's marker waits for room.
        _queue = Channel.CreateBounded<(DateOnly, string)?>(new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait, SingleReader = true,
        });
        _writer = Task.Run(WriteLoopAsync);
    }

    /// <summary>The log for this daemon, or null when <c>BEAGLE_EVENT_LOG=off</c>.</summary>
    public static EventLog? Open(string dataDirectory)
    {
        if (string.Equals(Environment.GetEnvironmentVariable(EnabledEnvVar)?.Trim(), "off", StringComparison.OrdinalIgnoreCase))
            return null;
        var days = int.TryParse(Environment.GetEnvironmentVariable(DaysEnvVar), out var d) && d > 0 ? d : DefaultDays;
        var bytes = long.TryParse(Environment.GetEnvironmentVariable(BytesEnvVar), out var b) && b > 0 ? b : DefaultMaxBytes;
        var dir = Path.Combine(dataDirectory, "events");
        return new EventLog(dir, days, bytes,
            disk: new DiskSpaceGuard(dir, DiskSpaceGuard.HostFloor, "event log writes"));
    }

    /// <summary>Queues one event. Never blocks; a full queue drops it and counts it.</summary>
    public void Append(BeagleEvent e)
    {
        var day = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(e.At).UtcDateTime);
        var line = ForDisk(e.Type, JsonRpcProtocol.SerializeValue(e.Wire()), e.FreeText);
        NoteEnd(line);
        if (!_queue.Writer.TryWrite((day, line))) Interlocked.Increment(ref _dropped);
    }

    /// <summary>What a program or an agent said, in the events that carry it.</summary>
    private static readonly string[] Words = ["evidence", "said", "title", "body", "msg", "value"];

    /// <summary>
    /// An event as the log keeps it: of a program's or an agent's own words only their length. Subscribers and the ring
    /// have them in full; a file kept for days must not become a second transcript. The names in a list of terminals are
    /// such words too: a program sets its terminal's title. So are the fields the emitter named as
    /// <see cref="BeagleEvent.FreeText"/>. A custom event is written as it was
    /// sent: whoever emits it chose to publish that payload.
    /// </summary>
    private static string ForDisk(string type, string line, IReadOnlyList<string> freeText)
    {
        if (type == EventTypes.Custom || freeText.Count == 0 && !Words.Append("terminals").Any(w => line.Contains($"\"{w}\"", StringComparison.Ordinal))) return line;
        if (JsonNode.Parse(line) is not JsonObject e || e["data"] is not JsonObject data) return line;
        foreach (var word in Words.Concat(freeText)) KeepLength(data, word);
        foreach (var terminal in (data["terminals"] as JsonArray)?.OfType<JsonObject>() ?? []) KeepLength(terminal, "name");
        return e.ToJsonString();
    }

    private static void KeepLength(JsonObject holder, string field)
    {
        if (holder[field] is JsonValue value && value.TryGetValue<string>(out var text)) holder[field] = $"({text.Length} chars)";
    }

    /// <summary>Waits until everything queued before the call is on disk (tests, shutdown).</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _queue.Writer.WriteAsync(null, ct);
        await _flushed.WaitAsync(ct);
    }

    private string FileFor(DateOnly day) => Path.Combine(Directory, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");

    private IEnumerable<(DateOnly Day, FileInfo File)> Files()
    {
        if (!System.IO.Directory.Exists(Directory)) yield break;
        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "*.jsonl"))
            if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day))
                yield return (day, new FileInfo(path));
    }

    private async Task WriteLoopAsync()
    {
        var lastPrune = DateOnly.MinValue;
        await foreach (var item in _queue.Reader.ReadAllAsync())
        {
            if (item is not { } entry) { _flushed.Release(); continue; }
            try
            {
                var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
                if (today != lastPrune || _totalBytes < 0) { Prune(today, 0); lastPrune = today; }
                if (_disk is not null && !_disk.HasRoom(out var transition))
                {
                    if (transition is not null) ServerLog.Log(transition);
                    Interlocked.Increment(ref _dropped);
                    continue;
                }
                var bytes = Encoding.UTF8.GetBytes(entry.Line + "\n");
                if (_totalBytes + bytes.Length > MaxBytes) Prune(today, bytes.Length);
                if (_totalBytes + bytes.Length > MaxBytes)
                {
                    Interlocked.Increment(ref _dropped);
                    continue;
                }
                System.IO.Directory.CreateDirectory(Directory);
                await using (var fs = new FileStream(FileFor(entry.Day), FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    await fs.WriteAsync(bytes);
                _totalBytes += bytes.Length;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _dropped);
                ServerLog.Log($"events: log append failed: {ex.GetType().Name}: {ex.Message}");
                _totalBytes = -1; // re-measure next time
            }
        }
    }

    /// <summary>Removes files past retention, then the oldest while <paramref name="needed"/> more bytes would not fit.</summary>
    private void Prune(DateOnly today, long needed)
    {
        var files = Files().OrderBy(f => f.Day).ToList();
        var keepFrom = today.AddDays(-(Days - 1));
        long total = 0;
        var kept = new List<(DateOnly Day, FileInfo File)>();
        foreach (var f in files)
        {
            if (f.Day < keepFrom && TryDelete(f.File, "older than retention")) continue;
            total += f.File.Length;
            kept.Add(f);
        }
        // Oldest whole files first; the file being written (today's or later) is kept.
        foreach (var f in kept)
        {
            if (total + needed <= MaxBytes || f.Day >= today) break;
            var length = f.File.Length;
            if (TryDelete(f.File, "over the size bound")) total -= length;
        }
        _totalBytes = total;
    }

    private static bool TryDelete(FileInfo file, string why)
    {
        try
        {
            file.Delete();
            ServerLog.Log($"events: removed log {file.Name} ({why})");
            return true;
        }
        catch (Exception ex)
        {
            ServerLog.Log($"events: could not remove log {file.Name}: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// Logged events in [<paramref name="fromMs"/>, <paramref name="untilMs"/>] that match, oldest first, at most
    /// <paramref name="limit"/> (the latest ones when there are more). Reads only the days the window covers.
    /// </summary>
    public async Task<IReadOnlyList<JsonElement>> QueryAsync(EventFilter filter, long fromMs, long untilMs, int limit,
        CancellationToken ct)
    {
        var result = new List<JsonElement>();
        if (limit <= 0 || untilMs < fromMs) return result;
        var first = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, fromMs)).UtcDateTime);
        var last = untilMs >= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateOnly.MaxValue
            : DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(untilMs).UtcDateTime);
        foreach (var (day, file) in Files().Where(f => f.Day >= first && f.Day <= last).OrderBy(f => f.Day))
        {
            try
            {
                using var reader = new StreamReader(new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete));
                while (await reader.ReadLineAsync(ct) is { } line)
                {
                    if (Parse(line) is not { } parsed) continue;
                    if (parsed.Event.At < fromMs || parsed.Event.At > untilMs || !filter.Matches(parsed.Event)) continue;
                    result.Add(parsed.Json);
                    if (result.Count > limit) result.RemoveAt(0);
                }
            }
            catch (IOException) { /* pruned while we read */ }
        }
        return result;
    }

    /// <summary>
    /// How these processes ended, by id, with the exit code when it is known and says something of the run: one the user stopped
    /// ended, and did not fail. Only ends of their own or the user's: one lost with its PTY host, ended by a signal, or seen while
    /// the server went down is left out, as is one the log never had. The files are read once: restoring a desktop asks per tile.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, int?>> EndsOfAsync(IReadOnlySet<string> processIds, CancellationToken ct)
    {
        await _endsGate.WaitAsync(ct);
        try
        {
            if (!_endsRead)
            {
                foreach (var (_, file) in Files())
                {
                    try
                    {
                        using var reader = new StreamReader(new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete));
                        while (await reader.ReadLineAsync(ct) is { } line) NoteEnd(line);
                    }
                    catch (IOException) { /* pruned while we read */ }
                }
                _endsRead = true;
            }
        }
        finally { _endsGate.Release(); }
        return processIds.Where(_ends.ContainsKey).ToDictionary(id => id, id => _ends.GetValueOrDefault(id), StringComparer.Ordinal);
    }

    /// <summary>Ends by process id: what this server logs, and from the first question on what the files hold.</summary>
    private readonly ConcurrentDictionary<string, int?> _ends = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _endsGate = new(1, 1);
    private bool _endsRead;

    private void NoteEnd(string line)
    {
        if (!line.Contains($"\"{EventTypes.ProcessExited}\"", StringComparison.Ordinal) || Parse(line) is not { } parsed
            || parsed.Event.Type != EventTypes.ProcessExited || parsed.Event.Subject.ProcessId is not { } id
            || !parsed.Json.TryGetProperty("data", out var data) || data.TryGetProperty("serverStopping", out _)) return;
        var cause = data.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.Object
            && o.TryGetProperty("cause", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
        if (cause is "lost" or "interrupted" or RunOutcome.Crashed || cause.StartsWith("killed-", StringComparison.Ordinal)
            || cause.StartsWith("signal-", StringComparison.Ordinal)) return;
        _ends[id] = cause != "cancelled" && data.TryGetProperty("exitCode", out var code) && code.TryGetInt32(out var value) ? value : null;
    }

    /// <summary>A logged line read back: enough of the event to filter it, and the line itself to answer with.</summary>
    internal static (BeagleEvent Event, JsonElement Json)? Parse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string? S(JsonElement o, string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var subject = root.TryGetProperty("subject", out var sub) && sub.ValueKind == JsonValueKind.Object
                ? new EventSubject(S(sub, "processId"), S(sub, "paneId"), S(sub, "sessionManagerId"), S(sub, "desktopId"))
                : EventSubject.None;
            var at = root.TryGetProperty("at", out var a) && a.TryGetInt64(out var av) ? av : 0;
            var e = new BeagleEvent(S(root, "id") ?? "", 0, at, S(root, "type") ?? "", subject, null, null);
            return (e, root.Clone());
        }
        catch (JsonException) { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        try { await _writer.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception) { /* shutting down */ }
    }
}
