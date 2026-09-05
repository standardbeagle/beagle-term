using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>Identity and provenance of one persisted transcript, the first line of its file.</summary>
internal sealed record TranscriptHeader
{
    /// <summary>Format marker; a file whose first line lacks it is not ours and is skipped.</summary>
    public int BeagleTranscript { get; init; } = 1;
    public string Kind { get; init; } = string.Empty;
    /// <summary>The caller's key, verbatim: an index key, a session id, a process id.</summary>
    public string Key { get; init; } = string.Empty;
    public string? Command { get; init; }
    public string? Cwd { get; init; }
    /// <summary>The daemon that wrote it. What separates "restarted" from "closed" on recovery.</summary>
    public string? DaemonInstanceId { get; init; }
    /// <summary>
    /// The provider's own id for the conversation, when it has one and it can be resumed by it
    /// — an ACP agent's <c>session/new</c> id. Null for surfaces whose id is already the key.
    /// </summary>
    public string? AgentSessionId { get; init; }
    public DateTime Created { get; init; } = DateTime.UtcNow;
}

/// <summary>A transcript read back from disk: its header, its lines, and when it last grew.</summary>
internal sealed record RecoveredTranscript(
    TranscriptHeader Header,
    IReadOnlyList<string> Lines,
    DateTime LastWriteUtc);

/// <summary>
/// Durable, bounded, line-oriented storage for what the daemon would otherwise hold only in
/// memory: a session's execution history, an agent chat's notification transcript, a pipes
/// process's protocol stream.
///
/// <para>
/// The daemon keeps every live thing in memory and the GUI's database keeps only the BINDING
/// (which desktop held which session). A daemon restart therefore left restore with records
/// that pointed at nothing: the tombstone could say "the daemon restarted" and nothing else.
/// This is the "something else". It lives on the host that owns the session — a remote
/// session's history belongs to the remote host, the same reasoning that put the PSReadLine
/// history file there — so the GUI database is deliberately not where it goes.
/// </para>
/// <para>
/// One file per (kind, key) under <c>&lt;data&gt;/transcripts/&lt;kind&gt;/</c>. The file name is a
/// hash of the key, never the key: keys are client-supplied ids and index keys, and a path
/// component built from one is a traversal. The first line is a <see cref="TranscriptHeader"/>;
/// every later line is whatever the caller appended, opaque to the store. Writes go through one
/// bounded channel drained by one writer task, so the hot paths (every output chunk, every
/// agent delta) enqueue and return. Persistence is best effort: a full channel drops the write
/// and counts it, it never blocks a PTY read loop.
/// </para>
/// <para>
/// Bounds, because a file that grows forever is the OOM in a new place: each file is capped
/// (<see cref="MaxFileBytes"/>) and compacted to its newer half when it overflows; a single line
/// over <see cref="MaxLineBytes"/> is dropped; files untouched for longer than the retention
/// window are deleted when the daemon starts. Everything is also deleted the moment the user
/// ends the thing it describes (a closed chat, a shut-down desktop) — retention is for the
/// transcripts nobody came back for.
/// </para>
/// </summary>
internal sealed class TranscriptStore : IAsyncDisposable
{
    internal const string DirectoryEnvVar = "BEAGLE_TRANSCRIPT_DIR";
    internal const string DisabledValue = "off";

    /// <summary>Per-file cap; the file is compacted to its newer half past this.</summary>
    internal static readonly long MaxFileBytes = ParseEnvLong("BEAGLE_TRANSCRIPT_FILE_BYTES", 8L * 1024 * 1024);
    /// <summary>A single line larger than this is dropped rather than written.</summary>
    internal const int MaxLineBytes = 4 * 1024 * 1024;
    /// <summary>Files untouched this long are swept at daemon start.</summary>
    internal static readonly TimeSpan Retention =
        TimeSpan.FromDays(Math.Clamp(ParseEnvLong("BEAGLE_TRANSCRIPT_RETENTION_DAYS", 7), 1, 365));
    private const int QueueCapacity = 65536;

