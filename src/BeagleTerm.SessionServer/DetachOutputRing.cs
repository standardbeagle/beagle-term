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

    public DetachOutputRing(long maxBytes, int slotCapacity)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (slotCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(slotCapacity));
        _maxBytes = maxBytes;
        _slots = new Chunk[slotCapacity];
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
    }

    private void EvictOldest()
    {
        var c = _slots[_head];
        _slots[_head] = default; // drop the string reference so it can be GC'd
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
