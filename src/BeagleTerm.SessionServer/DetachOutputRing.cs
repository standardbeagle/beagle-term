using System.Buffers;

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
/// Byte-capped FIFO ring buffer for a PTY's output, holding the RAW bytes each read returned.
///
/// <para>
/// Chunks used to be stored as base64 strings — the wire form — which is 4/3 the bytes as chars
/// and so 8/3 the bytes in memory: a pipes ring at its 2 MB budget really held ~5.3 MB. Now the
/// bytes are copied into pooled 32 KB pages (<see cref="PageSize"/>, rented from
/// <see cref="ArrayPool{T}.Shared"/>) and base64 is produced only when a chunk is SENT
/// (<see cref="OutputNotificationFrame"/>), straight into the outgoing frame. Adjacent chunks in a
/// page are contiguous, which is what lets a drain send a run of them as one notification
/// (<see cref="TryPeekRun"/>). A page goes back to the pool as soon as no retained chunk is in it,
/// so an empty ring — the normal state of a terminal whose client keeps up — holds no page at all.
/// </para>
/// <para>
/// The slot array grows on demand up to its capacity and shrinks again when the ring empties, for
/// the same reason: it used to be preallocated at full capacity (196 KB for 8192 slots) for every
/// PTY whether or not a single chunk was ever buffered.
/// </para>
///
/// Not thread-safe by itself — the owner (<see cref="PtyOutputPump"/>) serializes all access under
/// its lock, and a span handed out by a peek is valid only until the next mutation under that
/// lock (the page behind it may be returned to the pool). Callers therefore copy what they peek
/// (into a frame) before releasing the lock. The byte cap and the dropped-bytes marker are measured
/// in raw bytes — the same "decoded bytes" they always were.
/// </summary>
internal sealed class DetachOutputRing
{
    /// <summary>
    /// Page size: a power of two the shared pool buckets exactly, and small enough that a whole
    /// page's worth of output, base64-encoded in a frame (~44 KB), stays off the large object heap.
    /// </summary>
    internal const int PageSize = 32 * 1024;

    private const int InitialSlots = 16;

    private readonly struct Chunk
    {
        public readonly byte[] Page;
        public readonly int Offset;
        public readonly int Length;
        public readonly long Seq;
        public Chunk(byte[] page, int offset, int length, long seq)
        {
            Page = page;
            Offset = offset;
            Length = length;
            Seq = seq;
        }

        public ReadOnlySpan<byte> Span => Page.AsSpan(Offset, Length);
    }

    private Chunk[] _slots = new Chunk[InitialSlots];
    private readonly int _slotCapacity;
    private readonly long _maxBytes;
    private int _head;              // index of the oldest chunk
    private int _count;
    private long _bufferedBytes;
    private long _droppedBytes;         // cumulative raw bytes evicted by overflow
    private long _announcedDroppedBytes; // dropped bytes already surfaced via a truncation marker
    private long _seqCounter;

    // The page new chunks are written into, and how much of it is used. Null when the ring holds
    // nothing (the page went back to the pool with the last chunk).
    private byte[]? _tailPage;
    private int _tailUsed;

    // Line-protocol mode only: an eviction left the head starting inside a line. Stays set while
    // no newline has been seen since, so a line longer than the ring is dropped whole.
    private readonly bool _lineProtocol;
    private bool _headTorn;

    // Line-protocol mode only: lines for the reader of the moment (PassingLines). They are numbered with the chunks, so
    // they are delivered in their place, and kept apart from them, so they never push one out and are never replayed.
    private readonly Queue<(long Seq, byte[] Data)> _passing = new();
    private long _passingBytes;