    private static readonly JsonSerializerOptions HeaderJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _root;
    private readonly long _maxFileBytes;
    private readonly Channel<Op> _queue;
    private readonly Task _writer;
    private readonly Dictionary<string, long> _sizes = new(StringComparer.Ordinal);
    private long _dropped;
    private int _disposed;

    private abstract record Op;
    private sealed record AppendOp(string Path, string Line) : Op;
    private sealed record ResetOp(string Path, string Header, IReadOnlyList<string> Lines) : Op;
    private sealed record DeleteOp(string Path) : Op;
    private sealed record UpdateHeaderOp(string Path, Func<TranscriptHeader, TranscriptHeader> Mutate) : Op;
    private sealed record FlushOp(TaskCompletionSource Done) : Op;

    public string Root => _root;
    /// <summary>Writes refused because the queue was full. Diagnostic only.</summary>
    public long DroppedWrites => Interlocked.Read(ref _dropped);

    public TranscriptStore(string root, long? maxFileBytes = null)
    {
        _root = root;
        _maxFileBytes = maxFileBytes ?? MaxFileBytes;
        _queue = Channel.CreateBounded<Op>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
        _writer = Task.Run(DrainAsync);
    }

    /// <summary>
    /// The production store for this instance, or null when persistence is switched off
    /// (<c>BEAGLE_TRANSCRIPT_DIR=off</c>). The directory defaults to the instance's data
    /// directory, so two instances never read each other's transcripts — the same isolation the
    /// database and the socket namespace get.
    /// </summary>
    public static TranscriptStore? OpenDefault()
    {
        var configured = Environment.GetEnvironmentVariable(DirectoryEnvVar);
        if (string.Equals(configured?.Trim(), DisabledValue, StringComparison.OrdinalIgnoreCase))
            return null;
        var root = !string.IsNullOrWhiteSpace(configured)
            ? configured
            : Path.Combine(BeagleTermPaths.DataDirectory, "transcripts");
        try
        {
            return new TranscriptStore(root);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Transcript store unavailable at {root}: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    // ---- writes (enqueue and return) ----

    /// <summary>Starts a transcript: (re)creates the file holding only its header.</summary>
    public void Begin(string kind, string key, TranscriptHeader header)
        => Enqueue(new ResetOp(PathFor(kind, key), SerializeHeader(header with { Kind = kind, Key = key }), []));

    /// <summary>Rewrites a transcript wholesale: header plus <paramref name="lines"/>.</summary>
    public void Reset(string kind, string key, TranscriptHeader header, IReadOnlyList<string> lines)
        => Enqueue(new ResetOp(PathFor(kind, key), SerializeHeader(header with { Kind = kind, Key = key }), lines));

    /// <summary>Appends one line. A line containing a newline is stored escaped, never split.</summary>
    public void Append(string kind, string key, string line)
    {
        if (line.Length > MaxLineBytes / sizeof(char) && Encoding.UTF8.GetByteCount(line) > MaxLineBytes)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }
        Enqueue(new AppendOp(PathFor(kind, key), line));
    }

    public void Delete(string kind, string key) => Enqueue(new DeleteOp(PathFor(kind, key)));

    /// <summary>
    /// Rewrites a transcript's header, keeping its lines. For facts learned after Begin — an
    /// agent's own session id arrives only once the agent has answered.
    /// </summary>
    public void UpdateHeader(string kind, string key, Func<TranscriptHeader, TranscriptHeader> mutate)
        => Enqueue(new UpdateHeaderOp(PathFor(kind, key), mutate));

    /// <summary>Waits until every write enqueued before this call has reached the file system.</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite(new FlushOp(tcs))) return;
        await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Best-effort synchronous flush with a deadline, for shutdown paths that cannot await.</summary>
    public void FlushBlocking(TimeSpan timeout)
    {
        try { FlushAsync().Wait(timeout); }
        catch { /* shutdown is proceeding regardless */ }
    }

    // ---- reads ----

    /// <summary>
    /// Reads one transcript, after draining pending writes so a caller never reads behind its own
    /// appends. Null when there is none, or when the file is not a transcript of ours.
    /// </summary>
    public async Task<RecoveredTranscript?> LoadAsync(string kind, string key, CancellationToken ct = default)
    {
        await FlushAsync(ct).ConfigureAwait(false);
        return ReadFile(PathFor(kind, key));
    }

    /// <summary>Every transcript of a kind on disk. Meant for daemon start, before any write.</summary>
    public IReadOnlyList<RecoveredTranscript> LoadAll(string kind)
    {
        // Behind our own queue, as LoadAsync is: a caller that just wrote must see its write.
        FlushBlocking(TimeSpan.FromSeconds(5));
        var dir = Path.Combine(_root, SafeKind(kind));
        if (!Directory.Exists(dir)) return [];
        var list = new List<RecoveredTranscript>();
        foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl"))
        {
            var t = ReadFile(file);
            if (t is not null) list.Add(t);
        }
        list.Sort((a, b) => a.Header.Created.CompareTo(b.Header.Created));
        return list;
    }

    /// <summary>Deletes transcripts untouched for longer than <see cref="Retention"/>. Returns the count.</summary>
    public int SweepStale(DateTime? nowUtc = null)
    {
        if (!Directory.Exists(_root)) return 0;
        var cutoff = (nowUtc ?? DateTime.UtcNow) - Retention;
        var swept = 0;
        foreach (var file in Directory.EnumerateFiles(_root, "*.jsonl", SearchOption.AllDirectories))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) >= cutoff) continue;
                File.Delete(file);
                swept++;
            }
            catch (Exception ex)
            {
                ServerLog.Log($"Transcript sweep skipped {Path.GetFileName(file)}: {ex.GetType().Name}");
            }
        }
        return swept;
    }

    // ---- internals ----

    private void Enqueue(Op op)
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        if (!_queue.Writer.TryWrite(op)) Interlocked.Increment(ref _dropped);
    }

    private static string SerializeHeader(TranscriptHeader header) => JsonSerializer.Serialize(header, HeaderJson);

    private static string SafeKind(string kind)
    {
        foreach (var c in kind)
            if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')
                throw new ArgumentException($"Transcript kind '{kind}' is not a plain identifier", nameof(kind));
        return kind;
    }

    /// <summary>
    /// <c>&lt;root&gt;/&lt;kind&gt;/&lt;sha256(key)[..32]&gt;.jsonl</c>. Hashing is what makes an
    /// arbitrary key safe as a file name; the header keeps the real key for recovery.
    /// </summary>
    internal string PathFor(string kind, string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant();
        return Path.Combine(_root, SafeKind(kind), hash + ".jsonl");
    }

    private static RecoveredTranscript? ReadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var reader = new StreamReader(path, Encoding.UTF8);
            var first = reader.ReadLine();
            if (first is null) return null;
            TranscriptHeader? header;
            try { header = JsonSerializer.Deserialize<TranscriptHeader>(first, HeaderJson); }
            catch (JsonException) { return null; }
            if (header is null || header.BeagleTranscript != 1) return null;

            var lines = new List<string>();
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (line.Length == 0) continue;
                lines.Add(Unescape(line));
            }
            return new RecoveredTranscript(header, lines, File.GetLastWriteTimeUtc(path));
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Transcript read failed for {Path.GetFileName(path)}: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    // Lines are opaque to the store but the file is line-framed, so an embedded newline in a
    // caller's line must not become two lines. JSON payloads never contain a raw newline; a
    // base64 chunk never does either; this is belt and braces for anything else.
    private static string Escape(string line) => line.Contains('\n') || line.Contains('\r')
        ? line.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Insert(0, "\u0001")
        : line;

    private static string Unescape(string line)
    {
        if (line.Length == 0 || line[0] != '\u0001') return line;
        var sb = new StringBuilder(line.Length);
        for (var i = 1; i < line.Length; i++)
        {
            var c = line[i];
            if (c != '\\' || i + 1 >= line.Length) { sb.Append(c); continue; }
            var n = line[++i];
            sb.Append(n switch { 'n' => '\n', 'r' => '\r', _ => n });
        }
        return sb.ToString();
    }

    private async Task DrainAsync()
    {
        var reader = _queue.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out var op))
            {
                try { Apply(op); }
                catch (Exception ex)
                {
                    ServerLog.Log($"Transcript write failed: {ex.GetType().Name}: {ex.Message}");
                    if (op is FlushOp f) f.Done.TrySetResult();
                }
            }
        }
    }

    private void Apply(Op op)
    {
        switch (op)
        {
            case FlushOp flush:
                flush.Done.TrySetResult();
                break;

            case DeleteOp del:
                _sizes.Remove(del.Path);
                if (File.Exists(del.Path)) File.Delete(del.Path);
                break;

            case ResetOp reset:
                WriteWhole(reset.Path, reset.Header, reset.Lines);
                break;

            case UpdateHeaderOp update:
            {
                var current = ReadFile(update.Path);
                if (current is null) return; // deleted, or never begun: nothing to amend
                WriteWhole(update.Path, SerializeHeader(update.Mutate(current.Header)), current.Lines);
                break;
            }

            case AppendOp append:
            {
                var size = SizeOf(append.Path);
                if (size < 0)
                {
                    // Appending to a transcript nobody began: it was deleted (the user ended it)
                    // or never created. Silently dropping is right — a headerless file would be
                    // unreadable anyway, and resurrecting a deleted transcript is the bug.
                    return;
                }
                var bytes = Encoding.UTF8.GetBytes(Escape(append.Line) + "\n");
                if (size + bytes.Length > _maxFileBytes)
                {
                    Compact(append.Path);
                    size = SizeOf(append.Path);
                    if (size < 0) return;
                }
                using (var fs = new FileStream(append.Path, FileMode.Append, FileAccess.Write, FileShare.Read))
                    fs.Write(bytes);
                _sizes[append.Path] = size + bytes.Length;
                break;
            }
        }
    }

    private long SizeOf(string path)
    {
        if (_sizes.TryGetValue(path, out var known)) return known;
        var info = new FileInfo(path);
        if (!info.Exists) return -1;
        _sizes[path] = info.Length;
        return info.Length;
    }

    private void WriteWhole(string path, string header, IReadOnlyList<string> lines)
    {
        var dir = Path.GetDirectoryName(path)!;
        EnsureDirectory(dir);
        var temp = path + ".tmp";
        long written;
        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var w = new StreamWriter(fs, new UTF8Encoding(false)))
        {
            w.WriteLine(header);
            // Keep the newest lines that fit the cap; the oldest are the ones a reader misses least.
            var budget = _maxFileBytes - Encoding.UTF8.GetByteCount(header) - 1;
            var start = 0;
            long total = 0;
            for (var i = lines.Count - 1; i >= 0; i--)
            {
                var len = Encoding.UTF8.GetByteCount(lines[i]) + 1;
                if (total + len > budget) { start = i + 1; break; }
                total += len;
            }
            for (var i = start; i < lines.Count; i++) w.WriteLine(Escape(lines[i]));
            w.Flush();
            written = fs.Length;
        }
        File.Move(temp, path, overwrite: true);
        RestrictMode(path);
        _sizes[path] = written;
    }

    /// <summary>Rewrites a file that hit the cap keeping its header and the newer half of its lines.</summary>
    private void Compact(string path)
    {
        var current = ReadFile(path);
        if (current is null) { _sizes.Remove(path); return; }
        var keepFrom = current.Lines.Count / 2;
        var kept = current.Lines.Skip(keepFrom).ToList();
        WriteWhole(path, SerializeHeader(current.Header), kept);
    }

    private static void EnsureDirectory(string dir)
    {
        if (Directory.Exists(dir)) return;
        Directory.CreateDirectory(dir);
        RestrictMode(dir, directory: true);
    }

    private static void RestrictMode(string path, bool directory = false)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path, directory
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch { /* best effort; the data directory is already owner-only */ }
    }

    private static long ParseEnvLong(string name, long fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return long.TryParse(raw, out var v) && v > 0 ? v : fallback;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _queue.Writer.TryComplete();
        try { await _writer.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch { /* the remaining writes are lost; the daemon is going away */ }
    }
}
