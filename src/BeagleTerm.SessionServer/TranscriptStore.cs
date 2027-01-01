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
    /// How long the archive was when this live file was written: what stands behind that is still in the live file, from a
    /// move that was cut off. Written by the store alone; 0 when nothing was archived, null by a build that did not say it.
    /// </summary>
    public long? ArchiveLength { get; init; }
    /// <summary>
    /// The provider's own id for the conversation, when it has one and it can be resumed by it
    /// — an ACP agent's <c>session/new</c> id. Null for surfaces whose id is already the key.
    /// </summary>
    public string? AgentSessionId { get; init; }
    /// <summary>
    /// The argv a resume record (kind <c>resume</c>, OSC 7577) starts again, element by element —
    /// never re-split from <see cref="Command"/>. Null for every other kind.
    /// </summary>
    public IReadOnlyList<string>? Argv { get; init; }
    /// <summary>A resume record's kind when it is not an argv (<see cref="ResumeKinds"/>). Null otherwise.</summary>
    public string? ResumeKind { get; init; }
    /// <summary>A resume record BeagleTerm built rather than the program reported. Null otherwise.</summary>
    public bool? Synthesized { get; init; }
    /// <summary>A resume record's model (written only by the removed Copilot SDK surface). Null otherwise.</summary>
    public string? Model { get; init; }
    /// <summary>A chat queue's: why it was paused, or <see cref="ChatQueueStore.Running"/>. Null from a server that did not write it.</summary>
    public string? QueueState { get; init; }
    /// <summary>A chat queue's that waits because the agent refused a message: for what, and what the user chose. Null for every other.</summary>
    public ChatRefusalWait? QueueRefusal { get; init; }
    /// <summary>A chat queue's: the ids the chat had before, whose files were still there when this one was written. Null when there were none.</summary>
    public IReadOnlyList<string>? FormerKeys { get; init; }
    public DateTime Created { get; init; } = DateTime.UtcNow;
}

/// <summary>A transcript read back from disk: its header, its lines, and when it last grew.</summary>
/// <param name="ArchivedLineCount">
/// How many of <paramref name="Lines"/> came from the transcript's archive (its older part, moved
/// aside when the live file reached the cap). Zero unless the read asked for the archive.
/// </param>
/// <param name="ArchiveTruncated">
/// The archive held more than one read returns (<see cref="TranscriptStore.MaxArchiveReadBytes"/>),
/// so its OLDEST lines were left out; they are still on disk. False unless the read asked for it.
/// </param>
internal sealed record RecoveredTranscript(
    TranscriptHeader Header,
    IReadOnlyList<string> Lines,
    DateTime LastWriteUtc,
    int ArchivedLineCount = 0,
    bool ArchiveTruncated = false)
{
    /// <summary>How many bytes of lines the archive holds in front of the live file's first (<see cref="TranscriptStore.ReadBackAsync"/>'s places).</summary>
    public long LivePlace { get; init; }

    /// <summary>Each of <see cref="Lines"/> of the live file with its place in the whole transcript.</summary>
    public IEnumerable<(long Place, string Line)> Placed()
    {
        var at = LivePlace;
        foreach (var line in Lines.Skip(ArchivedLineCount))
        {
            yield return (at, line);
            at += Encoding.UTF8.GetByteCount(TranscriptStore.Escape(line)) + 1;
        }
    }
}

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
/// agent delta) enqueue and return. A chat's reader waits for room before it reads on
/// (<see cref="RoomAsync"/>), so a slow disk holds the agent back rather than costing a line. What
/// is lost all the same (a disk that refuses, a line past the limit) is counted, and said in a
/// chat's record where it is missing.
/// </para>
/// <para>
/// A transcript is core data, so nothing here throws one away on a limit. The LIVE file is what
/// replay and attach read whole into memory, and that is what is bounded: when an append would
/// take it past <see cref="MaxFileBytes"/>, its older half is moved to an ARCHIVE beside it
/// (<c>&lt;hash&gt;.archive</c>, appended to and never truncated) and the live file is rewritten
/// holding the newer half. Archive plus live is every line ever written, in order. Nothing is
/// deleted by age. A transcript goes only when the user ends the thing it describes (a closed
/// chat, a killed process, a shut-down desktop), and that delete takes the archive with it; and
/// lines of one go only when the user clears the output they hold (<see cref="RemoveLinesAsync"/>). The
/// only line refused is one over <see cref="MaxLineBytes"/> — a framing bound, not a storage one.
/// </para>
/// <para>
/// Crash safety of the move: the older lines are appended to the archive and flushed to disk
/// BEFORE the live file is replaced (temp file, flushed, renamed over it). The live file's header
/// says how much of the archive goes with it (<see cref="TranscriptHeader.ArchiveLength"/>): a crash
/// between the two leaves the moved lines in both files, and what the archive has past that length is
/// cut off before it is read or appended to. A line a crash cut off at the end of the live file was
/// never said to be written, and goes before the next append. If archiving fails (disk full, I/O error) the
/// live file is left exactly as it was and the append proceeds past the cap: a transcript that
/// is larger than intended is the price, never a hole in it. The next attempt is made after
/// <see cref="ArchiveRetryDelay"/>.
/// </para>
/// </summary>
internal sealed class TranscriptStore : IAsyncDisposable
{
    internal const string DirectoryEnvVar = "BEAGLE_TRANSCRIPT_DIR";
    internal const string DisabledValue = "off";

    /// <summary>
    /// The daemon that owns this store is going down (<see cref="SessionServer.SaveState"/>, disposal).
    /// A resume record whose owner exits from here on is the terminal ending, not the program exiting,
    /// so it is kept (<see cref="ProgramResumeStore.ForgetAfterGrace"/>, <see cref="ProgramResumeTracker"/>).
    /// </summary>
    internal volatile bool DaemonStopping;

    /// <summary>
    /// Told of every resume record written (or removed: null), with its key: the daemon's evidence of which conversation
    /// each process runs (<see cref="ConversationFollow.Seen"/>). Must be quick: it is called on a terminal's read loop.
    /// </summary>
    internal Action<string, ResumeCommand?>? ResumeRecorded { get; set; }

    /// <summary>Per resume-record key, how many times it was written: a deferred forget of an older write is void.</summary>
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> ResumeGenerations = new(StringComparer.Ordinal);

    /// <summary>
    /// Live-file size at which archiving starts: past this, the older half moves to the archive.
    /// Bounds what a replay or attach loads, not what is kept.
    /// </summary>
    internal static readonly long MaxFileBytes = ParseEnvLong("BEAGLE_TRANSCRIPT_FILE_BYTES", 8L * 1024 * 1024);
    /// <summary>A single line larger than this is refused: a framing bound, not a storage one.</summary>
    internal const int MaxLineBytes = 4 * 1024 * 1024;

    /// <summary>
    /// The most archive text (UTF-16 chars, the unit it is held in) one archive-inclusive read
    /// returns: its NEWEST lines that fit. An archive is never trimmed, so a long-lived pipe's grows
    /// without end and a read of all of it was an unbounded allocation any client could ask for
    /// (security requirement 2). The rest stays on disk; the read says it was cut
    /// (<see cref="RecoveredTranscript.ArchiveTruncated"/>). Well under the frame cap.
    /// </summary>
    internal const long MaxArchiveReadBytes = 32L * 1024 * 1024;
    /// <summary>The archive beside a live transcript: <c>&lt;hash&gt;.archive</c> (deliberately not <c>*.jsonl</c>).</summary>
    internal const string ArchiveExtension = ".archive";
    /// <summary>How long after a failed archive move before the next one is attempted for that file.</summary>
    internal static readonly TimeSpan ArchiveRetryDelay = TimeSpan.FromSeconds(30);
    /// <summary>A leftover rewrite temp file older than this is a dead writer's, and is swept at start.</summary>
    internal static readonly TimeSpan LeftoverTempAge = TimeSpan.FromMinutes(10);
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
    private readonly long _maxArchiveReadBytes;
    private readonly int _maxTrackedSizes;
    private readonly Channel<Op> _queue;
    private readonly Task _writer;
    private readonly Dictionary<string, long> _sizes = new(StringComparer.Ordinal);
    /// <summary>Live path → when an archive move may next be tried, after one failed. Writer task only.</summary>
    private readonly Dictionary<string, DateTime> _archiveRetryAt = new(StringComparer.Ordinal);
    private readonly long _maxQueuedAppendBytes;
    private readonly long _maxQueuedControlBytes;
    private long _queuedAppendBytes;
    private long _queuedControlBytes;
    private readonly int _queueCapacity;
    /// <summary>Completed, and replaced, when there is room again. <see cref="_waitForRoom"/>: how many wait for it.</summary>
    private TaskCompletionSource _room = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _waitForRoom;
    private long _dropped;
    private long _sayDroppedAt = long.MinValue;
    private int _disposed;

