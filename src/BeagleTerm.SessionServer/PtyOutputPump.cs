namespace BeagleTerm.SessionServer;

/// <summary>
/// The output half of a daemon-owned PTY: the ring, the server-side screen, who is attached, and
/// the one state machine that decides what reaches them and in what order. Both PTY id-spaces —
/// <see cref="ManagedSession"/> (<c>session.*</c>) and <see cref="ManagedProcess"/>
/// (<c>process.*</c>) — own one of these.
///
/// <para>
/// It used to be written out twice, once per id-space, and the copies drifted: only the
/// <c>process.*</c> copy had forwarding (background/foreground), the pipes transcript epoch and
/// the drop-marker suppression; the attach paint was ordered against the live drain in one copy
/// first and fixed in the other later; the pipes claim held nothing while the screen claim held
/// everything. One contract, one mechanism — the differences between the two id-spaces are the
/// options here, not a second copy.
/// </para>
///
/// <para><b>Modes.</b></para>
/// <list type="bullet">
/// <item><b>Screen</b> (a terminal): every chunk feeds a <see cref="PtyScreen"/>; a resume PAINTS
/// that screen and drops the ring through the snapshot's watermark; the ring is a hand-off buffer
/// and the fallback; delivered chunks are removed; an overflow is announced in-stream with a
/// truncation marker.</item>
/// <item><b>Pipes</b> (a line protocol, <c>/claude</c>): no screen — the ring is the retained
/// transcript and the mechanism. Delivery advances a watermark instead of removing; every claim
/// resets it and bumps an epoch, so the new reader is replayed from the top; no marker is ever
/// written into the protocol stream.</item>
/// </list>
///
/// <para><b>Reply-gated replay.</b> A claim (<see cref="TryClaim"/> with <c>holdForPaint</c>)
/// holds ALL delivery until <see cref="ResumeAsync"/> runs. The attach handlers write their reply
/// between the two, so nothing — no paint, no transcript replay, no live chunk — can reach the
/// client before the reply that tells it which id the output belongs to. A caller that claims
/// with the hold must call <see cref="ResumeAsync"/>, in a <c>finally</c>, or the output stalls.
/// </para>
///
/// <para><b>Ordering.</b> Every chunk goes through the ring (under <c>_lock</c>, with the screen
/// fed from the same chunk) and is then drained; the drain and the resume paint both run under
/// <c>_deliverGate</c>, so buffered output precedes live output with no gap and no duplicate. No
/// await is ever held across <c>_lock</c>. A send into a dead transport releases the client and
/// keeps the unsent tail for the next attach (the VPN-blip contract).</para>
/// </summary>
internal sealed class PtyOutputPump
{
    private readonly object _lock = new();
    private readonly DetachOutputRing _ring;
    private readonly PtyScreen _screen;
    private readonly bool _hasScreen;
    private readonly string _label;
    private readonly Func<string, string> _serializeOutput;

    // Serializes the two deliverers (the resume paint/replay, and the post-append drain).
    // Dropped, never disposed: disposing a SemaphoreSlim abandons its queued async waiters (an
    // attach parked behind an in-flight drain never returned and heartbeated $/progress forever).
    // A semaphore whose wait handle was never touched owns nothing unmanaged.
    private readonly SemaphoreSlim _deliverGate = new(1, 1);

    private volatile ServerClient? _client;
    private bool _forwarding = true;
    // Set by a claim that holds for its paint; cleared once the resume has run. While set the
    // drain holds everything: a paint is only correct if the client has seen nothing yet, and a
    // replay must not overtake the attach reply. Guarded by _lock.
    private bool _paintPending;
    // Pipes only: the highest ring seq confirmed sent to the CURRENT claim's reader, and the claim
    // it belongs to (a send in flight across a claim must not move the new claim's watermark).
    private long _deliveredThroughSeq = -1;
    private long _claimEpoch;

    // UTC ticks of the last chunk read, 0 before any. A plain timestamp write per chunk: classification
    // reads it on a poll, never on the read path (the throughput comment on Append is why).
    private long _lastOutputTicks;

    /// <summary>When output last arrived, or null if the program has not written anything yet.</summary>
    public DateTime? LastOutputAt =>
        Interlocked.Read(ref _lastOutputTicks) is var t and > 0 ? new DateTime(t, DateTimeKind.Utc) : null;

