namespace BeagleTerm.SessionServer.RunspaceHost;

/// <summary>
/// The host's execution stream (docs/design/live-upgrade.md §11.3): every event gets the next
/// <c>seq</c>, and the most recent ones are kept, up to <see cref="MaxBytes"/> of serialized JSON, so a
/// client that comes back (an adopter, a donor taking back, a daemon that lost its pipe) resumes from
/// the last <c>seq</c> it applied with nothing lost and nothing twice. The PTY host's offset rule,
/// for events.
///
/// <para>The writer to a client reads from here by cursor rather than through a queue of its own, so
/// a client that cannot keep up costs this ring and nothing more: what it falls behind on becomes one
/// <c>gap</c>, never an unbounded backlog in the host.</para>
/// </summary>
internal sealed class RunspaceEventRing
{
    /// <summary>The bound on what is retained.</summary>
    public const long DefaultMaxBytes = 8L * 1024 * 1024;

    private readonly object _lock = new();
    private readonly Queue<(long Seq, byte[] Frame)> _events = new();
    private long _bytes;
    private long _nextSeq = 1;
    private TaskCompletionSource _appended = NewSignal();

    public RunspaceEventRing(long maxBytes = DefaultMaxBytes) => MaxBytes = Math.Max(1, maxBytes);

    public long MaxBytes { get; }

    /// <summary>The seq the next event will get.</summary>
    public long NextSeq { get { lock (_lock) return _nextSeq; } }

    /// <summary>The oldest seq still retained (equal to <see cref="NextSeq"/> when nothing is).</summary>
    public long FirstSeq { get { lock (_lock) return _events.Count == 0 ? _nextSeq : _events.Peek().Seq; } }

    /// <summary>Retained bytes (tests and diagnostics).</summary>
    public long Bytes { get { lock (_lock) return _bytes; } }

    /// <summary>
    /// Appends one event. <paramref name="frame"/> is built from the seq it is given: the seq is in the
    /// frame, so it is assigned and the frame made under the same lock, and two appends can never put
    /// their frames in the opposite order to their numbers.
    /// </summary>
    public long Append(Func<long, byte[]> frame)
    {
        TaskCompletionSource signal;
        long seq;
        lock (_lock)
        {
            seq = _nextSeq++;
            var bytes = frame(seq);
            _events.Enqueue((seq, bytes));
            _bytes += bytes.Length;
            // Keep the newest event even when it alone is over the bound: a reader must be able to get it.
            while (_bytes > MaxBytes && _events.Count > 1)
                _bytes -= _events.Dequeue().Frame.Length;
            signal = _appended;
            _appended = NewSignal();
        }
        signal.TrySetResult();
        return seq;
    }

    /// <summary>
    /// The frames from <paramref name="from"/> on, at most <paramref name="max"/> of them, and the seq
    /// to read from next. <c>Lost</c> is the range [from, first retained) that aged out — non-empty only
    /// when the reader fell behind the bound.
    /// </summary>
    public (List<byte[]> Frames, long Next, (long From, long To)? Lost) Read(long from, int max = 256)
    {
        lock (_lock)
        {
            var frames = new List<byte[]>();
            var first = _events.Count == 0 ? _nextSeq : _events.Peek().Seq;
            (long, long)? lost = from < first ? (from, first) : null;
            var next = Math.Max(from, first);
            foreach (var (seq, frame) in _events)
            {
                if (seq < next) continue;
                if (frames.Count >= max) break;
                frames.Add(frame);
                next = seq + 1;
            }
            return (frames, next, lost);
        }
    }

    /// <summary>Completes when an event is appended after this call (or at once if one already is past <paramref name="from"/>).</summary>
    public Task WaitAsync(long from, CancellationToken ct)
    {
        lock (_lock)
        {
            if (from < _nextSeq) return Task.CompletedTask;
            return _appended.Task.WaitAsync(ct);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
