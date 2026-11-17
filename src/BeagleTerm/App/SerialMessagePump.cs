using System.Threading.Channels;

namespace BeagleTerm.App;

/// <summary>
/// One ordered queue, drained by one background task in batches. <see cref="Post"/> never blocks
/// and never runs the delivery on the caller's thread.
///
/// <see cref="PhotinoTransport"/> uses two: one so inbound messages are handled off the window's
/// UI thread, and one so outbound sends never wait on it. See that class for why both matter.
/// </summary>
internal sealed class SerialMessagePump : IDisposable
{
    /// <summary>
    /// The most messages held undelivered. The queue was unbounded, and the outbound delivery runs
    /// on the window's UI thread: a UI thread that stopped draining (a wedged WebView, a modal
    /// dialog held open) let every PTY chunk, heartbeat and notification queue for as long as it
    /// lasted. Past the cap a message is refused, never waited for — a sender parked on a full
    /// queue would be a PTY read loop or the dispatcher's own thread, and the UI thread it waits
    /// for may be waiting on it. The same trade <c>WebSocketTransport</c> makes with its bounded
    /// outbound channel.
    /// </summary>
    internal const int DefaultMaxQueued = 65_536;

    /// <summary>
    /// The most characters held undelivered (16M chars, 32 MB of UTF-16). The count cap alone
    /// let a wedged UI thread hold 65,536 PTY-chunk frames of ~11 KB each — about 730 MB — before
    /// it refused anything. Once the characters ALREADY queued reach this budget a post is refused
    /// exactly as past the count cap (counted in <see cref="Dropped"/>, logged once per episode).
    /// It is the backlog that is judged, not the newcomer: a single legitimate frame larger than
    /// the budget (a <c>file:read</c> result near the 50 MB cap, ~67M chars of base64) behind a
    /// few queued PTY chunks must still go through, and is refused only when the queue is already
    /// backed up by a budget's worth. The worst case is therefore the budget plus one message.
    /// </summary>
    internal const long DefaultMaxQueuedChars = 16L * 1024 * 1024;

    private readonly Channel<string> _queue;
    private readonly Action<IReadOnlyList<string>> _deliver;
    private readonly int _maxBatch;
    private readonly long _maxBatchChars;
    private readonly long _maxQueuedChars;
    private readonly string _name;
    private readonly string? _lossNotice;
    private long _dropped;
    private long _queuedChars;
    private int _overflowing;
    private int _lostSinceNotice;

    /// <param name="deliver">Called with each batch, in order, on the pump's task. Never concurrently.</param>
    /// <param name="maxBatch">Upper bound on one batch, so one delivery cannot hold its thread for a whole backlog.</param>
    /// <param name="maxBatchChars">
    /// Upper bound on one batch's characters: a batch stops growing once it reaches this, so it
    /// holds at most this plus one message (always at least one, however large). The outbound
    /// delivery runs on the window's UI thread, and 256 messages of a transcript replay can be
    /// megabytes — one turn of the UI thread that long is a window that does not answer input.
    /// Unbounded when not given.
    /// </param>
    /// <param name="maxQueued">Upper bound on undelivered messages; a post beyond it is refused.</param>
    /// <param name="maxQueuedChars">Upper bound on undelivered characters; see <see cref="DefaultMaxQueuedChars"/>.</param>
    /// <param name="lossNotice">
    /// Delivered once after a refusal, as soon as the backlog has drained — so after everything
    /// queued before it. A refused message is gone, and the receiver cannot see the gap on its own:
    /// a reply it is waiting for, a completion, a slice of a terminal stream. The notice is how it
    /// learns that it must rebuild its state. Null: refusals are only counted.
    /// </param>
    public SerialMessagePump(string name, Action<IReadOnlyList<string>> deliver, int maxBatch = 256,
        int maxQueued = DefaultMaxQueued, long maxQueuedChars = DefaultMaxQueuedChars, string? lossNotice = null,
        long maxBatchChars = long.MaxValue)
    {
        _name = name;
        _deliver = deliver;
        _lossNotice = lossNotice;
        _maxBatch = Math.Max(1, maxBatch);
        _maxBatchChars = Math.Max(1, maxBatchChars);
        _maxQueuedChars = Math.Max(1, maxQueuedChars);
        // Wait mode + TryWrite: a full queue makes TryWrite return false instead of blocking or
        // silently discarding an older message (DropOldest would reorder what the frontend sees).
        _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(Math.Max(1, maxQueued))
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        Completion = Task.Run(DrainAsync);
    }