    /// <param name="label">"Session id" / "Process id" — names the PTY in the daemon log.</param>
    /// <param name="hasScreen">Screen mode (a terminal) or pipes mode (a line protocol).</param>
    /// <param name="serializeOutput">Builds the output notification for one base64 chunk.</param>
    public PtyOutputPump(string label, bool hasScreen, int cols, int rows,
        long ringMaxBytes, int ringMaxChunks, Func<string, string> serializeOutput)
    {
        _label = label;
        _hasScreen = hasScreen;
        _serializeOutput = serializeOutput;
        // A pipe's ring is replayed from its head, so the head is kept on a line boundary.
        _ring = new DetachOutputRing(ringMaxBytes, ringMaxChunks, lineProtocol: !hasScreen);
        _screen = new PtyScreen(label, cols, rows);
    }

    public bool HasScreen => _hasScreen;

    /// <summary>See <see cref="PtyScreen.OscObserver"/>. Screen mode only: a pipe has no terminal to write OSC to.</summary>
    public Action<string>? OscObserver
    {
        get => _screen.OscObserver;
        set => _screen.OscObserver = value;
    }

    /// <summary>Id of the attached client, or null.</summary>
    public string? AttachedClientId { get { lock (_lock) return _client?.Id; } }

    public bool HasClient => _client is not null;

    public long BufferedBytes { get { lock (_lock) return _ring.BufferedBytes; } }

    public int BufferedChunkCount { get { lock (_lock) return _ring.Count; } }

    public long DroppedBytes { get { lock (_lock) return _ring.DroppedBytes; } }

    /// <summary>Exposed for the dispose-does-not-strand-a-waiter test only.</summary>
    internal SemaphoreSlim DeliverGateForTest => _deliverGate;

    /// <summary>
    /// Binds the first holder of a brand-new PTY, with nothing to paint and nothing held. Null
    /// starts with nobody attached (output buffers until someone claims it).
    /// </summary>
    public void BindInitial(ServerClient? client)
    {
        lock (_lock) _client = client;
    }

    /// <summary>
    /// Makes <paramref name="client"/> the holder. Refused when a live, healthy client other than
    /// it holds the PTY and <paramref name="takeover"/> does not NAME that holder (see
    /// <see cref="AttachTakeover"/>); a null holder, or one that is no longer a live holder
    /// (<see cref="ServerClient.IsLiveHolder"/> — its read loop has ended), is taken over, and the client that
    /// already holds it may always re-claim.
    /// </summary>
    /// <param name="holdForPaint">
    /// Hold all delivery until <see cref="ResumeAsync"/> (reply-gated replay — see the class
    /// remarks). False only when nothing is to be painted or replayed (a brand-new PTY).
    /// </param>
    /// <param name="admit">
    /// The owner's own condition and bookkeeping, run under the pump's lock after the holder check
    /// and before anything changes; returning false refuses the claim. A process's state
    /// transition goes here, so a refused transition leaves the holder untouched.
    /// </param>
    /// <param name="displaced">The live holder the takeover displaced, for the caller to notify.</param>
    public bool TryClaim(ServerClient client, string? takeover, bool holdForPaint, Func<bool>? admit,
        out ServerClient? displaced)
    {
        displaced = null;
        lock (_lock)
        {
            var holder = _client;
            if (holder is not null && holder.IsLiveHolder && !ReferenceEquals(holder, client))
            {
                if (takeover is null || !string.Equals(takeover, holder.Id, StringComparison.Ordinal))
                    return false; // someone live holds it, and the caller did not name them
                displaced = holder;
            }

            if (admit is not null && !admit())
            {
                displaced = null;
                return false;
            }

            // A pipes claim replays the transcript from the top — for EVERY claim, including the
            // client that already holds it. The ServerClient is the GUI backend's bridge, a
            // multiplexer whose identity survives a page reload, so "same client" cannot mean
            // "same reader". Duplication is prevented by who claims (only a fresh, empty panel
            // sends process.attach for a pipe), not by identity.
            if (!_hasScreen)
            {
                _deliveredThroughSeq = -1;
                _claimEpoch++; // a send already in flight belongs to the previous claim
            }

            _client = client;
            _forwarding = true;
            _paintPending = holdForPaint;
        }
        return true;
    }

    /// <summary>Releases whoever holds it (detach).</summary>
    public void Release()
    {
        lock (_lock)
        {
            _client = null;
            _forwarding = false;
            _paintPending = false; // a hold with no holder is a stall waiting to confuse someone
        }
    }

    /// <summary>
    /// Releases <paramref name="client"/>'s hold iff it is still the holder. Disconnect cleanup
    /// runs after the socket dies and a reconnecting client can claim in between; an unconditional
    /// release would then tear down the FRESH attachment.
    /// </summary>
    public bool ReleaseIf(ServerClient client) => ReleaseIf(holder => ReferenceEquals(holder, client));

    /// <inheritdoc cref="ReleaseIf(ServerClient)"/>
    public bool ReleaseIf(string clientId) => ReleaseIf(holder => holder.Id == clientId);

