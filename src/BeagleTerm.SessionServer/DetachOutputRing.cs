namespace BeagleTerm.SessionServer;

/// <summary>
/// Caps for detached-output buffering.
///
/// <para>
/// The two PTY id-spaces no longer need the same budget, because they no longer use the ring for
/// the same thing. <c>ManagedSession</c> (the <c>session.*</c> space) still REPLAYS the ring on
/// reattach, so its budget is how much scrollback a returning client gets.
/// <c>ManagedProcess</c> (the <c>process.*</c> space) paints a screen from its emulator instead,
/// so its ring is a live hand-off buffer and a degraded fallback — history there is the
/// emulator's scrollback, not the ring's bytes.
/// </para>
/// </summary>
internal static class DetachBufferLimits
{
    /// <summary>
    /// Budget for a ring that is still the reattach MECHANISM (<c>ManagedSession</c>).
    ///
    /// <para>
    /// The BYTE budget is the primary bound — it matches the OOM failure mode (a chatty detached
    /// PTY accumulating output overnight). Configurable via env for ops tuning; default 2 MB of
    /// decoded output per session.
    /// </para>
    /// </summary>
    internal static readonly long MaxBytes =
        ParseEnvLong("BEAGLE_DETACH_BUFFER_BYTES", 2L * 1024 * 1024);

    /// <summary>
    /// Budget for a ring that is only a hand-off buffer and a fallback (<c>ManagedProcess</c>).
    ///
    /// <para>
    /// An eighth of the replay budget, because nothing replays it in the normal path: attach and
    /// foreground both paint the emulator's screen and then clear this. Sizing it for overnight
    /// history was a cost paid per DETACHED PROCESS for output that is now delivered from the
    /// screen instead — a user with several terminals left running was holding megabytes of bytes
    /// nobody would ever read.
    /// </para>
    /// <para>
    /// It still needs real capacity: it absorbs output between the read loop and a slow writer,
    /// and it is what a client gets if the emulator cannot produce a snapshot.
    /// </para>
    /// </summary>
    internal static readonly long ProcessMaxBytes =
        ParseEnvLong("BEAGLE_PROCESS_BUFFER_BYTES", 256L * 1024);

    /// <summary>Preallocation ceiling, so a flood of tiny chunks is bounded too.</summary>
    internal const int MaxChunks = 8192;

    /// <summary>
    /// Slot ceiling for the process ring. Preallocated per process, so it is sized against
    /// <see cref="ProcessMaxBytes"/> rather than inherited from the replay ring: 8192 slots is
    /// roughly 200 KB of empty array guarding a 256 KB byte budget, which is most of the memory
    /// this ring was just shrunk to save.
    /// </summary>
    internal const int ProcessMaxChunks = 2048;

    private static long ParseEnvLong(string name, long fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return long.TryParse(raw, out var v) && v > 0 ? v : fallback;
    }
}

/// <summary>
/// Fixed-capacity, byte-capped FIFO ring buffer for a detached PTY's output.
/// Backed by a single preallocated slot array, so appending costs nothing beyond the caller's
/// chunk string itself (no realloc/copy churn as it grows — the failure mode of the old
/// unbounded <c>List&lt;string&gt;</c>). When the byte budget or slot capacity would be exceeded,
/// the oldest chunk(s) are dropped and their decoded byte count is accumulated so replay can emit
/// a single truncation marker.
///
/// Not thread-safe by itself — the owner (<c>ManagedSession</c> / <c>ManagedProcess</c>) serializes
/// all access under its <c>_bufferLock</c>. Chunks are stored base64-encoded (the wire form) with
/// their decoded byte length, which is what both the byte cap and the dropped-bytes marker are
/// measured in.
/// </summary>
internal sealed class DetachOutputRing
{
    private readonly struct Chunk
    {
        public readonly string Data;
        public readonly int DecodedBytes;
        public readonly long Seq;
        public Chunk(string data, int decodedBytes, long seq)
        {
            Data = data;
            DecodedBytes = decodedBytes;
            Seq = seq;
        }
    }

