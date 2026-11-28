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

    /// <summary>
    /// Cap on the whole transcript directory. The per-file cap bounds one transcript and the
    /// retention bounds how long one lingers, but neither bounds how MANY there are: a week of
    /// busy sessions at 8 MB each is gigabytes. Past this, the least recently written files are
    /// deleted until the directory fits again — at daemon start, and from the writer every
    /// <see cref="TotalCheckEveryBytes"/> written. Never less than one file's cap.
    /// </summary>
    internal static readonly long MaxTotalBytes = ParseEnvLong("BEAGLE_TRANSCRIPT_TOTAL_BYTES", 256L * 1024 * 1024);

    /// <summary>A leftover <c>.tmp</c> from a rewrite interrupted by a kill is removed once this old.</summary>
    internal static readonly TimeSpan TempFileRetention = TimeSpan.FromHours(1);

    private const int QueueCapacity = 65536;

    /// <summary>
    /// Bytes of APPEND payload the queue may hold. The queue's operation bound alone admits
    /// 65536 appends of up to <see cref="MaxLineBytes"/> each — hundreds of GB — so a stalled writer
    /// (a slow disk, a wedged mount) turned a PTY read loop's output into heap. Appends past this
    /// are dropped and counted, never blocked on.
    /// </summary>
    internal static readonly long MaxQueuedAppendBytes = ParseEnvLong("BEAGLE_TRANSCRIPT_QUEUE_BYTES", 32L * 1024 * 1024);
    /// <summary>
    /// Bytes of control payload (reset lines) the queue may hold. A separate budget from
    /// appends so a flood of appends can never starve a flush, header, reset or delete of room.
    /// </summary>
    internal static readonly long MaxQueuedControlBytes = 2 * MaxQueuedAppendBytes;

    private static readonly JsonSerializerOptions HeaderJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _root;
    private readonly long _maxFileBytes;
    private readonly Func<string, Stream> _openRead;
    private readonly int _maxTrackedSizes;
    private readonly Channel<Op> _queue;
    private readonly Task _writer;
    private readonly Dictionary<string, long> _sizes = new(StringComparer.Ordinal);
    private readonly long _maxQueuedAppendBytes;
    private readonly long _maxQueuedControlBytes;
    private long _queuedAppendBytes;
    private long _queuedControlBytes;
    private long _dropped;
    private int _disposed;
    private readonly long _maxTotalBytes;
    private readonly long _totalCheckEveryBytes;
    private readonly DiskSpaceGuard _disk;
    /// <summary>Bytes written since the writer last measured the directory. Writer task only.</summary>
    private long _writtenSinceTotalCheck;

    /// <summary>How many written bytes between two total-size checks: an eighth of the cap, at least one file's cap.</summary>
    internal long TotalCheckEveryBytes => _totalCheckEveryBytes;

    /// <summary>
    /// The first control (reset, delete, header update) that failed since the last flush. Writer
    /// task only. A flush reports it: "everything before this is on disk" is false once a control
    /// failed, and a caller that drops its retryable state on a green flush would otherwise lose
    /// track of a transcript that is still there.
    /// </summary>
    private Exception? _controlFailure;

    /// <summary>Queued payload bytes the op holds; released when the writer has finished with it.</summary>
    private abstract record Op
    {
        public long Weight { get; init; }

        /// <summary>Completed when the writer has applied a control op, faulted if it failed.</summary>
        public TaskCompletionSource? Ack { get; init; }
    }

    /// <summary><paramref name="Bytes"/> is the final serialized record: escaped, newline-terminated, UTF-8.</summary>
    private sealed record AppendOp(string Path, byte[] Bytes) : Op;
    private sealed record ResetOp(string Path, string Header, IReadOnlyList<string> Lines) : Op;
    private sealed record DeleteOp(string Path) : Op;
    private sealed record UpdateHeaderOp(string Path, Func<TranscriptHeader, TranscriptHeader> Mutate) : Op;
    private sealed record FlushOp(TaskCompletionSource Done) : Op;
    private sealed record ReadOp(string Path, TaskCompletionSource<RecoveredTranscript?> Done) : Op;
    private sealed record ReadAllOp(string Directory, TaskCompletionSource<IReadOnlyList<RecoveredTranscript>> Done,
        List<RecoveredTranscript> Partial) : Op;

    public string Root => _root;
    /// <summary>Appends refused by the size limit, byte budget, full queue, or closed store. Diagnostic only.</summary>
    public long DroppedWrites => Interlocked.Read(ref _dropped);

    /// <summary>Payload bytes currently queued behind the writer. Test seam.</summary>
    internal long QueuedAppendBytes => Interlocked.Read(ref _queuedAppendBytes);
    internal long QueuedControlBytes => Interlocked.Read(ref _queuedControlBytes);

    public TranscriptStore(string root, long? maxFileBytes = null, int queueCapacity = QueueCapacity,
        Func<string, Stream>? openRead = null, int maxTrackedSizes = MaxTrackedSizes,
        long? maxQueuedAppendBytes = null, long? maxQueuedControlBytes = null,
        long? maxTotalBytes = null, DiskSpaceGuard? diskGuard = null)
    {
        _root = root;
        _maxFileBytes = maxFileBytes ?? MaxFileBytes;
        _maxTotalBytes = Math.Max(maxTotalBytes ?? MaxTotalBytes, _maxFileBytes);
        _totalCheckEveryBytes = Math.Max(_maxTotalBytes / 8, Math.Min(_maxFileBytes, _maxTotalBytes));
        _disk = diskGuard ?? new DiskSpaceGuard(root, DiskSpaceGuard.FloorFromEnvironment(), "transcript appends");
        _maxQueuedAppendBytes = maxQueuedAppendBytes ?? MaxQueuedAppendBytes;
        _maxQueuedControlBytes = maxQueuedControlBytes ?? MaxQueuedControlBytes;
        _openRead = openRead ?? (path => File.OpenRead(path));
        _maxTrackedSizes = Math.Max(1, maxTrackedSizes);
        _queue = Channel.CreateBounded<Op>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            // TryWrite must report rejection; DropWrite returns true even for a dropped flush.
            FullMode = BoundedChannelFullMode.Wait,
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

    // ---- writes (enqueue and return; controls throw if full or disposed) ----

    /// <summary>Starts a transcript: (re)creates the file holding only its header.</summary>
    public void Begin(string kind, string key, TranscriptHeader header)
        => Reset(kind, key, header, []);

    /// <summary>Rewrites a transcript wholesale: header plus <paramref name="lines"/>.</summary>
    public void Reset(string kind, string key, TranscriptHeader header, IReadOnlyList<string> lines)
        => Enqueue(BuildReset(kind, key, header, lines));

    /// <summary>
    /// <see cref="Reset"/> whose task completes when the rewrite is on disk and faults with the
    /// I/O failure if it is not. A refused enqueue throws HERE, synchronously, exactly as Reset
    /// does — so a caller can take the reset's place in the queue under its own lock, and only
    /// then commit the state the rewrite describes. Not an async method for that reason.
    /// </summary>
    public Task ResetAsync(string kind, string key, TranscriptHeader header, IReadOnlyList<string> lines,
        CancellationToken ct = default)
    {
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(BuildReset(kind, key, header, lines) with { Ack = ack });
        return ack.Task.WaitAsync(ct);
    }

    private ResetOp BuildReset(string kind, string key, TranscriptHeader header, IReadOnlyList<string> lines)
    {
        var serialized = SerializeHeader(header with { Kind = kind, Key = key });
        long weight = Encoding.UTF8.GetByteCount(serialized);
        foreach (var l in lines) weight += Encoding.UTF8.GetByteCount(l);
        return new ResetOp(PathFor(kind, key), serialized, lines) { Weight = weight };
    }

    /// <summary>Appends one line. A line containing a newline is stored escaped, never split.</summary>
    public void Append(string kind, string key, string line)
    {
        // Every UTF-16 unit encodes to at least one UTF-8 byte, so a line longer than the limit in
        // chars is over it in bytes without being encoded. Anything shorter is measured in its final
        // serialized form (escaped, newline-terminated): a char count under the limit says nothing
        // about bytes, since one char is up to three.
        if (line.Length > MaxLineBytes)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }
        var bytes = Encoding.UTF8.GetBytes(Escape(line) + "\n");
        if (bytes.Length > MaxLineBytes || bytes.Length > _maxFileBytes)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }
        Enqueue(new AppendOp(PathFor(kind, key), bytes) { Weight = bytes.Length });
    }

    /// <summary>
    /// Appends <paramref name="raw"/> as one base64 line — byte for byte what
    /// <c>Append(kind, key, Convert.ToBase64String(raw))</c> writes (base64 has no newline to
    /// escape and is ASCII, so its UTF-8 is its chars), encoded straight into the queued record
    /// with no string in between. A pipes process's per-chunk transcript line.
    /// </summary>
    public void AppendBase64(string kind, string key, ReadOnlySpan<byte> raw)
    {
        var encoded = (long)System.Buffers.Text.Base64.GetMaxEncodedToUtf8Length(raw.Length) + 1;
        if (encoded > MaxLineBytes || encoded > _maxFileBytes)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }
        var bytes = new byte[encoded];
        System.Buffers.Text.Base64.EncodeToUtf8(raw, bytes, out _, out var written);
        bytes[written] = (byte)'\n';
        Enqueue(new AppendOp(PathFor(kind, key), bytes) { Weight = bytes.Length });
    }

    public void Delete(string kind, string key) => Enqueue(new DeleteOp(PathFor(kind, key)));

    /// <summary>
    /// Deletes a transcript and completes when the file is gone; faults with the I/O failure if
    /// it could not be removed. Use this when the caller keeps state it can only drop once the
    /// delete has actually happened.
    /// </summary>
    public Task DeleteAsync(string kind, string key, CancellationToken ct = default)
        => EnqueueAcknowledged(new DeleteOp(PathFor(kind, key)), ct);

    /// <summary>
    /// Rewrites a transcript's header, keeping its lines. For facts learned after Begin — an
    /// agent's own session id arrives only once the agent has answered.
    /// </summary>
    public void UpdateHeader(string kind, string key, Func<TranscriptHeader, TranscriptHeader> mutate)
        => Enqueue(new UpdateHeaderOp(PathFor(kind, key), mutate));

    /// <summary>
    /// Waits for prior queued writes. Throws if the bounded queue cannot accept the barrier, and
    /// with the failure of any reset, delete or header update since the previous flush — a flush
    /// that succeeds means those reached the disk.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new FlushOp(tcs));
        await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task EnqueueAcknowledged(Op op, CancellationToken ct)
    {
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(op with { Ack = ack });
        await ack.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Best-effort synchronous flush with a deadline, for shutdown paths that cannot await.</summary>
    public void FlushBlocking(TimeSpan timeout)
    {
        try { FlushAsync().Wait(timeout); }
        catch { /* shutdown is proceeding regardless */ }
    }

    // ---- reads ----

    /// <summary>
    /// Reads one transcript in queue order, before later writes can change it.
    /// Null when there is none, or when the file is not a transcript of ours.
    /// Read failures propagate: callers must not replace a transcript they could not read.
    /// </summary>
    public async Task<RecoveredTranscript?> LoadAsync(string kind, string key, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<RecoveredTranscript?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new ReadOp(PathFor(kind, key), tcs));
        return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>How long <see cref="LoadAll"/> waits for the writer to finish reading a kind.</summary>
    internal static readonly TimeSpan LoadAllTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Every READABLE transcript of a kind on disk, oldest first. Meant for daemon start, before
    /// any write.
    ///
    /// <para>
    /// This runs from the agent handlers' constructors, i.e. while the daemon starts, so it does
    /// not throw on what it finds: a file it cannot open or read is logged and skipped (and left
    /// on disk — a failed read is not evidence the transcript is gone, so nothing here deletes
    /// it), an unlistable directory is logged and yields nothing, and a read that outlasts
    /// <see cref="LoadAllTimeout"/> returns what had been read so far with a warning. It used to
    /// fail the whole call on any one of those, and one unreadable file then stopped the daemon
    /// starting at all — taking every live-session promise with it. Only a refused enqueue (a full
    /// or disposed queue, which cannot happen at start) still throws, as every control does.
    /// </para>
    /// </summary>
    public IReadOnlyList<RecoveredTranscript> LoadAll(string kind, TimeSpan? timeout = null)
        => LoadAll(kind, out _, timeout);

    /// <summary>
    /// <see cref="LoadAll(string,TimeSpan?)"/>, also handing back the read itself when it did NOT
    /// finish: <paramref name="remainder"/> is null when the list is complete, and otherwise the
    /// task that completes with the full list once the writer gets there (or faults if it never
    /// does). A partial list is not an inventory, and a caller that answers "gone" for what is
    /// missing from it must know which kind it holds.
    /// </summary>
    public IReadOnlyList<RecoveredTranscript> LoadAll(string kind,
        out Task<IReadOnlyList<RecoveredTranscript>>? remainder, TimeSpan? timeout = null)
    {
        remainder = null;
        var tcs = new TaskCompletionSource<IReadOnlyList<RecoveredTranscript>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var partial = new List<RecoveredTranscript>();
        Enqueue(new ReadAllOp(Path.Combine(_root, SafeKind(kind)), tcs, partial));
        try
        {
            return tcs.Task.WaitAsync(timeout ?? LoadAllTimeout).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            remainder = tcs.Task;
            List<RecoveredTranscript> soFar;
            lock (partial) soFar = [.. partial];
            SortOldestFirst(soFar);
            ServerLog.Log($"Transcript load for '{kind}' timed out after " +
                $"{(timeout ?? LoadAllTimeout).TotalSeconds:F0}s; recovering the {soFar.Count} read so far");
            return soFar;
        }
        catch (Exception ex)
        {
            // ReadAll does not throw; this is a writer that failed around it. Not an inventory
            // either: the (faulted) read goes back as the remainder.
            ServerLog.Log($"Transcript load for '{kind}' failed: {ex.GetType().Name}: {ex.Message}");
            remainder = tcs.Task;
            List<RecoveredTranscript> soFar;
            lock (partial) soFar = [.. partial];
            SortOldestFirst(soFar);
            return soFar;
        }
    }

    private IReadOnlyList<RecoveredTranscript> ReadAll(string dir, List<RecoveredTranscript> partial)
    {
        string[] files;
        try { files = Directory.GetFiles(dir, "*.jsonl"); }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex)
        {
            ServerLog.Log($"Transcript directory unreadable ({Path.GetFileName(dir)}): {ex.GetType().Name}: {ex.Message}");
            return [];
        }
        foreach (var file in files)
        {
            RecoveredTranscript? t;
            try { t = ReadFile(file); }
            catch (Exception ex)
            {
                // ReadFile logs the read itself; an open failure it rethrows unlogged.
                ServerLog.Log($"Skipping unreadable transcript {Path.GetFileName(file)}: {ex.GetType().Name}: {ex.Message}");
                continue;
            }
            if (t is not null) lock (partial) partial.Add(t);
        }
        List<RecoveredTranscript> list;
        lock (partial) list = [.. partial];
        SortOldestFirst(list);
        return list;
    }

    private static void SortOldestFirst(List<RecoveredTranscript> list)
        => list.Sort((a, b) => a.Header.Created.CompareTo(b.Header.Created));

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
        // A rewrite (WriteWhole) killed between creating its .tmp and the rename leaves the .tmp
        // behind, and nothing else ever looks at one. An hour is far past any live rewrite.
        var tempCutoff = (nowUtc ?? DateTime.UtcNow) - TempFileRetention;
        foreach (var file in Directory.EnumerateFiles(_root, "*.jsonl.tmp", SearchOption.AllDirectories))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) >= tempCutoff) continue;
                File.Delete(file);
                swept++;
            }
            catch (Exception ex)
            {
                ServerLog.Log($"Transcript sweep could not remove leftover {Path.GetFileName(file)}: {ex.GetType().Name}");
            }
        }
        return swept;
    }

    /// <summary>
    /// Deletes the least recently written transcripts until the directory holds at most
    /// <paramref name="maxTotalBytes"/> (default: this store's cap). Returns how many files went.
    /// Safe to call only where nothing else writes — at daemon start, before the first write, or
    /// from the writer task itself (<see cref="MaybeEnforceTotalCap"/>). Never throws: a file that
    /// cannot be measured or deleted is logged and skipped.
    /// </summary>
    public int EnforceTotalCap(long? maxTotalBytes = null)
    {
        var cap = maxTotalBytes ?? _maxTotalBytes;
        if (!Directory.Exists(_root)) return 0;

        var files = new List<(string Path, long Length, DateTime Written)>();
        long total = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(_root, "*.jsonl*", SearchOption.AllDirectories))
            {
                try
                {
                    var info = new FileInfo(path);
                    files.Add((path, info.Length, info.LastWriteTimeUtc));
                    total += info.Length;
                }
                catch (Exception ex)
                {
                    ServerLog.Log($"Transcript size check skipped {Path.GetFileName(path)}: {ex.GetType().Name}");
                }
            }
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Transcript size check failed: {ex.GetType().Name}: {ex.Message}");
            return 0;
        }
        if (total <= cap) return 0;

        var before = total;
        var removed = 0;
        foreach (var (path, length, _) in files.OrderBy(f => f.Written))
        {
            if (total <= cap) break;
            try
            {
                File.Delete(path);
                _sizes.Remove(path);
                total -= length;
                removed++;
            }
            catch (Exception ex)
            {
                ServerLog.Log($"Transcript cap could not remove {Path.GetFileName(path)}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        ServerLog.Log($"Transcript directory was {before} bytes, over its {cap}-byte cap " +
            $"(BEAGLE_TRANSCRIPT_TOTAL_BYTES); removed the {removed} least recently written, now {total} bytes");
        return removed;
    }

    /// <summary>Writer task only: re-measures the directory once enough has been written since the last look.</summary>
    private void MaybeEnforceTotalCap(long justWritten)
    {
        _writtenSinceTotalCheck += justWritten;
        if (_writtenSinceTotalCheck < _totalCheckEveryBytes) return;
        _writtenSinceTotalCheck = 0;
        EnforceTotalCap();
    }

    // ---- internals ----

    private void Enqueue(Op op)
    {
        var isAppend = op is AppendOp;
        var queueFull = false;
        if (Volatile.Read(ref _disposed) == 0)
        {
            // Appends and controls draw on separate byte budgets: a flood of appends exhausts only
            // its own, so a flush/reset/header/delete is never refused for want of bytes it was
            // promised. The reservation is taken before the write and returned on any refusal.
            ref var queued = ref (isAppend ? ref _queuedAppendBytes : ref _queuedControlBytes);
            var limit = isAppend ? _maxQueuedAppendBytes : _maxQueuedControlBytes;
            if (Interlocked.Add(ref queued, op.Weight) <= limit)
            {
                if (_queue.Writer.TryWrite(op)) return;
                queueFull = true;
            }
            Interlocked.Add(ref queued, -op.Weight);
            if (!queueFull && !isAppend && Volatile.Read(ref _disposed) == 0)
                throw new InvalidOperationException("Transcript queue byte budget exceeded; control operation was not accepted");
        }
        if (isAppend)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }
        // Controls never disappear silently and never wait behind an unbounded list of producers.
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        throw new InvalidOperationException("Transcript queue is full; control operation was not accepted");
    }

    private void Release(Op op)
    {
        if (op.Weight == 0) return;
        if (op is AppendOp) Interlocked.Add(ref _queuedAppendBytes, -op.Weight);
        else Interlocked.Add(ref _queuedControlBytes, -op.Weight);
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

    private RecoveredTranscript? ReadFile(string path)
    {
        Stream stream;
        // Exists masks access and I/O errors as absence. Open the path to distinguish them.
        try { stream = _openRead(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        try
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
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
            throw;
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
                try
                {
                    Apply(op);
                    op.Ack?.TrySetResult();
                }
                catch (Exception ex)
                {
                    switch (op)
                    {
                        case ReadOp read: read.Done.TrySetException(ex); break;
                        case ReadAllOp readAll: readAll.Done.TrySetException(ex); break;
                        case FlushOp flush: flush.Done.TrySetException(ex); break;
                        case ResetOp or DeleteOp or UpdateHeaderOp: _controlFailure ??= ex; break;
                    }
                    op.Ack?.TrySetException(ex);
                    ServerLog.Log($"Transcript operation failed: {ex.GetType().Name}: {ex.Message}");
                }
                finally { Release(op); }
            }
        }
    }

    private void Apply(Op op)
    {
        switch (op)
        {
            case ReadOp read:
                read.Done.TrySetResult(ReadFile(read.Path));
                break;

            case ReadAllOp readAll:
                readAll.Done.TrySetResult(ReadAll(readAll.Directory, readAll.Partial));
                break;

            case FlushOp flush:
            {
                var failure = _controlFailure;
                _controlFailure = null;
                if (failure is null) flush.Done.TrySetResult();
                else flush.Done.TrySetException(failure);
                break;
            }

            case DeleteOp del:
                _sizes.Remove(del.Path);
                // No Exists guard: Exists answers false for an access or I/O error too, which
                // acknowledged a delete that never happened. Delete is already a no-op for a
                // missing file; only a missing DIRECTORY throws, and that is absence as well.
                try { File.Delete(del.Path); }
                catch (DirectoryNotFoundException) { }
                catch (FileNotFoundException) { }
                break;

            case ResetOp reset:
                // Not refused for low disk: a reset is bounded by the per-file cap and is a
                // control whose caller waits on it; it is the continuous appends that are skipped.
                WriteWhole(reset.Path, reset.Header, reset.Lines);
                MaybeEnforceTotalCap(Math.Max(0, SizeOf(reset.Path)));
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
                var bytes = append.Bytes;
                var room = _disk.HasRoom(out var transition);
                if (transition is not null) ServerLog.Log(transition);
                if (!room)
                {
                    Interlocked.Increment(ref _dropped);
                    return;
                }
                if (size + bytes.Length > _maxFileBytes)
                {
                    // Compact leaves room for the incoming record rather than assuming that
                    // halving the file does.
                    Compact(append.Path, bytes.Length);
                    size = SizeOf(append.Path);
                    if (size < 0) return;
                    if (size + bytes.Length > _maxFileBytes)
                    {
                        Interlocked.Increment(ref _dropped);
                        return;
                    }
                }
                using (var fs = new FileStream(append.Path, FileMode.Append, FileAccess.Write, FileShare.Read))
                    fs.Write(bytes);
                TrackSize(append.Path, size + bytes.Length);
                MaybeEnforceTotalCap(bytes.Length);
                break;
            }
        }
    }

    /// <summary>
    /// Entries the size cache may hold before it is dropped wholesale. The cache is only a way to
    /// skip a stat per append; every entry can be re-derived from disk. Without a bound it kept one
    /// entry per transcript ever written (every session id, every process id) for the daemon's
    /// lifetime, since only an explicit Delete removed one.
    /// </summary>
    internal const int MaxTrackedSizes = 4096;

    /// <summary>Size-cache entries currently held. Test seam; read from the writer's side only in tests.</summary>
    internal int TrackedSizeCount => _sizes.Count;

    private void TrackSize(string path, long size)
    {
        if (_sizes.Count >= _maxTrackedSizes && !_sizes.ContainsKey(path)) _sizes.Clear();
        _sizes[path] = size;
    }

    private long SizeOf(string path)
    {
        if (_sizes.TryGetValue(path, out var known)) return known;
        var info = new FileInfo(path);
        if (!info.Exists) return -1;
        TrackSize(path, info.Length);
        return info.Length;
    }

    /// <param name="lineChunks">
    /// The lines are base64 chunks of a line protocol (kind <c>pipes</c>), so whatever is dropped
    /// from the front takes the rest of its last protocol line with it — see <see cref="LineChunks"/>.
    /// </param>
    /// <param name="droppedBefore">The chunk the caller already dropped just ahead of <paramref name="lines"/>.</param>
    private void WriteWhole(string path, string header, IReadOnlyList<string> lines, long reserve = 0,
        bool lineChunks = false, string? droppedBefore = null)
    {
        var dir = Path.GetDirectoryName(path)!;
        EnsureDirectory(dir);
        var temp = path + ".tmp";
        long written;
        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var w = new StreamWriter(fs, new UTF8Encoding(false)) { NewLine = "\n" })
        {
            w.WriteLine(header);
            // Keep the newest lines that fit the cap; the oldest are the ones a reader misses least.
            // Budgeted on what is WRITTEN — the escaped line plus its newline — not on the raw line:
            // escaping grows a line, and the platform's NewLine is not one byte on Windows.
            var budget = _maxFileBytes - Encoding.UTF8.GetByteCount(header) - 1 - reserve;
            var start = 0;
            long total = 0;
            var escaped = new string[lines.Count];
            for (var i = lines.Count - 1; i >= 0; i--)
            {
                escaped[i] = Escape(lines[i]);
                var len = Encoding.UTF8.GetByteCount(escaped[i]) + 1;
                if (total + len > budget) { start = i + 1; break; }
                total += len;
            }
            if (lineChunks)
            {
                // A cut at a chunk boundary is a cut wherever a read happened to end. If the
                // chunk dropped last did not end a protocol line, drop through the next newline.
                var before = start > 0 ? lines[start - 1] : droppedBefore;
                var torn = before is not null && !LineChunks.EndsWithNewline(before);
                while (torn && start < lines.Count)
                {
                    var cut = LineChunks.TrimThroughNewline(lines[start], out var rest, out _);
                    if (cut == LineChunks.Cut.Partial) escaped[start] = rest;
                    else start++;
                    torn = cut == LineChunks.Cut.NoNewline;
                }
            }
            for (var i = start; i < lines.Count; i++) w.WriteLine(escaped[i]);
            w.Flush();
            written = fs.Length;
        }
        File.Move(temp, path, overwrite: true);
        RestrictMode(path);
        TrackSize(path, written);
    }

    /// <summary>Rewrites a file that hit the cap keeping its header and the newer half of its lines.</summary>
    private void Compact(string path, long reserve = 0)
    {
        var current = ReadFile(path);
        if (current is null) { _sizes.Remove(path); return; }
        var keepFrom = current.Lines.Count / 2;
        var kept = current.Lines.Skip(keepFrom).ToList();
        WriteWhole(path, SerializeHeader(current.Header), kept, reserve,
            lineChunks: current.Header.Kind == ManagedProcess.TranscriptKind,
            droppedBefore: keepFrom > 0 ? current.Lines[keepFrom - 1] : null);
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