    private bool ReleaseIf(Func<ServerClient, bool> isHolder)
    {
        lock (_lock)
        {
            if (_client is not { } holder || !isHolder(holder)) return false;
            _client = null;
            _forwarding = false;
            _paintPending = false;
            return true;
        }
    }

    /// <summary>Stops delivering (background): output buffers, the holder is kept.</summary>
    public void PauseForwarding()
    {
        lock (_lock)
        {
            _forwarding = false;
            _paintPending = false;
        }
    }

    /// <summary>
    /// Resumes delivering to the holder (foreground) and brings it up to date the way an attach
    /// does. Forwarding is resumed BEFORE the resume runs: it is the serialization point, so a
    /// chunk appended meanwhile is picked up by the same pass instead of being stranded.
    /// </summary>
    public Task ResumeForwardingAsync()
    {
        lock (_lock)
        {
            _forwarding = true;
            _paintPending = _hasScreen && _client is not null;
        }
        return ResumeAsync();
    }

    /// <summary>
    /// Brings the holder up to date and releases the claim's hold. Screen mode paints the current
    /// screen and drops the ring through what the snapshot covers; then (both modes) the ring is
    /// drained — for a pipe, from the claim's watermark, i.e. from the top. If no snapshot can be
    /// produced or sent, nothing is dropped and the drain is the fallback, so a serializer fault
    /// degrades to a replay rather than an empty terminal.
    /// </summary>
    public async Task ResumeAsync()
    {
        // Under the SAME gate the drain uses: a paint not ordered against the drain can land
        // behind live output it was meant to precede — a duplicate and a reordering at once.
        await _deliverGate.WaitAsync();
        try
        {
            ServerClient? client = null;
            string? snapshot = null;
            long watermark = -1;
            if (_hasScreen)
            {
                lock (_lock)
                {
                    client = _client;
                    snapshot = client is null ? null : _screen.TrySerialize();
                    // Captured with the snapshot, under the lock that also guards Append and the
                    // screen feed: it names exactly the chunks this snapshot reflects.
                    watermark = _ring.NewestSeq;
                }
            }

            if (client is not null && snapshot is not null && await TrySendAsync(client, snapshot))
            {
                // Only what the snapshot covers: chunks appended DURING the send are on neither
                // the painted screen nor anywhere else if the whole ring is cleared.
                lock (_lock) _ring.DropThrough(watermark);
            }
        }
        finally
        {
            // Cleared whether or not the paint landed: on failure the ring still holds everything
            // and the drain below delivers it; a hold left set would stall the PTY for good.
            lock (_lock) _paintPending = false;
            _deliverGate.Release();
        }

        // Outside the gate (the drain takes it itself), unconditionally: whatever arrived during
        // the paint, or everything if the paint failed, goes out after it.
        await DeliverAsync();
    }

    /// <summary>
    /// Takes one chunk read from the PTY into the ring (and the screen, in screen mode) under one
    /// lock, so the two can never disagree about what has been seen. Returns it as the base64 the
    /// ring holds. Call <see cref="DeliverAsync"/> after it.
    /// </summary>
    public string Append(byte[] buffer, int count)
    {
        var data = Convert.ToBase64String(buffer, 0, count);
        lock (_lock)
        {
            _ring.Append(data, count);
            // A pipe has no screen to keep: running JSONL through a terminal emulator builds a
            // wrapped, unusable "screen" that a resume would refuse to serve anyway.
            //
            // The feed stays here, under the lock and on the read loop, on purpose. A resume's
            // snapshot must reflect exactly the chunks through the watermark it drops, and feeding
            // in step with the ring is what makes that true by construction; moving emulation off
            // the read loop would need a feed-before-snapshot drain and the same for resize. It was
            // made fast instead (PtyScreenThroughputProbe, Release, 120x40: 4-12 MB/s before the
            // emulator's bulk ASCII path, ~40-90 MB/s after). If live throughput is ever capped here
            // again, measure the delivery path beside it before decoupling — the snapshot contract
            // is the cost of doing so.
            if (_hasScreen) _screen.Feed(buffer.AsSpan(0, count));
        }
        // Stamped AFTER the feed: the activity classifier caches its screen read against this value,
        // so a stamp that led the feed let a poll in between pair the new time with the old screen
        // and keep that wrong verdict until the next chunk.
        Interlocked.Exchange(ref _lastOutputTicks, DateTime.UtcNow.Ticks);
        return data;
    }

    /// <summary>
    /// The end of what the screen shows as plain text, or null for a pipe (which has no screen) or
    /// when it cannot be produced. Takes the lock the feed holds, so it never sees a half-applied chunk.
    /// </summary>
    public string? TryScreenTail(int maxLines, int maxChars)
    {
        if (!_hasScreen) return null;
        lock (_lock) return _screen.TryTailText(maxLines, maxChars);
    }

