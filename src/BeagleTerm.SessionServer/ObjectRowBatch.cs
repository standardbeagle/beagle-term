namespace BeagleTerm.SessionServer;

/// <summary>
/// The rich rows of one <c>sm.exec</c>, sent as <c>sm.objects { sessionId, executionId, data: [...] }</c> — up to
/// <see cref="MaxRows"/> per frame, never held longer than <see cref="MaxDelay"/> — instead of one <c>sm.object</c>
/// frame per row.
/// <para>
/// Why: <c>ls</c> of a 10,000-entry directory was 10,000 frames on every hop (daemon write lock and syscall, bridge
/// read loop and parse, the GUI's re-frame, the WebSocket's bounded queue of 2,048 frames, the page's JSON parse and
/// handler), each carrying the same envelope.
/// </para>
/// <para>
/// Ordering: every method runs under the execution's report lock (<see cref="SmExecutionRecord.TryReport{TState}"/>
/// / <see cref="SmExecutionRecord.TrySettle"/>), and a caller reporting anything else about the execution — text,
/// an error, a terminal, the completion — calls <see cref="FlushLocked"/> first, so rows never move relative to the
/// execution's other output. The timer flushes through <c>TryReport</c> too, so a batch can never follow the
/// settlement. The transcript is untouched: each row is still its own console entry (<c>sm.getHistory</c> replays
/// rows exactly as before).
/// </para>
/// <para>
/// Opt-in per execution (<c>sm.exec { objectBatches: true }</c>): a client that does not ask — an older GUI,
/// <c>beaglectl</c>, a test — gets <c>sm.object</c> per row as it always has.
/// </para>
/// </summary>
internal sealed class ObjectRowBatch : IDisposable
{
    internal const int MaxRows = 256;
    internal static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(16);

    private readonly SmExecutionRecord _record;
    private readonly Action<object[]> _send;
    private readonly List<object> _rows = new();
    private readonly Timer _timer;
    private bool _armed;

    /// <param name="send">Starts sending one batch (never awaits it); called under the report lock.</param>
    public ObjectRowBatch(SmExecutionRecord record, Action<object[]> send)
    {
        _record = record;
        _send = send;
        _timer = new Timer(static state =>
        {
            var batch = (ObjectRowBatch)state!;
            batch._record.TryReport(batch, static b => b.FlushLocked());
        }, this, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Rows sent so far, in frames (tests).</summary>
    internal int FramesSent { get; private set; }

    /// <summary>Adds one row. Under the report lock.</summary>
    public void AddLocked(object row)
    {
        _rows.Add(row);
        if (_rows.Count >= MaxRows)
        {
            FlushLocked();
            return;
        }
        if (_armed) return;
        _armed = true;
        try { _timer.Change(MaxDelay, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { /* the execution is over; the settlement flushed */ }
    }

    /// <summary>Sends what is held, if anything. Under the report lock.</summary>
    public void FlushLocked()
    {
        _armed = false;
        if (_rows.Count == 0) return;
        var rows = _rows.ToArray();
        _rows.Clear();
        FramesSent++;
        _send(rows);
    }

    public void Dispose() => _timer.Dispose();
}
