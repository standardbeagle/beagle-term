using BeagleTerm.Utilities;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The rich rows of one <c>sm.exec</c>, sent as <c>sm.objects</c> (<see cref="ObjectRowFrames"/>: the rows, with the
/// column and action lists they share sent once) — up to <see cref="MaxRows"/> rows or <see cref="MaxBytes"/> of
/// row JSON per frame, never held longer than <see cref="MaxDelay"/> — instead of one <c>sm.object</c> frame per row.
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
/// <c>bctl</c>, a test — gets <c>sm.object</c> per row as it always has.
/// </para>
/// </summary>
internal sealed class ObjectRowBatch : IDisposable
{
    internal const int MaxRows = 256;
    internal const long MaxBytes = 256 * 1024;
    internal static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(16);

    private readonly SmExecutionRecord _record;
    private readonly Action<string> _send;
    private readonly string _sessionId;
    private readonly string _executionId;
    private readonly ObjectRowFrames.Builder _rows = new();
    private readonly ITimer _timer;
    private readonly TimeSpan _maxDelay;
    private bool _armed;

    /// <param name="send">Starts sending one <c>sm.objects</c> notification (never awaits it); called under the report lock.</param>
    /// <param name="maxDelay">How long a row may wait for company (tests pass <see cref="Timeout.InfiniteTimeSpan"/> to
    /// count frames without a timer racing a loaded machine).</param>
    public ObjectRowBatch(SmExecutionRecord record, string sessionId, string executionId, Action<string> send,
        TimeSpan? maxDelay = null, TimeProvider? time = null)
    {
        _maxDelay = maxDelay ?? MaxDelay;
        _record = record;
        _sessionId = sessionId;
        _executionId = executionId;
        _send = send;
        var clock = time ?? TimeProvider.System;
        _timer = clock.CreateTimer(CallbackGuard.ForTimer("object row batch flush", m => ServerLog.Log(m), () => _record.TryReport(this, static b => b.FlushLocked()), clock),
            null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Rows sent so far, in frames (tests).</summary>
    internal int FramesSent { get; private set; }

    /// <summary>Adds one row. Under the report lock.</summary>
    public void AddLocked(ObjectData row)
    {
        _rows.Add(row);
        if (_rows.Count >= MaxRows || _rows.Bytes >= MaxBytes)
        {
            FlushLocked();
            return;
        }
        if (_armed || _maxDelay == Timeout.InfiniteTimeSpan) return;
        _armed = true;
        try { _timer.Change(_maxDelay, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { /* the execution is over; the settlement flushed */ }
    }

    /// <summary>Sends what is held, if anything. Under the report lock.</summary>
    public void FlushLocked()
    {
        _armed = false;
        if (_rows.Count == 0) return;
        var frame = _rows.Build(_sessionId, _executionId);
        FramesSent++;
        _send(frame);
    }

    public void Dispose() => _timer.Dispose();
}