    /// <summary>The visible screen with its geometry, or null for a pipe / when it cannot be produced.</summary>
    public (int Cols, int Rows, string[] Lines)? TryScreenViewport()
    {
        if (!_hasScreen) return null;
        lock (_lock) return _screen.TryViewportText();
    }

    /// <summary>Keeps the screen at the PTY's geometry, or a snapshot is laid out for the wrong width.</summary>
    public void ResizeScreen(int cols, int rows)
    {
        lock (_lock) _screen.Resize(cols, rows);
    }

    /// <summary>
    /// Drains the ring to the holder. A no-op while nobody holds it, while forwarding is paused,
    /// and while a claim's hold is pending. A chunk counts as delivered only once its send is
    /// confirmed, so a send into a dead transport keeps the tail for the next attach.
    /// </summary>
    public async Task DeliverAsync()
    {
        await _deliverGate.WaitAsync();
        try
        {
            while (true)
            {
                ServerClient client;
                long droppedBytes;
                long unannouncedPipeBytes = 0;
                long claimEpoch;
                bool hasChunk;
                string data = "";
                long seq = -1;
                lock (_lock)
                {
                    if (!_forwarding || _client is not { } attached)
                        return; // detached, backgrounded or never attached: the ring keeps it
                    if (_paintPending)
                        return; // claimed but not yet resumed: the paint / reply must land first
                    client = attached;
                    claimEpoch = _claimEpoch;

                    // A truncation marker goes first, where the gap occurred. Only PEEKED here and
                    // committed after a confirmed send, so a failed send does not swallow it.
                    droppedBytes = _ring.PendingDropBytes;
                    // Screen mode only: a pipe's bytes are its line protocol, and a human-readable
                    // marker spliced into them is a corrupt line in someone's JSONL. Settle the
                    // counter so it does not accumulate, and say so in the daemon log instead.
                    if (!_hasScreen && droppedBytes > 0)
                    {
                        _ring.CommitDropMarker(droppedBytes);
                        unannouncedPipeBytes = droppedBytes;
                        droppedBytes = 0;
                    }
                    // Screen mode consumes the ring; pipes mode reads past a watermark and keeps it.
                    hasChunk = droppedBytes == 0 && (_hasScreen
                        ? _ring.TryPeek(out data, out seq)
                        : _ring.TryPeekAfter(_deliveredThroughSeq, out data, out seq));
                    if (droppedBytes == 0 && !hasChunk && unannouncedPipeBytes == 0)
                        return; // fully drained
                }

                if (unannouncedPipeBytes > 0)
                {
                    ServerLog.Log($"{_label}: pipes ring evicted {unannouncedPipeBytes} bytes; " +
                        "no marker is written into a protocol stream");
                    if (!hasChunk) return;
                }

                if (droppedBytes > 0)
                {
                    if (!await TrySendAsync(client, DetachOutputRing.BuildDropMarkerData(droppedBytes)))
                        return; // not committed — retried on the next attach
                    lock (_lock) _ring.CommitDropMarker(droppedBytes);
                    continue; // the marker does not consume a chunk
                }

                if (!await TrySendAsync(client, data))
                    return; // write failed: the chunk stays, replayed on the next attach
                lock (_lock)
                {
                    if (_hasScreen)
                        _ring.RemoveOldest(seq);
                    else if (claimEpoch == _claimEpoch && seq > _deliveredThroughSeq)
                        _deliveredThroughSeq = seq;
                }
            }
        }
        finally
        {
            _deliverGate.Release();
        }
    }

    /// <summary>
    /// Sends one output notification. A dead transport (the VPN blip this buffer exists for)
    /// releases the client so the unsent chunk is retained and replayed on reattach, rather than
    /// consumed and lost. False when the send failed.
    /// </summary>
    private async Task<bool> TrySendAsync(ServerClient client, string data)
    {
        try
        {
            await client.WriteLineAsync(_serializeOutput(data), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Defensive: WriteLineAsync swallows transport errors today, but don't rely on it.
            ServerLog.Log($"{_label} output delivery threw: {ex.Message}");
        }

        // WriteLineAsync marks the client faulted (and returns) on a dead transport.
        if (client.IsFaulted)
        {
            lock (_lock)
            {
                if (ReferenceEquals(_client, client))
                {
                    _client = null;
                    _forwarding = false;
                }
            }
            ServerLog.Log($"{_label} output delivery failed (client faulted), retained for replay on reattach");
            return false;
        }

        return true;
    }
}