    private readonly Chunk[] _slots;
    private readonly long _maxBytes;
    private int _head;              // index of the oldest chunk
    private int _count;
    private long _bufferedBytes;
    private long _droppedBytes;         // cumulative decoded bytes evicted by overflow
    private long _announcedDroppedBytes; // dropped bytes already surfaced via a truncation marker
    private long _seqCounter;

    // Line-protocol mode only: an eviction left the head starting inside a line. Stays set while
    // no newline has been seen since, so a line longer than the ring is dropped whole.
    private readonly bool _lineProtocol;
    private bool _headTorn;

    /// <param name="lineProtocol">
    /// The chunks are a retained line protocol (a pipes process's JSONL) that is replayed from the
    /// head, so the head must always sit on a line boundary. Eviction is per chunk and a chunk is
    /// whatever one read returned; without this the oldest retained chunk can begin in the middle
    /// of a JSON line and the replay opens with a line no parser can read. Off for a terminal's
    /// ring, whose bytes are a screen's history and have no lines to respect.
    /// </param>
    public DetachOutputRing(long maxBytes, int slotCapacity, bool lineProtocol = false)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (slotCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(slotCapacity));
        _maxBytes = maxBytes;
        _slots = new Chunk[slotCapacity];
        _lineProtocol = lineProtocol;
    }

    public int Count => _count;
    public long BufferedBytes => _bufferedBytes;
    public long DroppedBytes => _droppedBytes;
    public bool IsEmpty => _count == 0;

    /// <summary>
    /// Sequence of the most recently appended chunk, or -1 when nothing has ever been appended.
    ///
    /// <para>
    /// A watermark for "everything the screen has already seen". A screen snapshot is taken under
    /// the same lock as <see cref="Append"/>, so it reflects exactly the chunks up to this value;
    /// discarding through it — rather than <see cref="Clear"/>ing — is what stops a chunk that
    /// arrived AFTER the snapshot from being thrown away as though the snapshot covered it.
    /// </para>
    /// </summary>
    public long NewestSeq => _seqCounter - 1;

    /// <summary>
    /// Drops buffered chunks up to and including <paramref name="seq"/>, leaving anything newer.
    /// Returns the number dropped.
    ///
    /// <para>
    /// The bounded counterpart to <see cref="Clear"/>: used after a screen snapshot has been
    /// delivered, where "the snapshot already reflects the ring" is only true of the chunks that
    /// existed when the snapshot was taken.
    /// </para>
    /// </summary>
    public int DropThrough(long seq)
    {
        int dropped = 0;
        while (_count > 0)
        {
            var c = _slots[_head];
            if (c.Seq > seq) break;
            _slots[_head] = default;
            _head = (_head + 1) % _slots.Length;
            _count--;
            _bufferedBytes -= c.DecodedBytes;
            dropped++;
        }

        // A truncation marker describes a gap in a replay that is no longer going to happen for
        // the range the snapshot covered, so settle it exactly as Clear does.
        _announcedDroppedBytes = _droppedBytes;
        return dropped;
    }

    /// <summary>
    /// Appends a chunk, first evicting the oldest chunks while the new one would exceed the slot
    /// capacity or the byte budget. A single chunk larger than the whole budget is still stored
    /// (PTY reads are &lt;= 4 KB, far below any MB-scale cap); the invariant is only that total
    /// buffered bytes never grow without bound.
    /// </summary>
    public void Append(string data, int decodedBytes)
    {
        while (_count > 0 && (_count == _slots.Length || _bufferedBytes + decodedBytes > _maxBytes))
            EvictOldest();

        int tail = (_head + _count) % _slots.Length;
        _slots[tail] = new Chunk(data, decodedBytes, unchecked(_seqCounter++));
        _count++;
        _bufferedBytes += decodedBytes;

        // After the append, so the scan for the next line start can reach the new chunk.
        if (_headTorn)
            AlignHeadToLineStart();
    }

    private void EvictOldest()
    {
        var c = _slots[_head];
        _slots[_head] = default; // drop the string reference so it can be GC'd
        _head = (_head + 1) % _slots.Length;
        _count--;
        _bufferedBytes -= c.DecodedBytes;
        _droppedBytes += c.DecodedBytes;

        // The next chunk starts a line only if this one ended one.
        if (_lineProtocol)
            _headTorn = !LineChunks.EndsWithNewline(c.Data);
    }

    /// <summary>
    /// Drops the remainder of the line an eviction cut into: everything from the head up to and
    /// including the first newline. The chunk holding that newline keeps its sequence, so a
    /// delivery watermark that names it stays valid. If no newline is buffered at all, everything
    /// goes and the head stays torn until one arrives.
    /// </summary>
    private void AlignHeadToLineStart()
    {
        while (_count > 0)
        {
            var c = _slots[_head];
            var cut = LineChunks.TrimThroughNewline(c.Data, out var rest, out var restBytes);
            if (cut == LineChunks.Cut.NoNewline)
            {
                EvictOldestTorn(c);
                continue;
            }

            if (cut == LineChunks.Cut.Whole)
            {
                EvictOldestTorn(c);
            }
            else
            {
                _slots[_head] = new Chunk(rest, restBytes, c.Seq);
                _bufferedBytes -= c.DecodedBytes - restBytes;
                _droppedBytes += c.DecodedBytes - restBytes;
            }
            _headTorn = false;
            return;
        }
    }

    private void EvictOldestTorn(Chunk c)
    {
        _slots[_head] = default;
        _head = (_head + 1) % _slots.Length;
        _count--;
        _bufferedBytes -= c.DecodedBytes;
        _droppedBytes += c.DecodedBytes;
    }

    /// <summary>
    /// Drops every buffered chunk and forgets any pending truncation marker.
    ///
    /// <para>
    /// Used when a screen snapshot has been delivered instead of a replay: the snapshot already
    /// reflects everything in the ring, so keeping it would show the client the same output twice
    /// — once as the painted screen and again as the transcript behind it. The dropped-bytes
    /// counter is settled too, because a truncation marker describes a gap in a replay that is no
    /// longer going to happen.
    /// </para>
    /// </summary>
    public void Clear()
    {
        Array.Clear(_slots);
        _head = 0;
        _count = 0;
        _bufferedBytes = 0;
        _announcedDroppedBytes = _droppedBytes;
    }

    /// <summary>Peeks the oldest chunk without removing it. The returned <paramref name="seq"/>
    /// identifies it for a later <see cref="RemoveOldest"/> after a successful send.</summary>
    public bool TryPeek(out string data, out long seq)
    {
        if (_count == 0) { data = ""; seq = -1; return false; }
        var c = _slots[_head];
        data = c.Data;
        seq = c.Seq;
        return true;
    }

    /// <summary>
    /// Peeks the oldest chunk with a sequence GREATER than <paramref name="afterSeq"/>, without
    /// removing anything. Transcript mode's read: delivery advances a watermark instead of
    /// consuming chunks, so the ring's contents remain replayable to the next client while the
    /// current one receives each chunk exactly once. Sequences are contiguous (evictions take the
    /// head, appends take the tail), so the position is index math, not a scan.
    /// </summary>
    public bool TryPeekAfter(long afterSeq, out string data, out long seq)
    {
        if (_count == 0) { data = ""; seq = -1; return false; }

        var oldest = _slots[_head].Seq;
        var offset = afterSeq < oldest ? 0 : afterSeq - oldest + 1;
        if (offset >= _count) { data = ""; seq = -1; return false; }

        var c = _slots[(int)((_head + offset) % _slots.Length)];
        data = c.Data;
        seq = c.Seq;
        return true;
    }

    /// <summary>
    /// Removes the oldest chunk iff it still matches <paramref name="seq"/> — i.e. it was not
    /// concurrently evicted by an <see cref="Append"/> between the peek and this call. Returning
    /// false means the peeked chunk was already dropped as overflow; the caller must not remove
    /// the (newer, unsent) chunk now at the head.
    /// </summary>
    public bool RemoveOldest(long seq)
    {
        if (_count == 0) return false;
        var c = _slots[_head];
        if (c.Seq != seq) return false;
        _slots[_head] = default;
        _head = (_head + 1) % _slots.Length;
        _count--;
        _bufferedBytes -= c.DecodedBytes;
        return true;
    }

    /// <summary>
    /// Decoded bytes dropped by overflow that have not yet been surfaced in a truncation marker.
    /// The caller sends a single <c>[beagleterm: N bytes ... dropped]</c> marker for this amount,
    /// then calls <see cref="CommitDropMarker"/> only after the send is confirmed — so a failed
    /// send does not silently lose the marker.
    /// </summary>
    public long PendingDropBytes => _droppedBytes - _announcedDroppedBytes;

    /// <summary>Marks <paramref name="bytes"/> of dropped output as announced, after the marker
    /// carrying that count was successfully delivered.</summary>
    public void CommitDropMarker(long bytes) => _announcedDroppedBytes += bytes;

    /// <summary>
    /// The single truncation marker text for <paramref name="droppedBytes"/> of lost output,
    /// already base64-encoded for the wire. Shared so both id-spaces surface gaps identically.
    /// </summary>
    public static string BuildDropMarkerData(long droppedBytes)
    {
        var marker = $"\r\n[beagleterm: {droppedBytes} bytes of detached output dropped]\r\n";
        return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(marker));
    }
}

