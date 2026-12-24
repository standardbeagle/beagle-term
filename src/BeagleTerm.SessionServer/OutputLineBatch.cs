using BeagleTerm.Utilities;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The text of one <c>sm.exec</c>, sent as <c>sm.outputs { sessionId, executionId, outputs: [OutputBlock…] }</c> —
/// up to <see cref="MaxLines"/> lines or <see cref="MaxChars"/> characters per frame, never held longer than
/// <see cref="MaxDelay"/> — instead of one <c>sm.output</c> frame per line. The text twin of <see cref="ObjectRowBatch"/>,
/// for the same reason: <c>1..10000 | % { "line $_" }</c> was 10,000 frames on every hop, each with the same envelope.
/// <para>
/// Ordering is ObjectRowBatch's: every method runs under the execution's report lock, and anything else reported about
/// the execution flushes what is held first (<see cref="SmExecutionRecord.FlushHeldLocked"/>), so lines never move
/// relative to rows, errors, a terminal or the completion. The transcript is untouched: each line is still its own
/// console entry.
/// </para>
/// <para>Opt-in per execution (<c>sm.exec { outputBatches: true }</c>); a client that does not ask gets <c>sm.output</c>.</para>
/// </summary>
internal sealed class OutputLineBatch : IDisposable
{
    internal const int MaxLines = 512;
    internal const long MaxChars = 256 * 1024;
    internal static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(16);

    private readonly Action<string> _send;
    private readonly string _sessionId;
    private readonly string _executionId;
    private readonly List<OutputBlock> _lines = [];
    private readonly ITimer _timer;
    private readonly TimeSpan _maxDelay;
    private long _chars;
    private bool _armed;

    /// <param name="send">Starts sending one <c>sm.outputs</c> notification (never awaits it); called under the report lock.</param>
    /// <param name="maxDelay">How long a line may wait for company (tests pass <see cref="Timeout.InfiniteTimeSpan"/>).</param>
    public OutputLineBatch(SmExecutionRecord record, string sessionId, string executionId, Action<string> send,
        TimeSpan? maxDelay = null, TimeProvider? time = null)
    {
        _maxDelay = maxDelay ?? MaxDelay;
        _sessionId = sessionId;
        _executionId = executionId;
        _send = send;
        var clock = time ?? TimeProvider.System;
        _timer = clock.CreateTimer(CallbackGuard.ForTimer("output line batch flush", m => ServerLog.Log(m), () => record.TryReport(this, static b => b.FlushLocked()), clock),
            null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Frames sent so far (tests).</summary>
    internal int FramesSent { get; private set; }

    internal int Held => _lines.Count;

    /// <summary>Adds one line. Under the report lock.</summary>
    public void AddLocked(OutputBlock line)
    {
        _lines.Add(line);
        _chars += line.Content?.Length ?? 0;
        if (_lines.Count >= MaxLines || _chars >= MaxChars)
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
        if (_lines.Count == 0) return;
        var frame = JsonRpcProtocol.SerializeNotification("sm.outputs", new
        {
            sessionId = _sessionId,
            executionId = _executionId,
            outputs = _lines.ToArray(),
        });
        _lines.Clear();
        _chars = 0;
        FramesSent++;
        _send(frame);
    }

    public void Dispose() => _timer.Dispose();
}