    /// <summary>
    /// Live path → output its file does not have and does not say yet (a disk that refused, or <see cref="_refused"/>). A marked append
    /// writes that first: a mark never vouches for output that is not there.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _missing = new(StringComparer.Ordinal);

    /// <summary>
    /// Live path → output the queue did not take. It is missing behind what is queued already, so the next append that is
    /// taken carries it (<see cref="AppendOp.MissingBefore"/>), and the writer learns of it in its place.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _refused = new(StringComparer.Ordinal);

    /// <summary>
    /// The first control (reset, delete, header update) that failed since the last flush. Writer
    /// task only. A flush reports it: "everything before this is on disk" is false once a control
    /// failed, and a caller that drops its retryable state on a green flush would otherwise lose
    /// track of a transcript that is still there.
    /// </summary>
    private Exception? _controlFailure;

    /// <summary>
    /// Live path → the beginning (<see cref="Begin"/>, <see cref="Continue"/>) the disk refused and nobody waits for. It is written
    /// ahead of the next line, so that a transcript is not missing for good because the disk was full for a moment. Writer task only.
    /// </summary>
    private readonly Dictionary<string, ResetOp> _notBegun = new(StringComparer.Ordinal);

    /// <summary>
    /// Live path → when a beginning with lines in it is tried again for an append's sake: written whole for each, it would keep every
    /// other transcript waiting. Until then the append is refused, and counted as missing. Writer task only.
    /// </summary>
    private readonly Dictionary<string, DateTime> _beginAgainAt = new(StringComparer.Ordinal);

    /// <summary>Queued payload bytes the op holds; released when the writer has finished with it.</summary>
    private abstract record Op
    {
        public long Weight { get; init; }

        /// <summary>Completed when the writer has applied a control op, faulted if it failed.</summary>
        public TaskCompletionSource? Ack { get; init; }
        /// <summary>The caller keeps trying until it lands, so a failure is its own and not the next flush's.</summary>
        public bool CallerTriesAgain { get; init; }
    }