    /// <summary>What a reader that falls behind may miss of the passing lines. The lines that last say the same, whole.</summary>
    internal const int MaxPassingBytes = 256 * 1024;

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
        _slotCapacity = slotCapacity;
        if (slotCapacity < InitialSlots) _slots = new Chunk[slotCapacity];
        _lineProtocol = lineProtocol;
    }

    public int Count => _count;
    public long BufferedBytes => _bufferedBytes;
    public long DroppedBytes => _droppedBytes;
    public bool IsEmpty => _count == 0;

    /// <summary>
    /// Bytes of storage the ring holds right now: its pages plus its slot array. What it costs in
    /// memory, as opposed to <see cref="BufferedBytes"/>, which is what it holds of the stream.
    /// </summary>
    internal long RetainedBytes
    {
        get
        {
            long pages = 0;
            byte[]? last = null;
            for (var i = 0; i < _count; i++)
            {
                var page = _slots[(_head + i) % _slots.Length].Page;
                if (ReferenceEquals(page, last)) continue;
                pages += page.Length;
                last = page;
            }
            if (_tailPage is not null && !ReferenceEquals(_tailPage, last)) pages += _tailPage.Length;
            // A Chunk is a reference, two ints and a long.
            return pages + (long)_slots.Length * (IntPtr.Size + 16);
        }
    }

    /// <summary>Slot array length right now. Test seam: the array grows and shrinks.</summary>
    internal int SlotArrayLength => _slots.Length;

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
        var dropped = RemoveThrough(seq);

        // A truncation marker describes a gap in a replay that is no longer going to happen for
        // the range the snapshot covered, so settle it exactly as Clear does.
        _announcedDroppedBytes = _droppedBytes;
        return dropped;
    }

    /// <summary>
    /// Removes delivered chunks: every chunk at the head with a sequence up to and including
    /// <paramref name="seq"/>. Unlike <see cref="DropThrough"/> it leaves a pending truncation
    /// marker alone — this is "these were sent", not "a snapshot covered these". A chunk evicted
    /// between the peek and this call is simply no longer there to remove, and a newer chunk is
    /// never removed (its sequence is higher). Returns the number removed.
    /// </summary>
    public int RemoveThrough(long seq)
    {
        int removed = 0;
        while (_count > 0 && _slots[_head].Seq <= seq)
        {
            ReleaseHead();
            removed++;
        }
        return removed;
    }

    /// <summary>
    /// Appends a copy of <paramref name="data"/>, first evicting the oldest chunks while the new
    /// one would exceed the slot capacity or the byte budget. A single chunk larger than the whole
    /// budget is still stored (PTY reads are &lt;= 4 KB, far below any MB-scale cap); the invariant
    /// is only that total buffered bytes never grow without bound.
    /// </summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        var length = data.Length;
        while (_count > 0 && (_count == _slotCapacity || _bufferedBytes + length > _maxBytes))
            EvictOldest();

        if (_count == _slots.Length) GrowSlots();

        // Chunks fill pages in order and never straddle one, so a page is free exactly when the
        // head moves past its last chunk. A chunk bigger than a page gets a page of its own size.
        if (_tailPage is null || _tailPage.Length - _tailUsed < length)
        {
            _tailPage = ArrayPool<byte>.Shared.Rent(Math.Max(PageSize, length));
            _tailUsed = 0;
        }
        data.CopyTo(_tailPage.AsSpan(_tailUsed));

        int tail = (_head + _count) % _slots.Length;
        _slots[tail] = new Chunk(_tailPage, _tailUsed, length, unchecked(_seqCounter++));
        _tailUsed += length;
        _count++;
        _bufferedBytes += length;

        // After the append, so the scan for the next line start can reach the new chunk.
        if (_headTorn)
            AlignHeadToLineStart();
    }

    /// <summary>
    /// Adds whole passing lines for the current reader, which has everything through <paramref name="deliveredThrough"/>.
    /// Over <see cref="MaxPassingBytes"/> the oldest go; nothing counts them as dropped, because nothing is lost.
    /// </summary>
    public void AppendPassing(ReadOnlySpan<byte> data, long deliveredThrough)
    {
        while (_passing.TryPeek(out var oldest) && (oldest.Seq <= deliveredThrough || _passingBytes + data.Length > MaxPassingBytes))
        {
            _passing.Dequeue();
            _passingBytes -= oldest.Data.Length;
        }
        _passing.Enqueue((_seqCounter++, data.ToArray()));
        _passingBytes += data.Length;
    }

    /// <summary>Forgets the passing lines: their reader is gone, and the next one starts from what lasts.</summary>
    public void DropPassing()
    {
        _passing.Clear();
        _passingBytes = 0;
    }

    /// <summary>Bytes of passing lines held right now.</summary>
    internal long PassingBytes => _passingBytes;

    private void GrowSlots()
    {
        var grown = new Chunk[Math.Min(_slotCapacity, Math.Max(InitialSlots, _slots.Length * 2))];
        for (var i = 0; i < _count; i++) grown[i] = _slots[(_head + i) % _slots.Length];
        _slots = grown;
        _head = 0;
    }

    /// <summary>
    /// Removes the head chunk and hands back the page it lived in if nothing else does. The
    /// returned chunk's bytes must not be read: its page may already be back in the pool.
    /// </summary>
    private Chunk ReleaseHead()
    {
        var c = _slots[_head];
        _slots[_head] = default; // drop the page reference
        _head = (_head + 1) % _slots.Length;
        _count--;
        _bufferedBytes -= c.Length;

        if (_count == 0)
        {
            // The newest chunk is always in the tail page, so an empty ring holds exactly that one.
            if (!ReferenceEquals(c.Page, _tailPage)) ArrayPool<byte>.Shared.Return(c.Page);
            ReleaseTailAndShrink();
        }
        else if (!ReferenceEquals(_slots[_head].Page, c.Page) && !ReferenceEquals(c.Page, _tailPage))
        {
            ArrayPool<byte>.Shared.Return(c.Page);
        }
        return c;
    }

    private void ReleaseTailAndShrink()
    {
        if (_tailPage is not null) ArrayPool<byte>.Shared.Return(_tailPage);
        _tailPage = null;
        _tailUsed = 0;
        _head = 0;
        // A backlog grew the slot array; an empty ring should not keep paying for it.
        if (_slots.Length > InitialSlots * 4) _slots = new Chunk[Math.Min(InitialSlots, _slotCapacity)];
    }

    private void EvictOldest()
    {
        // Read before the release: the page may go back to the pool with it.
        var endsLine = !_lineProtocol || LineChunks.EndsWithNewline(_slots[_head].Span);
        var c = ReleaseHead();
        _droppedBytes += c.Length;

        // The next chunk starts a line only if this one ended one.
        if (_lineProtocol)
            _headTorn = !endsLine;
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
            var newline = c.Span.IndexOf((byte)'\n');
            if (newline < 0)
            {
                ReleaseHead();
                _droppedBytes += c.Length;
                continue;
            }

            if (newline == c.Length - 1)
            {
                ReleaseHead();
                _droppedBytes += c.Length;
            }
            else
            {
                // The rest of the chunk stays where it is in its page: only the view moves.
                var cut = newline + 1;
                _slots[_head] = new Chunk(c.Page, c.Offset + cut, c.Length - cut, c.Seq);
                _bufferedBytes -= cut;
                _droppedBytes += cut;
            }
            _headTorn = false;
            return;
        }
    }

    /// <summary>
    /// The newest page of a chat (<see cref="ChatPage"/>): the sequence in front of the chunk it begins with, and the cursor for
    /// what is older. All that is held when no turn begins in it. A head an eviction cut into is not a line of the record, so the
    /// page then begins behind it.
    /// </summary>
    internal (long DeliveredThrough, string? Before) NewestPage(int bytes)
    {
        // It has said nothing yet. Its record may hold what it goes on from.
        if (_count == 0) return (-1, ChatPage.CursorOf(long.MaxValue));
        ReadOnlySpan<byte> At(int i) => _slots[(_head + i) % _slots.Length].Span;
        long held = 0;
        var start = -1;
        for (var i = _count - 1; i >= 0 && start < 0; i--)
        {
            held += At(i).Length;
            if (held >= bytes && ChatPage.StartsTurn(At(i))) start = i;
        }
        for (var i = 1; i < _count && start < 0 && _droppedBytes > 0; i++)
            if (LineChunks.EndsWithNewline(At(i - 1)) && !ChatStamp.IsStamp(At(i - 1))) start = i;
        if (_droppedBytes == 0 && _bufferedBytes - held <= ChatPage.Rest) start = 0;
        start = Math.Max(0, start);
        return (_slots[(_head + start) % _slots.Length].Seq - 1, ChatPage.CursorOf(From(start)));

        IEnumerable<string> From(int at)
        {
            for (; at < _count; at++) yield return Convert.ToBase64String(_slots[(_head + at) % _slots.Length].Span);
        }
    }

    /// <summary>Whether the newest chunk is known to end a line, so what is read next starts one.</summary>
    internal bool EndsLine => _count > 0 && LineChunks.EndsWithNewline(_slots[(_head + _count - 1) % _slots.Length].Span);

    /// <summary>
    /// Every chunk the ring holds, oldest first, with its sequence, and the counters behind them: what a live
    /// upgrade carries for a pipes process, whose ring IS its replayable transcript.
    /// </summary>
    internal RingHandover ExportForHandover()
    {
        var chunks = new List<RingChunk>(_count);
        for (var i = 0; i < _count; i++)
        {
            var c = _slots[(_head + i) % _slots.Length];
            chunks.Add(new RingChunk(c.Seq, Convert.ToBase64String(c.Span)));
        }
        return new RingHandover(_seqCounter, _droppedBytes, _announcedDroppedBytes, _headTorn, chunks);
    }

    /// <summary><see cref="ExportForHandover"/> without the chunks: what is kept elsewhere is only counted here.</summary>
    internal RingHandover CountsForNote() => new(_seqCounter, _droppedBytes, _announcedDroppedBytes, _headTorn, []);

    /// <summary>
    /// Fills an EMPTY ring with <see cref="ExportForHandover"/>'s chunks under their own sequences, so a sequence
    /// the donor sent (a frame's <c>seq</c>, a turn's <c>outputSeq</c>) names the same chunk here and the next read
    /// is numbered after them. This ring's own budget applies, as it would to the same chunks read here.
    /// </summary>
    internal void RestoreFromHandover(RingHandover state)
    {
        if (_count != 0 || _seqCounter != 0) throw new InvalidOperationException("a ring is restored only before its first chunk");
        long next = 0;
        foreach (var chunk in state.Chunks)
        {
            if (chunk.Seq < next) throw new InvalidDataException("ring chunks out of order in the handover");
            _seqCounter = chunk.Seq;
            Append(Convert.FromBase64String(chunk.Data));
            next = chunk.Seq + 1;
        }
        _seqCounter = Math.Max(next, state.NextSeq);
        _headTorn = _count == 0 ? state.HeadTorn : _headTorn;
        _droppedBytes += Math.Max(0, state.DroppedBytes);
        _announcedDroppedBytes = Math.Min(_droppedBytes, Math.Max(0, state.AnnouncedDroppedBytes));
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
        while (_count > 0) ReleaseHead();
        ReleaseTailAndShrink();
        Array.Clear(_slots);
        _bufferedBytes = 0;
        _announcedDroppedBytes = _droppedBytes;
    }

    /// <summary>Peeks the oldest chunk without removing it. The returned <paramref name="seq"/>
    /// identifies it for a later <see cref="RemoveOldest"/> after a successful send. The span is
    /// valid until the ring is next changed.</summary>
    public bool TryPeek(out ReadOnlySpan<byte> data, out long seq)
    {
        if (_count == 0) { data = default; seq = -1; return false; }
        var c = _slots[_head];
        data = c.Span;
        seq = c.Seq;
        return true;
    }

    /// <summary>
    /// Peeks the oldest chunk with a sequence GREATER than <paramref name="afterSeq"/>, without
    /// removing anything. Transcript mode's read: delivery advances a watermark instead of
    /// consuming chunks, so the ring's contents remain replayable to the next client while the
    /// current one receives each chunk exactly once.
    /// </summary>
    public bool TryPeekAfter(long afterSeq, out ReadOnlySpan<byte> data, out long seq)
        => TryPeekRun(afterSeq, maxBytes: 0, out data, out seq);

    /// <summary>
    /// Peeks the oldest chunk after <paramref name="afterSeq"/> together with the chunks that
    /// directly follow it in memory, as one span of at most <paramref name="maxBytes"/> (the first
    /// chunk is always included, whatever its size). <paramref name="lastSeq"/> is the sequence of
    /// the last chunk in the run — the watermark a confirmed send of the whole span advances to.
    /// A backlog drains as a few large notifications instead of one per read; the bytes and their
    /// order are exactly those of the chunks, which every consumer appends to one stream anyway.
    /// The span is valid until the ring is next changed.
    /// </summary>
    /// <param name="apartAt">No run holds chunks from both sides of this sequence: one that begins at or before it ends there.</param>
    public bool TryPeekRun(long afterSeq, int maxBytes, out ReadOnlySpan<byte> data, out long lastSeq, long apartAt = -1)
    {
        // Passing lines are few: the reader of the moment takes them as they come.
        (long Seq, byte[] Data) passing = (long.MaxValue, []);
        foreach (var p in _passing)
        {
            if (p.Seq <= afterSeq) continue;
            passing = p;
            break;
        }

        var index = IndexAfter(afterSeq);
        if (index >= _count || _slots[(_head + index) % _slots.Length].Seq > passing.Seq)
        {
            data = passing.Data;
            lastSeq = passing.Seq == long.MaxValue ? -1 : passing.Seq;
            return lastSeq >= 0;
        }

        var first = _slots[(_head + index) % _slots.Length];
        var length = first.Length;
        lastSeq = first.Seq;
        for (index++; maxBytes > 0 && index < _count; index++)
        {
            var next = _slots[(_head + index) % _slots.Length];
            if (!ReferenceEquals(next.Page, first.Page) || next.Offset != first.Offset + length
                || length + next.Length > maxBytes || next.Seq > passing.Seq || (first.Seq <= apartAt && next.Seq > apartAt))
                break;
            length += next.Length;
            lastSeq = next.Seq;
        }
        data = first.Page.AsSpan(first.Offset, length);
        return true;
    }

    /// <summary>How many chunks have a sequence up to <paramref name="afterSeq"/>. Sequences only rise, with gaps where lines passed.</summary>
    private int IndexAfter(long afterSeq)
    {
        int low = 0, high = _count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_slots[(_head + middle) % _slots.Length].Seq <= afterSeq) low = middle + 1;
            else high = middle;
        }
        return low;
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
        if (_slots[_head].Seq != seq) return false;
        ReleaseHead();
        return true;
    }

    /// <summary>
    /// Raw bytes dropped by overflow that have not yet been surfaced in a truncation marker.
    /// The caller sends a single <c>[beagleterm: N bytes ... dropped]</c> marker for this amount,
    /// then calls <see cref="CommitDropMarker"/> only after the send is confirmed — so a failed
    /// send does not silently lose the marker.
    /// </summary>
    public long PendingDropBytes => _droppedBytes - _announcedDroppedBytes;

    /// <summary>Marks <paramref name="bytes"/> of dropped output as announced, after the marker
    /// carrying that count was successfully delivered.</summary>
    public void CommitDropMarker(long bytes) => _announcedDroppedBytes += bytes;

    /// <summary>
    /// The single truncation marker for <paramref name="droppedBytes"/> of lost output, as the raw
    /// bytes a chunk would carry. Shared so both id-spaces surface gaps identically.
    /// </summary>
    public static byte[] BuildDropMarker(long droppedBytes) =>
        System.Text.Encoding.UTF8.GetBytes(
            $"\r\n[beagleterm: {droppedBytes} bytes of detached output dropped]\r\n");

    /// <summary><see cref="BuildDropMarker"/> base64-encoded, the form it takes on the wire.</summary>
    public static string BuildDropMarkerData(long droppedBytes) =>
        Convert.ToBase64String(BuildDropMarker(droppedBytes));
}