/// <summary>
/// Line boundaries in a stream held as base64 chunks — a pipes process's JSONL, in the ring and
/// in its transcript file. Both drop their oldest chunks to stay bounded, and a chunk boundary is
/// wherever a read happened to end, so whatever is dropped from the front must take the rest of
/// its last line with it. The terminator is LF: it is what the consumer splits on
/// (<c>claude-pty.ts</c>), and a CR before it belongs to the line it ends.
/// </summary>
internal static class LineChunks
{
    internal enum Cut
    {
        /// <summary>No newline in the chunk: all of it belongs to the cut line.</summary>
        NoNewline,
        /// <summary>The newline is the chunk's last byte: nothing of it survives.</summary>
        Whole,
        /// <summary>The chunk continues past the newline; the remainder is returned.</summary>
        Partial,
    }

    /// <summary>
    /// True when the chunk's last byte is a newline, i.e. the chunk after it starts a line.
    /// Anything that is not base64 answers true: nothing is known, so nothing more is dropped.
    /// </summary>
    internal static bool EndsWithNewline(string base64)
    {
        if (base64.Length < 4) return true;
        Span<byte> last = stackalloc byte[3];
        return !Convert.TryFromBase64Chars(base64.AsSpan(base64.Length - 4), last, out var n)
            || n == 0 || last[n - 1] == (byte)'\n';
    }

    /// <summary>
    /// Splits a chunk after its first newline. <paramref name="rest"/> is what follows, re-encoded.
    /// An undecodable chunk is reported as <see cref="Cut.Whole"/> with nothing kept from it —
    /// it ends the cut rather than extending it over chunks that may be intact.
    /// </summary>
    internal static Cut TrimThroughNewline(string base64, out string rest, out int restBytes)
    {
        rest = "";
        restBytes = 0;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); }
        catch (FormatException) { return Cut.Whole; }

        var newline = Array.IndexOf(bytes, (byte)'\n');
        if (newline < 0) return Cut.NoNewline;
        if (newline == bytes.Length - 1) return Cut.Whole;

        restBytes = bytes.Length - newline - 1;
        rest = Convert.ToBase64String(bytes, newline + 1, restBytes);
        return Cut.Partial;
    }
}