    /// <summary><paramref name="Bytes"/> is the final serialized record: escaped, newline-terminated, UTF-8.</summary>
    /// <summary>
    /// <paramref name="Raw"/>: how much it stands for, in the unit <paramref name="Gap"/> counts. Gap: the line that says so much is
    /// missing in front of it. <paramref name="Chat"/>: its writer waits for room, so what it had read already is taken past the budget.
    /// </summary>
    private sealed record AppendOp(string Path, byte[] Bytes, int Raw = 0, Func<long, string>? Gap = null, bool Chat = false) : Op
    {
        /// <summary>Output that belongs in front of this and was never queued.</summary>
        public long MissingBefore { get; set; }
    }
    private sealed record ResetOp(string Path, string Header, IReadOnlyList<string> Lines, int ArchiveHead = 0,
        bool Continue = false) : Op;
    private sealed record DeleteOp(string Path) : Op;
    /// <summary>Removes the lines <paramref name="Keep"/> refuses, from the live file and its archive.</summary>
    private sealed record RemoveLinesOp(string Path, Func<string, bool> Keep) : Op;
    /// <summary>Puts what another chat's files hold in front of this one's (<see cref="CarryAsync"/>).</summary>
    private sealed record CarryOp(string Path, string From, TaskCompletionSource<long?> Done) : Op;
    private sealed record UpdateHeaderOp(string Path, Func<TranscriptHeader, TranscriptHeader> Mutate) : Op;
    /// <param name="Tells">It takes the failure of the writes before it along; else that stays for the next one that does.</param>
    private sealed record FlushOp(TaskCompletionSource Done, bool Tells = true) : Op;
    private sealed record ReadOp(string Path, TaskCompletionSource<RecoveredTranscript?> Done, bool IncludeArchive = false) : Op;
    private sealed record ReadBackOp(string Path, long? Before, Func<long, string, bool> Take, TaskCompletionSource<bool> Done) : Op;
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
        long? maxQueuedAppendBytes = null, long? maxQueuedControlBytes = null, long? maxArchiveReadBytes = null)
    {
        _root = root;
        _maxArchiveReadBytes = Math.Max(1, maxArchiveReadBytes ?? MaxArchiveReadBytes);
        _maxFileBytes = maxFileBytes ?? MaxFileBytes;
        _maxQueuedAppendBytes = maxQueuedAppendBytes ?? MaxQueuedAppendBytes;
        _maxQueuedControlBytes = maxQueuedControlBytes ?? MaxQueuedControlBytes;
        _openRead = openRead ?? SharedFile.OpenRead;
        _maxTrackedSizes = Math.Max(1, maxTrackedSizes);
        _queueCapacity = queueCapacity;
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
        // BEAGLE_TRANSCRIPT_DIR (exact, "off"), the 'transcripts' path setting, else the data dir.
        var root = BeagleTermPaths.TranscriptDirectoryFor(BeagleTermPaths.InstanceName, PathSettings.Current);
        if (root is null) return null;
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

    /// <summary>
    /// Rewrites a transcript wholesale: header plus <paramref name="lines"/>. The first
    /// <paramref name="archiveHead"/> lines are history the caller is not keeping live: they are
    /// MOVED to the archive (never dropped), and kept in the live file only if the archive cannot
    /// be written. Nothing deletes a transcript by size — a rewrite that keeps only a recent window
    /// must hand the rest to the archive.
    /// </summary>
    /// <remarks>
    /// The archive is left as it is: it is the same key's older history, and a later overflow
    /// appends after it. A reset never removes or rewrites archived lines.
    /// </remarks>
    public void Reset(string kind, string key, TranscriptHeader header, IReadOnlyList<string> lines,
        int archiveHead = 0)
        => Enqueue(BuildReset(kind, key, header, lines) with { ArchiveHead = archiveHead });

    /// <summary>
    /// Carries a transcript on under a new header: the lines already on disk are kept (their
    /// <c>Created</c> too) and <paramref name="lines"/> are appended after them; with nothing on
    /// disk it is <see cref="Reset"/>. For a session that continues a recorded one under the same
    /// key — a recovered or exited agent chat restarted or resumed — whose transcript is core
    /// data: append, never reset.
    /// </summary>
    public void Continue(string kind, string key, TranscriptHeader header, IReadOnlyList<string> lines)
        => Enqueue(BuildReset(kind, key, header, lines) with { Continue = true });

    /// <summary>
    /// <see cref="Reset"/> whose task completes when the rewrite is on disk and faults with the
    /// I/O failure if it is not. A refused enqueue throws HERE, synchronously, exactly as Reset
    /// does — so a caller can take the reset's place in the queue under its own lock, and only
    /// then commit the state the rewrite describes. Not an async method for that reason.
    /// </summary>
    /// <param name="callerTriesAgain">
    /// The caller writes again until it lands: a failure is told to it alone. Else the next <see cref="FlushAsync"/> reports it too,
    /// which may be somebody waiting for another transcript.
    /// </param>
    public Task ResetAsync(string kind, string key, TranscriptHeader header, IReadOnlyList<string> lines,
        CancellationToken ct = default, bool callerTriesAgain = false)
    {
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(BuildReset(kind, key, header, lines) with { Ack = ack, CallerTriesAgain = callerTriesAgain });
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
    public void Append(string kind, string key, string line) => Append(kind, key, line, ack: null);

    /// <summary>
    /// <see cref="Append(string, string, string)"/>, completing when the line is in the file and faulting if it is not: for
    /// a line whose other copy is deleted afterwards. Takes its place in the queue before it returns.
    /// </summary>
    internal Task AppendAsync(string kind, string key, string line)
    {
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Append(kind, key, line, ack);
        return ack.Task;
    }

    /// <summary>Whether part of this transcript was moved to its archive.</summary>
    internal bool HasArchive(string kind, string key) => File.Exists(ArchivePathOf(PathFor(kind, key)));

    /// <summary>
    /// A chat's line. <paramref name="gap"/> makes the line that is written in front of the next one when this one is lost: so many
    /// were (<see cref="PtyHost.PipeStreamMark.Gap"/> is the same for output, in bytes).
    /// </summary>
    internal Task AppendAsync(string kind, string key, string line, Func<long, string> gap)
    {
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Append(kind, key, line, ack, gap);
        return ack.Task;
    }

    /// <summary>Whether a chat's reader may read on: less than half of what may wait to be written does.</summary>
    private bool HasRoom => Interlocked.Read(ref _queuedAppendBytes) <= _maxQueuedAppendBytes / 2
        && _queue.Reader.Count <= _queueCapacity / 2 || Volatile.Read(ref _disposed) == 1;

    /// <summary>
    /// Completes when there is room for what a chat's agent says next. Its reader waits here before each read, so that a slow
    /// disk slows the agent and costs no line. What was read already is always taken.
    /// </summary>
    internal async ValueTask RoomAsync(CancellationToken ct)
    {
        while (!HasRoom)
        {
            Interlocked.Increment(ref _waitForRoom);
            try
            {
                var room = Volatile.Read(ref _room);
                if (HasRoom) return;
                await room.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            finally { Interlocked.Decrement(ref _waitForRoom); }
        }
    }

    private void SayRoom()
    {
        if (Volatile.Read(ref _waitForRoom) == 0 || !HasRoom) return;
        Interlocked.Exchange(ref _room, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    private void Append(string kind, string key, string line, TaskCompletionSource? ack, Func<long, string>? gap = null)
    {
        // Every UTF-16 unit encodes to at least one UTF-8 byte, so a line longer than the limit in
        // chars is over it in bytes without being encoded. Anything shorter is measured in its final
        // serialized form (escaped, newline-terminated): a char count under the limit says nothing
        // about bytes, since one char is up to three.
        if (line.Length > MaxLineBytes)
        {
            Dropped(PathFor(kind, key), "it is over the size limit of a line");
            if (gap is not null) Add(_refused, PathFor(kind, key), 1);
            ack?.TrySetException(new IOException("The line is over the size limit"));
            return;
        }
        var bytes = Encoding.UTF8.GetBytes(Escape(line) + "\n");
        // A line over the live-file cap but under the framing bound is written: it is archived
        // with the rest on the next overflow, never refused for being large.
        if (bytes.Length > MaxLineBytes)
        {
            Dropped(PathFor(kind, key), "it is over the size limit of a line");
            if (gap is not null) Add(_refused, PathFor(kind, key), 1);
            ack?.TrySetException(new IOException("The line is over the size limit"));
            return;
        }
        Enqueue(new AppendOp(PathFor(kind, key), bytes, gap is null ? 0 : 1, gap, Chat: gap is not null) { Weight = bytes.Length, Ack = ack });
    }

    /// <summary>
    /// Appends <paramref name="raw"/> as one base64 line — byte for byte what
    /// <c>Append(kind, key, Convert.ToBase64String(raw))</c> writes (base64 has no newline to
    /// escape and is ASCII, so its UTF-8 is its chars), encoded straight into the queued record
    /// with no string in between. A pipes process's per-chunk transcript line.
    /// </summary>
    /// <param name="mark">A <see cref="PtyHost.PipeStreamMark"/> to stand right behind it: written with it or not at all.</param>
    /// <param name="chat">A chat's output: its reader waits for room, and what it lost is said in front of what follows, marked or not.</param>
    public void AppendBase64(string kind, string key, ReadOnlySpan<byte> raw, string? mark = null, bool chat = false,
        TaskCompletionSource? ack = null)
    {
        var encoded = (long)System.Buffers.Text.Base64.GetMaxEncodedToUtf8Length(raw.Length) + 1;
        if (encoded > MaxLineBytes)
        {
            Dropped(PathFor(kind, key), "it is over the size limit of a line");
            Add(_refused, PathFor(kind, key), raw.Length);
            ack?.TrySetException(new IOException("The line is over the size limit"));
            return;
        }
        var bytes = new byte[encoded + (mark is null ? 0 : mark.Length + 1)];
        System.Buffers.Text.Base64.EncodeToUtf8(raw, bytes, out _, out var written);
        bytes[written++] = (byte)'\n';
        if (mark is not null)
        {
            written += Encoding.ASCII.GetBytes(mark, bytes.AsSpan(written));
            bytes[written] = (byte)'\n';
        }
        Enqueue(new AppendOp(PathFor(kind, key), bytes, raw.Length, mark is not null || chat ? OutputGap : null, chat) { Weight = bytes.Length, Ack = ack });
    }

    private static string OutputGap(long bytes) => Convert.ToBase64String(PtyHost.PipeStreamMark.Gap(bytes));

    private static void Add(System.Collections.Concurrent.ConcurrentDictionary<string, long> to, string path, long bytes)
    {
        if (bytes > 0) to.AddOrUpdate(path, bytes, (_, was) => was + bytes);
    }

    /// <summary>
    /// Appends a <see cref="PtyHost.PipeStreamMark"/> alone. The task completes when it is in the file, after every line
    /// appended before it, and faults if it is not. Takes its place in the queue before it returns.
    /// </summary>
    internal Task AppendMarkAsync(string kind, string key, string mark)
    {
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bytes = Encoding.ASCII.GetBytes(mark + "\n");
        Enqueue(new AppendOp(PathFor(kind, key), bytes, Gap: OutputGap) { Weight = bytes.Length, Ack = ack });
        return ack.Task;
    }

    /// <summary>Deletes a transcript: its live file and its archive.</summary>
    public void Delete(string kind, string key) => Enqueue(new DeleteOp(PathFor(kind, key)));

    /// <summary>
    /// Deletes a transcript (live file and archive) and completes when both are gone; faults with the I/O failure if
    /// it could not be removed. Use this when the caller keeps state it can only drop once the
    /// delete has actually happened.
    /// </summary>
    /// <param name="callerTriesAgain">As in <see cref="ResetAsync"/>.</param>
    public Task DeleteAsync(string kind, string key, CancellationToken ct = default, bool callerTriesAgain = false)
        => EnqueueAcknowledged(new DeleteOp(PathFor(kind, key)) { CallerTriesAgain = callerTriesAgain }, ct);

    /// <summary>
    /// Deletes the lines <paramref name="keep"/> answers false for, from the live file and its archive: the user cleared
    /// the output they hold. Completes when both are rewritten on disk, and faults with the I/O failure if one could not
    /// be (asking again removes what is left). In queue order, so lines appended before this call are covered and later
    /// ones are not. A refused enqueue throws here, synchronously, as <see cref="ResetAsync"/>'s does.
    /// <paramref name="keep"/> runs on the writer task.
    /// </summary>
    public Task RemoveLinesAsync(string kind, string key, Func<string, bool> keep)
    {
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new RemoveLinesOp(PathFor(kind, key), keep) { Ack = ack });
        return ack.Task;
    }

    /// <summary>
    /// <paramref name="key"/>'s transcript, just begun, goes on from the one of <paramref name="from"/>: a copy of all its lines, archive
    /// included, becomes the older part of this one. The other stays as it is. The place this one's own lines begin at
    /// (<see cref="ReadBackAsync"/>), or null when there is nothing to carry. Faults when it could not be written; nothing was changed then.
    /// </summary>
    public Task<long?> CarryAsync(string kind, string from, string key)
    {
        var done = new TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new CarryOp(PathFor(kind, key), PathFor(kind, from), done));
        return done.Task;
    }

    /// <summary>
    /// Rewrites a transcript's header, keeping its lines. For facts learned after Begin — an
    /// agent's own session id arrives only once the agent has answered.
    /// </summary>
    public void UpdateHeader(string kind, string key, Func<TranscriptHeader, TranscriptHeader> mutate)
        => Enqueue(new UpdateHeaderOp(PathFor(kind, key), mutate));

    /// <summary>
    /// Waits for prior queued writes. Throws if the bounded queue cannot accept the barrier, and
    /// with the failure of any reset, delete or header update since the previous flush — a flush
    /// that succeeds means those reached the disk. Not of one whose caller tries again itself.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new FlushOp(tcs));
        await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Waits until the writer has come to every write queued so far. How they went is not said here: that stays for <see cref="FlushAsync"/>.</summary>
    public async Task WrittenAsync(CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new FlushOp(tcs, Tells: false));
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
    /// Reads the LIVE file only — what replay and attach hold in memory, bounded by the cap.
    /// </summary>
    public Task<RecoveredTranscript?> LoadAsync(string kind, string key, CancellationToken ct = default)
        => LoadAsync(kind, key, includeArchive: false, ct);

    /// <summary>The same by path, for a file whose key is not known because it could not be read (<see cref="FilesOf"/>).</summary>
    internal async Task<RecoveredTranscript?> LoadFileAsync(string path)
    {
        var tcs = new TaskCompletionSource<RecoveredTranscript?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new ReadOp(path, tcs));
        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>The live files of a kind. Throws when the folder is there and cannot be listed.</summary>
    internal string[] FilesOf(string kind)
    {
        try { return Directory.GetFiles(Path.Combine(_root, SafeKind(kind)), "*.jsonl"); }
        catch (DirectoryNotFoundException) { return []; }
    }

    /// <summary>
    /// <see cref="LoadAsync(string,string,CancellationToken)"/>, with <paramref name="includeArchive"/>
    /// putting the archive's lines (oldest first) ahead of the live file's: the whole transcript.
    /// Unbounded by the live cap, so only for a reader that asked for everything.
    /// </summary>
    public async Task<RecoveredTranscript?> LoadAsync(string kind, string key, bool includeArchive,
        CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<RecoveredTranscript?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new ReadOp(PathFor(kind, key), tcs, includeArchive));
        return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Hands the transcript's lines to <paramref name="take"/>, the newest first, archive included, until it answers false or there
    /// are no more. In queue order, as every read. Each line comes with its place: how many bytes of lines stand before it, which
    /// stays the same when it moves to the archive. <paramref name="before"/>: only lines in front of that place. False: no
    /// transcript of ours. Only what is taken is read. <paramref name="take"/> runs on the writer task and must be quick.
    /// </summary>
    internal async Task<bool> ReadBackAsync(string kind, string key, long? before, Func<long, string, bool> take, CancellationToken ct)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new ReadBackOp(PathFor(kind, key), before, take, done));
        return await done.Task.WaitAsync(ct).ConfigureAwait(false);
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

    /// <summary>
    /// Deletes rewrite temp files (<c>*.jsonl.tmp</c>) a dead writer left behind, older than
    /// <see cref="LeftoverTempAge"/>. Returns the count. Transcripts themselves are never swept:
    /// they are core data and go only by the user's own act. A temp file is incidental — the
    /// rename it was written for either happened (the live file holds it) or did not (the live
    /// file still holds what it replaced).
    /// </summary>
    public int SweepLeftovers(DateTime? nowUtc = null)
    {
        if (!Directory.Exists(_root)) return 0;
        var cutoff = (nowUtc ?? DateTime.UtcNow) - LeftoverTempAge;
        var swept = 0;
        foreach (var file in Directory.EnumerateFiles(_root, "*.jsonl.tmp", SearchOption.AllDirectories))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) >= cutoff) continue;
                File.Delete(file);
                swept++;
            }
            catch (Exception ex)
            {
                ServerLog.Log($"Transcript temp sweep skipped {Path.GetFileName(file)}: {ex.GetType().Name}");
            }
        }
        return swept;
    }

    // ---- internals ----

    private void Enqueue(Op op)
    {
        if (op is AppendOp next && _refused.TryRemove(next.Path, out var before)) next.MissingBefore = before;
        var isAppend = op is AppendOp;
        var queueFull = false;
        if (Volatile.Read(ref _disposed) == 0)
        {
            // Appends and controls draw on separate byte budgets: a flood of appends exhausts only
            // its own, so a flush/reset/header/delete is never refused for want of bytes it was
            // promised. The reservation is taken before the write and returned on any refusal.
            ref var queued = ref (isAppend ? ref _queuedAppendBytes : ref _queuedControlBytes);
            // What a chat's reader had read when the room ended goes past the budget, by as much again at most.
            var chat = op is AppendOp { Chat: true };
            var limit = isAppend ? chat ? 2 * _maxQueuedAppendBytes : _maxQueuedAppendBytes : _maxQueuedControlBytes;
            if (Interlocked.Add(ref queued, op.Weight) <= limit)
            {
                // The last quarter of the queue is for those who wait for room, and for controls.
                var full = isAppend && !chat && _queue.Reader.Count >= _queueCapacity - _queueCapacity / 4;
                if (!full && _queue.Writer.TryWrite(op))
                {
                    if (op is DeleteOp deleted) _refused.TryRemove(deleted.Path, out _);
                    return;
                }
                queueFull = true;
            }
            Interlocked.Add(ref queued, -op.Weight);
            if (!queueFull && !isAppend && Volatile.Read(ref _disposed) == 0)
                throw new InvalidOperationException("Transcript queue byte budget exceeded; control operation was not accepted");
        }
        if (isAppend)
        {
            if (op is AppendOp refused)
            {
                Dropped(refused.Path, Volatile.Read(ref _disposed) == 1 ? "the store is closed" : "too much waits to be written");
                Add(_refused, refused.Path, refused.MissingBefore + refused.Raw);
            }
            op.Ack?.TrySetException(new IOException("The transcript queue did not take the line"));
            return;
        }
        // Controls never disappear silently and never wait behind an unbounded list of producers.
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        throw new InvalidOperationException("Transcript queue is full; control operation was not accepted");
    }

    /// <summary>
    /// A line that is not kept is counted, and said in the log: a replay has a hole there. Once a minute for the whole store,
    /// as a flood refuses very many.
    /// </summary>
    private void Dropped(string path, string why)
    {
        var dropped = Interlocked.Increment(ref _dropped);
        var now = Environment.TickCount64;
        var next = Volatile.Read(ref _sayDroppedAt);
        if (now < next || Interlocked.CompareExchange(ref _sayDroppedAt, now + 60_000, next) != next) return;
        ServerLog.Log($"transcript {Path.GetFileName(Path.GetDirectoryName(path))}/{Path.GetFileNameWithoutExtension(path)}: a line was not kept, {why}; {dropped} so far in all transcripts");
    }

    private void Release(Op op)
    {
        if (op.Weight == 0) return;
        if (op is AppendOp) Interlocked.Add(ref _queuedAppendBytes, -op.Weight);
        else Interlocked.Add(ref _queuedControlBytes, -op.Weight);
        SayRoom();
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

    /// <summary>
    /// Whether a transcript is on disk for <paramref name="key"/> (live file or archive). A cheap stat,
    /// read beside the writer: an operation still queued is not reflected, so this answers "kept",
    /// never "proven gone" — a caller treats false as "nothing to reopen", not as evidence of a delete.
    /// </summary>
    public bool Exists(string kind, string key)
    {
        try
        {
            var path = PathFor(kind, key);
            return File.Exists(path) || File.Exists(ArchivePathOf(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The archive beside a live transcript path: <c>&lt;hash&gt;.archive</c>.</summary>
    internal static string ArchivePathOf(string livePath) => Path.ChangeExtension(livePath, ArchiveExtension);

    private RecoveredTranscript? ReadFile(string path, bool includeArchive = false)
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

            var truncated = false;
            var archiveLength = ArchiveLengthOf(path, header);
            var lines = includeArchive ? ReadArchive(ArchivePathOf(path), archiveLength, out truncated) : new List<string>();
            var archived = lines.Count;
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (line.Length == 0) continue;
                lines.Add(Unescape(line));
            }
            return new RecoveredTranscript(header, lines, File.GetLastWriteTimeUtc(path), archived, truncated)
                { LivePlace = archiveLength == 0 ? 0 : archiveLength - ArchiveBody(ArchivePathOf(path)) };
        }
        catch (Exception ex)
        {
            ServerLog.Log($"Transcript read failed for {Path.GetFileName(path)}: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// An archive's lines, oldest first; empty when there is none. Its first line is the header it
    /// was created under and is skipped. A torn last line (a crash mid-append) is skipped too: it
    /// is a fragment of a line the live file still held whole when the move was interrupted.
    /// Streamed, never read whole: only the newest lines within <see cref="_maxArchiveReadBytes"/>
    /// are held, and <paramref name="truncated"/> says older ones were left on disk.
    /// </summary>
    /// <param name="length">How much of the file is the archive's (<see cref="ArchiveLengthOf"/>).</param>
    private List<string> ReadArchive(string archivePath, long length, out bool truncated)
    {
        truncated = false;
        Stream stream;
        try { stream = _openRead(archivePath); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        var kept = new Queue<string>();
        long keptChars = 0;
        using (stream)
        {
            var bytes = new byte[16 * 1024];
            var decoder = Encoding.UTF8.GetDecoder();
            var buffer = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
            var line = new StringBuilder();
            var tooLong = false;   // a line past the budget alone can never be kept: skip it whole
            var headerSkipped = false;
            int n;
            while ((n = stream.Read(bytes, 0, (int)Math.Min(bytes.Length, length))) > 0)
            {
                length -= n;
                var chars = decoder.GetChars(bytes, 0, n, buffer, 0);
                for (var i = 0; i < chars; i++)
                {
                    var c = buffer[i];
                    if (c != '\n')
                    {
                        if (tooLong) continue;
                        if (line.Length >= _maxArchiveReadBytes) { tooLong = true; line.Clear(); continue; }
                        line.Append(c);
                        continue;
                    }
                    if (!headerSkipped) headerSkipped = true;
                    else if (tooLong) truncated = true;
                    else if (line.Length > 0)
                    {
                        kept.Enqueue(line.ToString());
                        keptChars += line.Length;
                        while (keptChars > _maxArchiveReadBytes)
                        {
                            keptChars -= kept.Dequeue().Length;
                            truncated = true;
                        }
                    }
                    line.Clear();
                    tooLong = false;
                }
            }
            // Whatever is left in `line` had no newline: a torn tail, not a line.
        }
        var lines = new List<string>(kept.Count);
        foreach (var l in kept) lines.Add(Unescape(l));
        return lines;
    }

    /// <summary>
    /// How much of the archive file is archive, 0 when there is none: what a move that is not done, or that a crash interrupted, put
    /// behind that is in the live file still. A read only leaves it out. The file may be another server's, which is moving lines now.
    /// </summary>
    private static long ArchiveLengthOf(string path, TranscriptHeader? header)
    {
        var archive = new FileInfo(ArchivePathOf(path));
        return !archive.Exists ? 0 : Math.Min(header?.ArchiveLength ?? long.MaxValue, archive.Length);
    }

    /// <summary>Cuts off what <see cref="ArchiveLengthOf"/> leaves out, before more is written behind it. Returns how long the archive is now.</summary>
    private static long SettleArchive(string path, TranscriptHeader? header)
    {
        var archive = new FileInfo(ArchivePathOf(path));
        var length = ArchiveLengthOf(path, header);
        if (!archive.Exists || length == archive.Length) return length;
        using var fs = SharedFile.Retry(() => new FileStream(archive.FullName, FileMode.Open, FileAccess.Write, FileShare.Read | FileShare.Delete));
        fs.SetLength(length);
        fs.Flush(flushToDisk: true);
        ServerLog.Log($"Transcript archive {archive.Name}: a move that was cut off is taken back; the live file has its lines");
        return length;
    }

    private static TranscriptHeader? ParseHeader(string? line)
    {
        if (line is null) return null;
        try { return JsonSerializer.Deserialize<TranscriptHeader>(line, HeaderJson) is { BeagleTranscript: 1 } header ? header : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>The first line of an open file and where the next one begins; null for a file without one.</summary>
    private static (string Line, long End)? FirstLine(Stream file)
    {
        file.Seek(0, SeekOrigin.Begin);
        var line = new MemoryStream();
        var buffer = new byte[4096];
        while (line.Length <= MaxLineBytes && file.Read(buffer) is > 0 and var n)
        {
            var at = Array.IndexOf(buffer, (byte)'\n', 0, n);
            line.Write(buffer, 0, at < 0 ? n : at);
            if (at >= 0) return (Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length), line.Length + 1);
        }
        return null;
    }

    /// <summary>Where the lines of an archive begin.</summary>
    private long ArchiveBody(string archivePath)
    {
        using var archive = _openRead(archivePath);
        return FirstLine(archive)?.End ?? archive.Length;
    }

    private bool ReadBack(ReadBackOp read)
    {
        Stream live;
        try { live = _openRead(read.Path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        using (live)
        {
            if (FirstLine(live) is not { } first || ParseHeader(first.Line) is not { } header) return false;
            long archived = 0;
            var archiveLength = ArchiveLengthOf(read.Path, header);
            using var archive = archiveLength > 0 ? _openRead(ArchivePathOf(read.Path)) : null;
            var archiveBody = archive is null ? 0 : FirstLine(archive)?.End ?? archiveLength;
            if (archive is not null) archived = archiveLength - archiveBody;
            var end = Math.Min(read.Before ?? long.MaxValue, archived + live.Length - first.End);
            if (end > archived && !LinesBack(live, first.End, first.End + end - archived, at => at - first.End + archived, read.Take)) return true;
            if (archive is not null) LinesBack(archive, archiveBody, archiveBody + Math.Min(end, archived), at => at - archiveBody, read.Take);
            return true;
        }
    }

    private long? Carry(CarryOp carry)
    {
        if (ReadFile(carry.Path) is not { } own) throw new InvalidOperationException("No transcript to carry into");
        var archivePath = ArchivePathOf(carry.Path);
        if (File.Exists(archivePath)) throw new InvalidOperationException("The transcript has an older part already");
        if (LiveHeader(carry.From) is not { } header) return null;
        var older = ArchiveLengthOf(carry.From, header);
        var parts = older > 0 ? new[] { (Path: ArchivePathOf(carry.From), Length: older), (carry.From, long.MaxValue) } : [(carry.From, long.MaxValue)];
        // Whole or not there: a crash leaves the temporary file, which is swept, and the other transcript.
        var temp = archivePath + ".jsonl.tmp"; // not the live file's, which is written in between
        long length;
        using (var to = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            to.Write(Encoding.UTF8.GetBytes(WithArchiveLength(SerializeHeader(own.Header), null) + "\n"));
            var body = to.Length;
            foreach (var (path, partLength) in parts)
            {
                using var from = _openRead(path);
                if (FirstLine(from) is not { } first) continue;
                from.Seek(first.End, SeekOrigin.Begin);
                var before = to.Length;
                from.CopyTo(to);
                if (partLength < from.Length) to.SetLength(before + partLength - first.End);
                to.SetLength(Math.Max(before, LastCompleteLineEnd(to))); // less a torn end
                to.Seek(0, SeekOrigin.End);
            }
            // The program was cut off in a line: the next one's first line is not the rest of it.
            string? last = null;
            LinesBack(to, body, to.Length, at => at, (_, line) => PtyHost.PipeStreamMark.Is(line) || (last = line) is null);
            to.Seek(0, SeekOrigin.End);
            if (last is not null && !last.StartsWith('{') && !LineChunks.EndsWithNewline(last)) to.Write("Cg==\n"u8);
            to.Flush(flushToDisk: true);
            length = to.Length - body;
        }
        RestrictMode(temp);
        // The header says that there is no archive. Until it says how long this one is, all of it counts.
        RemoveLines(carry.Path, _ => true, deleteWhenEmpty: false, header => WithArchiveLength(header, null));
        SharedFile.Replace(temp, archivePath);
        WriteWhole(carry.Path, SerializeHeader(own.Header), own.Lines);
        return length;
    }

    /// <summary>The lines in <c>[from, to)</c> of a file, the last one first. A torn end is no line. False once <paramref name="take"/> refused one.</summary>
    private static bool LinesBack(Stream file, long from, long to, Func<long, long> placeOf, Func<long, string, bool> take)
    {
        const int block = 64 * 1024;
        byte[] held = [];   // from `at` to the end of the line that ends last
        var at = to;
        var whole = false;  // the end of `held` is the end of a line
        while (at > from)
        {
            var count = (int)Math.Min(Math.Max(block, held.Length), at - from);
            var data = new byte[count + held.Length];
            file.Seek(at - count, SeekOrigin.Begin);
            file.ReadExactly(data, 0, count);
            held.CopyTo(data, count);
            at -= count;
            var end = data.Length;
            if (!whole)
            {
                end = Array.LastIndexOf(data, (byte)'\n') + 1;
                if (end == 0) { held = data; continue; }
                whole = true;
            }
            while (end > 0)
            {
                // The newline before the one this line ends with.
                var start = end < 2 ? 0 : Array.LastIndexOf(data, (byte)'\n', end - 2) + 1;
                if (start == 0 && at > from) break; // it begins in front of what was read
                if (end - start > 1 && !take(placeOf(at + start), Unescape(Encoding.UTF8.GetString(data, start, end - start - 1)))) return false;
                end = start;
            }
            held = data[..end];
        }
        return true;
    }

    // Lines are opaque to the store but the file is line-framed, so an embedded newline in a
    // caller's line must not become two lines. JSON payloads never contain a raw newline; a
    // base64 chunk never does either; this is belt and braces for anything else.
    // One that begins with the escape's own mark is escaped too: read back as it stands, it would lose that character.
    internal static string Escape(string line) => line.Contains('\n') || line.Contains('\r') || line.StartsWith('\u0001')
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
                        case ReadBackOp back: back.Done.TrySetException(ex); break;
                        case CarryOp carry: carry.Done.TrySetException(ex); break;
                        case ReadAllOp readAll: readAll.Done.TrySetException(ex); break;
                        case FlushOp flush: flush.Done.TrySetException(ex); break;
                        case ResetOp or DeleteOp or UpdateHeaderOp or RemoveLinesOp when !op.CallerTriesAgain:
                            if (op is ResetOp { Ack: null } begin) KeepForLater(begin);
                            _controlFailure ??= ex;
                            break;
                        case AppendOp append: Add(_missing, append.Path, append.Raw); break;
                    }
                    op.Ack?.TrySetException(ex);
                    ServerLog.Log($"Transcript operation failed: {ex.GetType().Name}: {ex.Message}");
                }
                finally { Release(op); }
            }
        }
    }

    /// <summary>Test seam: called on the writer task before an append to a path is written; throwing is a disk that refuses it.</summary>
    internal Action<string>? AppendingForTests { get; set; }

    /// <summary>Test seam: the lines are in the archive, and still in the live file. Throwing leaves them there, as a crash does.</summary>
    internal Action? MovedToArchiveForTests { get; set; }

    /// <summary>Test seam: called on the writer task before a transcript is written whole; throwing is a disk that refuses it.</summary>
    internal Action<string>? WritingWholeForTests { get; set; }

    /// <summary>Writes the beginning the disk refused before (<see cref="_notBegun"/>). Throws while it still does.</summary>
    /// <param name="forAppend">Not before it is time again (<see cref="_beginAgainAt"/>).</param>
    private void BeginAgain(string path, bool forAppend = false)
    {
        if (!_notBegun.TryGetValue(path, out var begin)) return;
        if (forAppend && _beginAgainAt.TryGetValue(path, out var at) && DateTime.UtcNow < at)
            throw new IOException("The transcript could not be begun yet");
        try { ApplyReset(begin); }
        catch
        {
            if (begin.Lines.Count > 0) _beginAgainAt[path] = DateTime.UtcNow + ArchiveRetryDelay;
            throw;
        }
        ForgetWaitingBegin(path);
    }

    private void ForgetWaitingBegin(string path)
    {
        _notBegun.Remove(path);
        _beginAgainAt.Remove(path);
    }

    private void KeepForLater(ResetOp begin)
    {
        // What goes on from one that waits itself goes behind it.
        _notBegun[begin.Path] = begin.Continue && _notBegun.TryGetValue(begin.Path, out var first)
            ? first with { Header = begin.Header, Lines = [.. first.Lines, .. begin.Lines] }
            : begin;
    }

    private void ApplyReset(ResetOp reset)
    {
        if (!reset.Continue)
        {
            WriteWhole(reset.Path, reset.Header, reset.Lines, minKeepFrom: reset.ArchiveHead);
            return;
        }
        // A read failure throws (and faults the next flush) rather than rewriting the file
        // over lines it could not read.
        CutTornEnd(reset.Path);
        var current = ReadFile(reset.Path);
        if (current is null)
        {
            WriteWhole(reset.Path, reset.Header, reset.Lines);
            return;
        }
        var header = JsonSerializer.Deserialize<TranscriptHeader>(reset.Header, HeaderJson)!;
        var lines = new List<string>(current.Lines.Count + reset.Lines.Count);
        lines.AddRange(current.Lines);
        lines.AddRange(reset.Lines);
        WriteWhole(reset.Path, SerializeHeader(header with { Created = current.Header.Created }), lines);
    }

    private void Apply(Op op)
    {
        switch (op)
        {
            case ReadOp read:
                read.Done.TrySetResult(ReadFile(read.Path, read.IncludeArchive));
                break;

            case ReadBackOp back:
                back.Done.TrySetResult(ReadBack(back));
                break;

            case CarryOp carry:
                BeginAgain(carry.Path);
                carry.Done.TrySetResult(Carry(carry));
                break;

            case ReadAllOp readAll:
                readAll.Done.TrySetResult(ReadAll(readAll.Directory, readAll.Partial));
                break;

            case FlushOp flush:
            {
                var failure = flush.Tells ? _controlFailure : null;
                if (flush.Tells) _controlFailure = null;
                if (failure is null) flush.Done.TrySetResult();
                else flush.Done.TrySetException(failure);
                break;
            }

            case DeleteOp del:
                ForgetWaitingBegin(del.Path);
                _sizes.Remove(del.Path);
                _archiveRetryAt.Remove(del.Path);
                _missing.TryRemove(del.Path, out _);
                // No Exists guard: Exists answers false for an access or I/O error too, which
                // acknowledged a delete that never happened. Delete is already a no-op for a
                // missing file; only a missing DIRECTORY throws, and that is absence as well.
                // The archive is the same transcript's older part, so it goes with it; a failure
                // on either faults the delete, and a retry finds the other already gone.
                DeleteIfPresent(del.Path);
                DeleteIfPresent(ArchivePathOf(del.Path));
                break;

            case RemoveLinesOp remove:
                // What waits holds lines too, and would bring back what is removed here. While it cannot be written, this fails.
                BeginAgain(remove.Path);
                SettleArchive(remove.Path, LiveHeader(remove.Path));
                // The archive first: it is the older part, and a failure leaves the live file, which a retry reads again.
                RemoveLines(ArchivePathOf(remove.Path), remove.Keep, deleteWhenEmpty: true);
                RemoveLines(remove.Path, remove.Keep, deleteWhenEmpty: false, header =>
                {
                    var length = new FileInfo(ArchivePathOf(remove.Path)) is { Exists: true } archive ? archive.Length : 0L;
                    return ParseHeader(header) is { } was && was.ArchiveLength != length ? SerializeHeader(was with { ArchiveLength = length }) : header;
                });
                _sizes.Remove(remove.Path);
                break;

            case ResetOp reset:
                if (reset.Continue) BeginAgain(reset.Path);
                ApplyReset(reset);
                ForgetWaitingBegin(reset.Path);
                break;

            case UpdateHeaderOp update:
            {
                if (_notBegun.TryGetValue(update.Path, out var begin) && ParseHeader(begin.Header) is { } waiting)
                {
                    _notBegun[update.Path] = begin with { Header = SerializeHeader(update.Mutate(waiting)) };
                    BeginAgain(update.Path);
                    return;
                }
                var current = ReadFile(update.Path);
                if (current is null) return; // deleted, or never begun: nothing to amend
                WriteWhole(update.Path, SerializeHeader(update.Mutate(current.Header)), current.Lines);
                break;
            }

            case AppendOp append:
            {
                BeginAgain(append.Path, forAppend: true);
                if (!_sizes.ContainsKey(append.Path)) CutTornEnd(append.Path);
                var size = SizeOf(append.Path);
                if (size < 0)
                {
                    // Appending to a transcript nobody began: it was deleted (the user ended it)
                    // or never created. Silently dropping is right — a headerless file would be
                    // unreadable anyway, and resurrecting a deleted transcript is the bug. Who waits for a line of its own
                    // to be on file is not told that it is.
                    if (append.Raw > 0 || append.Gap is null) append.Ack?.TrySetException(new IOException("There is no transcript to write to"));
                    return;
                }
                Add(_missing, append.Path, append.MissingBefore);
                var bytes = append.Bytes;
                var missing = append.Gap is not null && _missing.TryGetValue(append.Path, out var lost) ? lost : 0;
                if (missing > 0) bytes = [.. Encoding.UTF8.GetBytes(append.Gap!(missing) + "\n"), .. bytes];
                if (size + bytes.Length > _maxFileBytes && ArchiveAllowed(append.Path))
                {
                    // The move leaves room for the incoming record rather than assuming that
                    // moving half the file does. Whether or not it could, the record is written:
                    // a live file past the cap is the price of a failed move, never a lost line.
                    ArchiveOlder(append.Path, bytes.Length);
                    size = SizeOf(append.Path);
                    if (size < 0) return;
                }
                using (var fs = SharedFile.OpenAppend(append.Path))
                {
                    var end = fs.Length;
                    try
                    {
                        AppendingForTests?.Invoke(append.Path);
                        fs.Write(bytes);
                        fs.Flush();
                    }
                    catch
                    {
                        // A full disk can take the first part of it. Left there, the next line would go on in the same one,
                        // and half a stream mark names another place.
                        try { fs.SetLength(end); } catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException) { }
                        _sizes.Remove(append.Path);
                        throw;
                    }
                }
                TrackSize(append.Path, size + bytes.Length);
                if (missing > 0) _missing.AddOrUpdate(append.Path, 0, (_, was) => was - missing);
                break;
            }
        }
    }

    /// <summary>
    /// Removes what a crash left of the line it was writing. Nobody was told that line was written, and the next one would go on
    /// in it. Asked when the writer first comes to a file.
    /// </summary>
    private static void CutTornEnd(string path)
    {
        if (!File.Exists(path)) return;
        using var fs = SharedFile.Retry(() => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete));
        if (fs.Length == 0) return;
        fs.Seek(-1, SeekOrigin.End);
        // No line at all: not a transcript of ours, and not ours to change.
        if (fs.ReadByte() == '\n' || LastCompleteLineEnd(fs) is not (> 0 and var end)) return;
        fs.SetLength(end);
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

    /// <summary>
    /// Writes a live transcript whole — header plus <paramref name="lines"/> — via a temp file and
    /// a rename. Lines that do not fit the cap (from the front: at least up to
    /// <paramref name="minKeepFrom"/>, then whatever else the budget needs) are first appended to
    /// the archive. If that archive append fails, <paramref name="abandonOnArchiveFailure"/>
    /// decides: true leaves the live file as it was and rethrows (an overflow move — nothing is
    /// lost by not making it); false writes every line into the live file uncapped (a reset — the
    /// caller's lines must land somewhere, and dropping them is what this store no longer does).
    /// </summary>
    /// <param name="lineChunks">
    /// The lines are base64 chunks of a line protocol (kind <c>pipes</c>), so the live file must
    /// begin on a protocol line: the archive takes the rest of its last line with it, splitting a
    /// chunk where needed so that archive + live is the same byte stream — see <see cref="LineChunks"/>.
    /// </param>
    private void WriteWhole(string path, string header, IReadOnlyList<string> lines, long reserve = 0,
        bool lineChunks = false, int minKeepFrom = 0, bool abandonOnArchiveFailure = false)
    {
        WritingWholeForTests?.Invoke(path);
        var dir = Path.GetDirectoryName(path)!;
        EnsureDirectory(dir);

        // Keep the newest lines that fit the cap; the older ones move to the archive.
        // Budgeted on what is WRITTEN — the escaped line plus its newline — not on the raw line:
        // escaping grows a line, and the platform's NewLine is not one byte on Windows.
        var settled = File.Exists(ArchivePathOf(path)) ? SettleArchive(path, LiveHeader(path)) : 0;
        // 0 too: a first move that a crash cuts off leaves an archive no line of which is the archive's yet.
        header = WithArchiveLength(header, settled);
        // The length grows by the digits a move adds to it.
        var budget = _maxFileBytes - Encoding.UTF8.GetByteCount(WithArchiveLength(header, long.MaxValue)) - 1 - reserve;
        var start = 0;
        long total = 0;
        var escaped = new string[lines.Count];
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            escaped[i] = Escape(lines[i]);
            if (start > 0) continue;
            var len = Encoding.UTF8.GetByteCount(escaped[i]) + 1;
            if (total + len > budget) { start = i + 1; continue; }
            total += len;
        }
        start = Math.Max(start, Math.Min(minKeepFrom, lines.Count));

        string? archivedHead = null;
        string? keptFirst = null;
        if (lineChunks && start > 0)
        {
            // A cut at a chunk boundary is a cut wherever a read happened to end. If the chunk
            // archived last did not end a protocol line, archive through the next newline.
            // A stream mark is no chunk: the one before it is what was archived last.
            // Best in front of what the daemon itself wrote: a chat's entries go by the stamp in front of them.
            var own = start;
            while (own < lines.Count - 1 && !ChatStamp.BeginsEntry(lines[own])) own++;
            if (own < lines.Count - 1) start = own;
            var last = start - 1;
            while (last > 0 && PtyHost.PipeStreamMark.Is(lines[last])) last--;
            var torn = !LineChunks.EndsWithNewline(lines[last]);
            while (torn && start < lines.Count)
            {
                var cut = LineChunks.TrimThroughNewline(lines[start], out var rest, out var restBytes);
                if (cut == LineChunks.Cut.Partial)
                {
                    var raw = Convert.FromBase64String(lines[start]);
                    archivedHead = Convert.ToBase64String(raw, 0, raw.Length - restBytes);
                    keptFirst = rest;
                }
                else start++;
                torn = cut == LineChunks.Cut.NoNewline;
            }
        }

        var archived = start > 0 || archivedHead is not null;
        long archiveLengthBefore = -1;
        if (archived)
        {
            var toArchive = new List<string>(start + 1);
            for (var i = 0; i < start; i++) toArchive.Add(escaped[i]);
            if (archivedHead is not null) toArchive.Add(archivedHead);
            try
            {
                // An older build's header does not say how long the archive is. It has to before anything is put behind it.
                if (LiveHeader(path) is { } was && was.ArchiveLength != settled)
                    RemoveLines(path, _ => true, deleteWhenEmpty: false, line => WithArchiveLength(line, settled));
                archiveLengthBefore = AppendToArchive(ArchivePathOf(path), WithArchiveLength(header, null), toArchive);
                MovedToArchiveForTests?.Invoke();
                header = WithArchiveLength(header, new FileInfo(ArchivePathOf(path)).Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"!! Transcript archive failed for {Path.GetFileName(path)}; " +
                    $"keeping every line in the live file: {ex.GetType().Name}: {ex.Message}");
                if (abandonOnArchiveFailure) throw;
                start = 0;
                keptFirst = null;
                archived = false;
            }
        }

        var temp = path + ".tmp";
        long written;
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var w = new StreamWriter(fs, new UTF8Encoding(false)) { NewLine = "\n" })
            {
                w.WriteLine(header);
                for (var i = start; i < lines.Count; i++)
                    w.WriteLine(i == start && keptFirst is not null ? keptFirst : escaped[i]);
                w.Flush();
                // Lines were just moved out of this file: the replacement must be durable before it
                // takes the old file's name, or a crash could leave neither copy of the kept half.
                if (archived) fs.Flush(flushToDisk: true);
                written = fs.Length;
            }
            SharedFile.Replace(temp, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The live file still holds every line it held; the lines just appended to the archive
            // would now be in both. Take them back out, so archive + live stays every line once.
            if (archiveLengthBefore >= 0) TruncateArchive(ArchivePathOf(path), archiveLengthBefore);
            try { File.Delete(temp); } catch (Exception) { /* a leftover temp is swept at start-up */ }
            throw;
        }
        RestrictMode(path);
        TrackSize(path, written);
    }

    private static string WithArchiveLength(string header, long? length) =>
        ParseHeader(header) is { } parsed ? SerializeHeader(parsed with { ArchiveLength = length }) : header;

    private TranscriptHeader? LiveHeader(string path)
    {
        try
        {
            using var live = _openRead(path);
            return ParseHeader(FirstLine(live)?.Line);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    /// <summary>
    /// Appends escaped lines to an archive and flushes them to disk. A new archive starts with the
    /// header it was created under, so it is self-describing. A torn tail from an interrupted
    /// append is cut back to the last complete line first (that fragment is still whole in the
    /// live file, which is only rewritten after this returns). A failure rolls the archive back to
    /// its length before this call — those lines are all still in the live file — and rethrows.
    /// </summary>
    private static long AppendToArchive(string archivePath, string header, IReadOnlyList<string> escapedLines)
    {
        var created = !File.Exists(archivePath);
        using var fs = SharedFile.Retry(() => new FileStream(archivePath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.Read | FileShare.Delete));
        if (created) RestrictMode(archivePath);
        var original = fs.Length;
        try
        {
            var completeLength = original == 0 ? 0 : LastCompleteLineEnd(fs);
            if (completeLength != original)
            {
                fs.SetLength(completeLength);
                original = completeLength;
            }
            fs.Seek(0, SeekOrigin.End);
            using (var w = new StreamWriter(fs, new UTF8Encoding(false), 64 * 1024, leaveOpen: true) { NewLine = "\n" })
            {
                if (fs.Length == 0) w.WriteLine(header);
                foreach (var line in escapedLines) w.WriteLine(line);
                w.Flush();
            }
            fs.Flush(flushToDisk: true);
            return original;
        }
        catch
        {
            try { fs.SetLength(original); fs.Flush(flushToDisk: true); }
            catch { /* what is left is past the length the live file's header says, and is cut off then */ }
            throw;
        }
    }

    /// <summary>
    /// Cuts an archive back to <paramref name="length"/> after the live rewrite it was appended for failed
    /// (or removes it, when this append created it). Best effort: if it fails too, a run of lines is in
    /// both files, which is what a crash between the two writes leaves as well (<see cref="SettleArchive"/>).
    /// </summary>
    private static void TruncateArchive(string archivePath, long length)
    {
        try
        {
            if (length == 0) { SharedFile.Delete(archivePath); return; }
            using var fs = SharedFile.Retry(() => new FileStream(archivePath, FileMode.Open, FileAccess.Write,
                FileShare.Read | FileShare.Delete));
            fs.SetLength(length);
            fs.Flush(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"Transcript archive rollback failed for {Path.GetFileName(archivePath)}: {ex.GetType().Name}");
        }
    }

    /// <summary>The length of <paramref name="fs"/> up to and including its last newline (0 if none).</summary>
    private static long LastCompleteLineEnd(FileStream fs)
    {
        var buffer = new byte[64 * 1024];
        var end = fs.Length;
        while (end > 0)
        {
            var count = (int)Math.Min(buffer.Length, end);
            fs.Seek(end - count, SeekOrigin.Begin);
            fs.ReadExactly(buffer, 0, count);
            var at = Array.LastIndexOf(buffer, (byte)'\n', count - 1);
            if (at >= 0) return end - count + at + 1;
            end -= count;
        }
        return 0;
    }

    /// <summary>
    /// A live file reached the cap: moves the older half of its lines (more if the incoming
    /// <paramref name="reserve"/> needs it) to the archive and rewrites the live file with the
    /// rest. A failed move leaves the live file untouched and defers the next attempt by
    /// <see cref="ArchiveRetryDelay"/>, so a full disk is not re-read on every append.
    /// </summary>
    private void ArchiveOlder(string path, long reserve)
    {
        var current = ReadFile(path);
        if (current is null) { _sizes.Remove(path); return; }
        if (current.Lines.Count == 0) return; // only the header: nothing to move; the record goes in past the cap
        try
        {
            WriteWhole(path, SerializeHeader(current.Header), current.Lines, reserve,
                lineChunks: current.Header.Kind == ChatRecord.ClaudeKind,
                minKeepFrom: current.Lines.Count / 2, abandonOnArchiveFailure: true);
            _archiveRetryAt.Remove(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Logged by WriteWhole when the archive failed; the live file is as it was.
            if (_archiveRetryAt.Count >= _maxTrackedSizes) _archiveRetryAt.Clear();
            _archiveRetryAt[path] = DateTime.UtcNow + ArchiveRetryDelay;
        }
    }

    /// <summary>
    /// Rewrites one file without the lines <paramref name="keep"/> refuses: its header line and every kept line as they
    /// are, streamed (an archive has no size bound) into a temp file that is flushed and renamed over it. Nothing is
    /// written when nothing goes. A torn last line of an archive is a fragment the live file holds whole, and is dropped.
    /// </summary>
    /// <param name="reheader">The header it gets, from the one it has.</param>
    private void RemoveLines(string path, Func<string, bool> keep, bool deleteWhenEmpty, Func<string, string>? reheader = null)
    {
        Stream stream;
        try { stream = _openRead(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        var temp = path + ".tmp";
        long kept = 0, removed = 0;
        var changed = false;
        try
        {
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var w = new StreamWriter(fs, new UTF8Encoding(false)) { NewLine = "\n" })
            {
                RestrictMode(temp);
                if (reader.ReadLine() is not { } was) return;
                var header = reheader?.Invoke(was) ?? was;
                changed = header != was;
                w.WriteLine(header);
                while (reader.ReadLine() is { } line)
                {
                    if (line.Length == 0) continue;
                    if (!keep(Unescape(line))) { removed++; continue; }
                    w.WriteLine(line);
                    kept++;
                }
                w.Flush();
                fs.Flush(flushToDisk: true);
            }
            if (removed == 0 && !changed) return;
            if (kept == 0 && deleteWhenEmpty) DeleteIfPresent(path);
            else SharedFile.Replace(temp, path);
        }
        finally
        {
            try { File.Delete(temp); } catch (Exception) { /* a leftover temp is swept at start-up */ }
        }
    }

    private bool ArchiveAllowed(string path)
        => !_archiveRetryAt.TryGetValue(path, out var at) || DateTime.UtcNow >= at;

    private static void DeleteIfPresent(string path)
    {
        try { SharedFile.Delete(path); }
        catch (DirectoryNotFoundException) { }
        catch (FileNotFoundException) { }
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
        // Whatever exits from here is the daemon going away: resume records are kept.
        DaemonStopping = true;
        _queue.Writer.TryComplete();
        try { await _writer.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch { /* the remaining writes are lost; the daemon is going away */ }
        Volatile.Read(ref _room).TrySetResult(); // nobody waits for a store that is closed
    }
}