/// <summary>
/// Line boundaries in a line protocol held as chunks — a pipes process's JSONL, raw in the ring
/// and base64 per line in its transcript file. Both drop their oldest chunks to stay bounded, and
/// a chunk boundary is wherever a read happened to end, so whatever is dropped from the front must
/// take the rest of its last line with it. The terminator is LF: it is what the consumer splits on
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

    /// <summary>True when a raw chunk's last byte is a newline (or it is empty: nothing is known).</summary>
    internal static bool EndsWithNewline(ReadOnlySpan<byte> raw) =>
        raw.IsEmpty || raw[^1] == (byte)'\n';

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
    /// Splits a base64 chunk (a transcript line) after its first newline. <paramref name="rest"/>
    /// is what follows, re-encoded. An undecodable chunk is reported as <see cref="Cut.Whole"/>
    /// with nothing kept from it — it ends the cut rather than extending it over chunks that may be
    /// intact.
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

/// <summary>One ring chunk as a live upgrade carries it: its sequence and its bytes (base64).</summary>
internal sealed record RingChunk(long Seq, string Data);

/// <summary>A <see cref="DetachOutputRing"/> as a live upgrade carries it (<see cref="DetachOutputRing.ExportForHandover"/>).</summary>
internal sealed record RingHandover(long NextSeq, long DroppedBytes, long AnnouncedDroppedBytes, bool HeadTorn, List<RingChunk> Chunks)
{
    /// <summary>
    /// What the user said while the program was in the middle of a line (<see cref="PtyOutputPump.AppendOwnLine"/>), base64: it goes
    /// into the record behind that line, whose end the next server reads.
    /// </summary>
    public List<string>? OwnLines { get; init; }
}