    /// <summary>Ends when the pump is disposed and everything posted before that has been delivered.</summary>
    public Task Completion { get; }

    /// <summary>Messages queued and not yet delivered (diagnostics).</summary>
    public int Pending => _queue.Reader.Count;

    /// <summary>Messages refused because the queue was full (by count or by characters).</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Characters queued and not yet delivered (diagnostics).</summary>
    public long PendingChars => Interlocked.Read(ref _queuedChars);

    /// <summary>
    /// Queues a message. False after <see cref="Dispose"/>, or when the queue already holds its
    /// cap of undelivered messages or characters (counted in <see cref="Dropped"/>).
    /// </summary>
    public bool Post(string message)
    {
        if (_queue.Reader.Completion.IsCompleted || IsDisposed) return false;

        // Reserve the characters first, so concurrent posters judge one shared backlog. Refused
        // only if what was queued BEFORE this message had reached the budget (see
        // DefaultMaxQueuedChars).
        var length = message.Length;
        var before = Interlocked.Add(ref _queuedChars, length) - length;
        if (before >= _maxQueuedChars)
        {
            Interlocked.Add(ref _queuedChars, -length);
            return Refuse("characters");
        }

        if (_queue.Writer.TryWrite(message))
        {
            // One log line per overflow episode, not one per refused message.
            if (Volatile.Read(ref _overflowing) == 1 && Interlocked.Exchange(ref _overflowing, 0) == 1)
                DiagnosticLog.Log($"[{_name}] queue accepting again; {Dropped} message(s) dropped so far");
            return true;
        }

        Interlocked.Add(ref _queuedChars, -length);
        if (_queue.Reader.Completion.IsCompleted || IsDisposed) return false;
        return Refuse("messages");
    }

    private bool Refuse(string limit)
    {
        Interlocked.Increment(ref _dropped);
        Volatile.Write(ref _lostSinceNotice, 1);
        if (Interlocked.Exchange(ref _overflowing, 1) == 0)
            DiagnosticLog.Log($"[{_name}] queue full by {limit} ({_queue.Reader.Count} undelivered, {PendingChars} chars); dropping messages until it drains");
        return false;
    }

    private volatile bool _disposed;
    private bool IsDisposed => _disposed;

    private async Task DrainAsync()
    {
        var batch = new List<string>(_maxBatch);
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear();
            long batchChars = 0;
            while (batch.Count < _maxBatch && batchChars < _maxBatchChars && _queue.Reader.TryRead(out var message))
            {
                batch.Add(message);
                batchChars += message.Length;
                Interlocked.Add(ref _queuedChars, -message.Length);
            }
            try
            {
                _deliver(batch);
            }
            catch (Exception ex)
            {
                // A failed delivery must not end the pump: every later message would be lost.
                DiagnosticLog.Log($"[{_name}] delivery of {batch.Count} message(s) failed: {ex}");
            }

            // Drained after a loss: tell the receiver now, behind everything that was queued. A
            // refusal racing this check sets the flag again with a message still queued, so the
            // next pass announces it.
            if (_lossNotice is not null && _queue.Reader.Count == 0
                && Volatile.Read(ref _lostSinceNotice) == 1 && Interlocked.Exchange(ref _lostSinceNotice, 0) == 1)
            {
                DiagnosticLog.Log($"[{_name}] backlog drained after dropping messages; sending the loss notice");
                try { _deliver([_lossNotice]); }
                catch (Exception ex) { DiagnosticLog.Log($"[{_name}] loss notice failed: {ex}"); }
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _queue.Writer.TryComplete();
    }
}
