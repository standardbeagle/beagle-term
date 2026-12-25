using BeagleTerm.Utilities;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using BeagleTerm.Terminal;
using XTerm.Input;

namespace BeagleTerm.SessionServer;

/// <summary>
/// One read of a terminal's screen for a watcher (<see cref="PtyScreen.TryWatchFrame"/>): the visible rows
/// top to bottom, their styled runs when asked for, the cursor (0-based, within the visible rows), and
/// whether the alternate screen is up. <paramref name="Wrapped"/> marks each row that CONTINUES the row above it
/// (the emulator's soft wrap at the right edge, not a newline the program wrote); null when none does. It is what
/// lets a narrow client (the phone) rejoin a long line and wrap it at its own width instead of the terminal's.
/// <paramref name="Input"/> is how the program reads input it did not get as text: the mouse reports it asked for
/// and its cursor-key mode. A watcher that turns a drag into wheel notches or arrows needs both, or it sends the
/// program bytes it never asked for (a full-screen Claude Code scrolls its transcript on SGR wheel reports; the
/// same reports to a program that did not enable them arrive as typed text).
/// </summary>
internal sealed record WatchFrame(int Cols, int Rows, string[] Lines, PreviewRun[][]? Runs,
    int CursorRow, int CursorCol, bool CursorVisible, bool Alt, bool[]? Wrapped = null, WatchInput? Input = null)
{
    /// <summary>Whether row <paramref name="i"/> continues the row above it.</summary>
    public bool IsWrapped(int i) => Wrapped is { } w && i >= 0 && i < w.Length && w[i];

    /// <summary>The rows that continue the row above, for the wire; null when none does.</summary>
    public int[]? WrappedRows()
    {
        if (Wrapped is null) return null;
        List<int>? rows = null;
        for (var i = 0; i < Wrapped.Length; i++) if (Wrapped[i]) (rows ??= new()).Add(i);
        return rows?.ToArray();
    }
}

/// <summary>
/// The input modes a program has set (docs/features/term-watch.md "Input modes"): <c>mouse</c> is the tracking it
/// enabled (<c>none</c>, <c>x10</c> 9, <c>vt200</c> 1000, <c>button</c> 1002, <c>any</c> 1003), <c>encoding</c>
/// how reports are spelt (<c>default</c>, <c>utf8</c> 1005, <c>sgr</c> 1006, <c>urxvt</c> 1015, <c>sgr-pixels</c>
/// 1016), <c>appCursor</c> DECCKM (arrows as <c>ESC O A</c>).
/// </summary>
internal sealed record WatchInput(
    [property: JsonPropertyName("mouse")] string Mouse,
    [property: JsonPropertyName("encoding")] string Encoding,
    [property: JsonPropertyName("appCursor")] bool AppCursor)
{
    public static readonly WatchInput Plain = new("none", "default", false);

    public static WatchInput From(MouseTrackingMode mode, MouseEncoding encoding, bool appCursor) => new(
        mode switch
        {
            MouseTrackingMode.X10 => "x10",
            MouseTrackingMode.VT200 => "vt200",
            MouseTrackingMode.ButtonEvent => "button",
            MouseTrackingMode.AnyEvent => "any",
            _ => "none",
        },
        encoding switch
        {
            MouseEncoding.Utf8 => "utf8",
            MouseEncoding.SGR => "sgr",
            MouseEncoding.URXVT => "urxvt",
            MouseEncoding.SGRPixels => "sgr-pixels",
            _ => "default",
        },
        appCursor);
}

/// <summary>The cursor on a watch line.</summary>
internal sealed record WatchCursor(
    [property: JsonPropertyName("row")] int Row,
    [property: JsonPropertyName("col")] int Col,
    [property: JsonPropertyName("visible")] bool Visible);

/// <summary>One changed row on a <c>delta</c> line.</summary>
internal sealed record WatchRowChange(
    [property: JsonPropertyName("row")] int Row,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("runs")] PreviewRun[]? Runs)
{
    /// <summary>True when this row continues the row above it (a soft wrap); absent otherwise.</summary>
    [JsonPropertyName("wrapped")] public bool? Wrapped { get; init; }
}

/// <summary>
/// One line of a <c>process.watch</c> stream (docs/features/term-watch.md). Absent fields do not apply to
/// the line's type: <c>snapshot</c> carries the whole screen, <c>delta</c> only what changed, <c>state</c>
/// a change of activity, <c>exit</c> the end.
/// </summary>
internal sealed record WatchEvent(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("at")] long At)
{
    [JsonPropertyName("processId")] public string? ProcessId { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("lost")] public long? Lost { get; init; }
    [JsonPropertyName("rev")] public long? Rev { get; init; }
    [JsonPropertyName("cols")] public int? Cols { get; init; }
    [JsonPropertyName("rows")] public int? Rows { get; init; }
    [JsonPropertyName("alt")] public bool? Alt { get; init; }
    /// <summary>The program's input modes: always on a snapshot, on a delta only when they changed.</summary>
    [JsonPropertyName("input")] public WatchInput? Input { get; init; }
    [JsonPropertyName("cursor")] public WatchCursor? Cursor { get; init; }
    [JsonPropertyName("lines")] public string[]? Lines { get; init; }
    [JsonPropertyName("runs")] public PreviewRun[][]? Runs { get; init; }
    /// <summary>On a snapshot: the rows that continue the row above them (soft wraps); absent when none do.</summary>
    [JsonPropertyName("wrapped")] public int[]? Wrapped { get; init; }
    [JsonPropertyName("changes")] public WatchRowChange[]? Changes { get; init; }
    [JsonPropertyName("state")] public string? State { get; init; }
    [JsonPropertyName("from")] public string? From { get; init; }
    [JsonPropertyName("exitCode")] public int? ExitCode { get; init; }
}

/// <summary>
/// The diff between two frames of one terminal. Pure: the hub and the tests share it.
/// </summary>
internal static class ScreenWatchDiff
{
    /// <summary>Rows whose text differs, and rows whose text is the same but whose styles differ.</summary>
    public static (List<int> Text, List<int> Style) ChangedRows(WatchFrame prev, WatchFrame next)
    {
        var text = new List<int>();
        var style = new List<int>();
        var n = Math.Min(prev.Lines.Length, next.Lines.Length);
        for (var i = 0; i < next.Lines.Length; i++)
        {
            // A row that became (or stopped being) the continuation of the one above changed what it means to
            // a client that rejoins wrapped rows, even when its text did not change.
            if (i >= n || !string.Equals(prev.Lines[i], next.Lines[i], StringComparison.Ordinal)
                || prev.IsWrapped(i) != next.IsWrapped(i)) { text.Add(i); continue; }
            if (next.Runs is { } nr && (prev.Runs is not { } pr || i >= pr.Length || !SameRuns(pr[i], nr[i]))) style.Add(i);
        }
        return (text, style);
    }

    private static bool SameRuns(PreviewRun[] a, PreviewRun[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (!a[i].Equals(b[i]) || !Equals(a[i].Fg, b[i].Fg) || !Equals(a[i].Bg, b[i].Bg)) return false;
        return true;
    }

    public static bool SameCursor(WatchFrame a, WatchFrame b) =>
        a.CursorRow == b.CursorRow && a.CursorCol == b.CursorCol && a.CursorVisible == b.CursorVisible;

    public static WatchCursor CursorOf(WatchFrame f) => new(f.CursorRow, f.CursorCol, f.CursorVisible);
}

/// <summary>
/// One subscriber to one terminal's screen (<c>process.watch</c>). Read-only by construction: it holds no
/// claim on the process, reads the screen (never the ring a holder drains), and owns its own bounded queue
/// drained by its own writer task, so a slow or stalled watcher costs the terminal nothing.
/// </summary>
internal sealed class ScreenWatcher
{
    /// <summary>Lines a watcher may have queued and unwritten. Past it the queue is emptied and a snapshot sent.</summary>
    internal const int QueueCapacity = 64;

    public string Id { get; }
    public string ClientId { get; }
    public bool Styles { get; }

    private readonly Channel<string> _queue;
    private readonly Func<string, Task> _write;
    private readonly Action _wantTick;
    private readonly TimeProvider _time;
    private long _seq;
    private long _lost;
    private volatile bool _closed;

    /// <summary>Why this watcher's next line must be a snapshot, or null when it is in step. Hub lock.</summary>
    internal string? PendingSnapshot { get; set; } = "start";

    /// <summary>The gap a pending <c>gap</c> snapshot reports. Hub lock.</summary>
    internal long PendingLost { get; set; }

    /// <summary>Lines written to the client so far (tests and diagnostics).</summary>
    internal long Written => Interlocked.Read(ref _written);
    private long _written;

    /// <param name="write">Sends one serialized notification to the client. May be slow; only the drain awaits it.</param>
    /// <param name="wantTick">Asks the hub for a tick soon (a pending snapshot found room).</param>
    public ScreenWatcher(string id, string clientId, bool styles, Func<string, Task> write, Action wantTick,
        TimeProvider time, int capacity = QueueCapacity)
    {
        Id = id;
        ClientId = clientId;
        Styles = styles;
        _write = write;
        _wantTick = wantTick;
        _time = time;
        // Several readers: the drain, and Offer emptying the queue on overflow.
        _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait, SingleReader = false, SingleWriter = true,
        });
    }

    /// <summary>
    /// Queues one line. Never blocks. When the queue is full the line is not queued: everything still
    /// queued is discarded (it describes frames the client will never need), the count is kept, and the
    /// caller is told to send a snapshot instead. Under the hub lock.
    /// </summary>
    public bool TryOffer(WatchEvent e)
    {
        if (_closed) return true;
        var line = Serialize(e with { Seq = _seq + 1, At = _time.GetUtcNow().ToUnixTimeMilliseconds() });
        if (_queue.Writer.TryWrite(line))
        {
            _seq++;
            return true;
        }
        var purged = 0;
        while (_queue.Reader.TryRead(out _)) purged++;
        // The discarded lines' numbers are not reused: a jump in seq is the client's sign of the gap.
        _seq += purged + 1;
        _lost += purged + 1;
        PendingSnapshot = "gap";
        PendingLost = _lost;
        return false;
    }

    /// <summary>A gap snapshot went out: the count starts again. Hub lock.</summary>
    public void ResetLost() => _lost = 0;

    private string Serialize(WatchEvent e) =>
        JsonRpcProtocol.SerializeNotification("process.watchEvent", new { watchId = Id, @event = e });

    public void Start() => _ = Task.Run(DrainAsync);

    /// <summary>No more lines: what is queued is still written, then the writer ends.</summary>
    public void Complete() { _closed = true; _queue.Writer.TryComplete(); }

    /// <summary>Stops at once, dropping what is queued (unwatch, or the client went away).</summary>
    public void Abort()
    {
        _closed = true;
        _queue.Writer.TryComplete();
        while (_queue.Reader.TryRead(out _)) { }
    }

    private async Task DrainAsync()
    {
        try
        {
            await foreach (var line in _queue.Reader.ReadAllAsync())
            {
                await _write(line);
                Interlocked.Increment(ref _written);
                if (PendingSnapshot is not null && !_closed) _wantTick();
            }
        }
        catch (Exception ex)
        {
            // The client went away mid-write; its cleanup removes the registration.
            _closed = true;
            ServerLog.Log($"process.watch {Id}: writer stopped: {ex.GetType().Name}");
        }
    }
}

/// <summary>
/// Every watcher of ONE terminal, and the one place its screen is read for them (docs/features/term-watch.md).
///
/// <para>
/// The read loop only signals (<see cref="MarkDirty"/>: a flag and a timer). A tick, at most one per
/// <see cref="Interval"/>, reads the screen once under the output lock — exactly as <c>process.preview</c>
/// does — diffs it against the previous frame and offers each watcher the changed rows. Everything that
/// happened inside one interval is one delta, latest wins per row. A watcher whose queue is full loses its
/// queue and is sent a full snapshot instead (<see cref="ScreenWatcher.TryOffer"/>), so it can always
/// rebuild the screen from the last snapshot plus the deltas after it.
/// </para>
/// </summary>
internal sealed class ScreenWatchHub
{
    /// <summary>The coalescing window: at most one frame per terminal per interval, for all its watchers.</summary>
    internal static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(50);

    private readonly object _gate = new();
    private readonly string _processId;
    private readonly Func<bool, (WatchFrame Frame, long Revision)?> _capture;
    private readonly Func<string?> _state;
    private readonly TimeProvider _time;
    private readonly List<ScreenWatcher> _watchers = new();
    private readonly ITimer _timer;
    private int _scheduled;
    private bool _ended;

    private WatchFrame? _prev;
    private long _prevRev = -1;
    private string? _lastState;
    private bool _stateKnown;

    internal TimeSpan Interval { get; }

    public ScreenWatchHub(string processId, Func<bool, (WatchFrame Frame, long Revision)?> capture, Func<string?> state,
        TimeProvider? time = null, TimeSpan? interval = null)
    {
        _processId = processId;
        _capture = capture;
        _state = state;
        _time = time ?? TimeProvider.System;
        Interval = interval ?? DefaultInterval;
        _timer = _time.CreateTimer(CallbackGuard.ForTimer("screen watch", m => ServerLog.Log(m), () => { Volatile.Write(ref _scheduled, 0); Tick(); }, _time), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public int Count { get { lock (_gate) return _watchers.Count; } }

    public bool Ended { get { lock (_gate) return _ended; } }

    /// <summary>The screen or the state may have changed. Only signals: safe on the read loop under its lock.</summary>
    public void MarkDirty()
    {
        if (Interlocked.Exchange(ref _scheduled, 1) == 0) _timer.Change(Interval, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Adds a watcher; its first line is a snapshot, sent by the next tick. False once the terminal ended.</summary>
    public bool Add(ScreenWatcher watcher)
    {
        lock (_gate)
        {
            if (_ended) return false;
            _watchers.Add(watcher);
        }
        watcher.Start();
        return true;
    }

    /// <summary>Removes a watcher (unwatch, or its client went away). True when it was this hub's.</summary>
    public bool Remove(Func<ScreenWatcher, bool> which)
    {
        List<ScreenWatcher> gone;
        lock (_gate)
        {
            gone = _watchers.Where(which).ToList();
            foreach (var w in gone) _watchers.Remove(w);
        }
        foreach (var w in gone) w.Abort();
        return gone.Count > 0;
    }

    /// <summary>
    /// Reads the screen once and offers every watcher what changed since the last read: a snapshot to
    /// one that needs it (new, after a gap, or after a resize), else a delta, then the state if it moved.
    /// </summary>
    public void Tick()
    {
        lock (_gate)
        {
            if (_ended || _watchers.Count == 0) return;
            TickLocked();
        }
    }

    private void TickLocked()
    {
        var styles = _watchers.Any(w => w.Styles);
        if (_capture(styles) is not { } captured) return;
        // Process tokens are already masked: PtyScreen reads every row out through ProcessTokens.
        var frame = captured.Frame;
        var rev = captured.Revision;
        var state = _state();
        var stateMoved = _stateKnown && !string.Equals(state, _lastState, StringComparison.Ordinal);
        var from = _lastState;

        var prev = _prev;
        var resized = prev is not null && (prev.Cols != frame.Cols || prev.Rows != frame.Rows);
        List<int>? text = null, style = null;
        var cursorMoved = false;
        var altMoved = false;
        var inputMoved = false;
        if (prev is not null && !resized && rev != _prevRev)
        {
            (text, style) = ScreenWatchDiff.ChangedRows(prev, frame);
            cursorMoved = !ScreenWatchDiff.SameCursor(prev, frame);
            altMoved = prev.Alt != frame.Alt;
            inputMoved = !Equals(prev.Input ?? WatchInput.Plain, frame.Input ?? WatchInput.Plain);
        }

        foreach (var w in _watchers)
        {
            if (w.PendingSnapshot is not null || resized || prev is null)
            {
                OfferSnapshot(w, frame, rev, state, resized && w.PendingSnapshot is null ? "resize" : w.PendingSnapshot ?? "start");
                continue;
            }
            var rows = w.Styles && style is { Count: > 0 } ? text!.Concat(style).Order().ToList() : text;
            if (rows is { Count: > 0 } || cursorMoved || altMoved || inputMoved)
            {
                var delta = new WatchEvent("delta", 0, 0)
                {
                    Rev = rev,
                    Changes = rows?.Select(i => new WatchRowChange(i, frame.Lines[i], w.Styles ? frame.Runs?[i] : null)
                    {
                        Wrapped = frame.IsWrapped(i) ? true : null,
                    }).ToArray() ?? [],
                    Cursor = cursorMoved ? ScreenWatchDiff.CursorOf(frame) : null,
                    Alt = altMoved ? frame.Alt : null,
                    Input = inputMoved ? frame.Input ?? WatchInput.Plain : null,
                };
                if (!w.TryOffer(delta)) { OfferSnapshot(w, frame, rev, state, "gap"); continue; }
            }
            if (stateMoved && !w.TryOffer(new WatchEvent("state", 0, 0) { State = state, From = from }))
                OfferSnapshot(w, frame, rev, state, "gap");
        }

        _prev = frame;
        _prevRev = rev;
        _lastState = state;
        _stateKnown = true;
    }

    private void OfferSnapshot(ScreenWatcher w, WatchFrame frame, long rev, string? state, string reason)
    {
        var snapshot = new WatchEvent("snapshot", 0, 0)
        {
            ProcessId = _processId,
            Reason = reason,
            Lost = reason == "gap" ? w.PendingLost : null,
            Rev = rev,
            Cols = frame.Cols,
            Rows = frame.Rows,
            Alt = frame.Alt,
            Input = frame.Input ?? WatchInput.Plain,
            Cursor = ScreenWatchDiff.CursorOf(frame),
            Lines = frame.Lines,
            Runs = w.Styles ? frame.Runs : null,
            Wrapped = frame.WrappedRows(),
            State = state,
        };
        // Offered into a queue TryOffer has just emptied (or one with room): it fits. If it does not,
        // the watcher stays pending and the drain asks for another tick once it has written a line.
        if (w.TryOffer(snapshot))
        {
            w.PendingSnapshot = null;
            w.PendingLost = 0;
            w.ResetLost();
        }
    }

    /// <summary>
    /// The terminal exited: one last tick (its final frame), then <c>exit</c>, then each watcher's queue is
    /// written out and closed. Nothing is added after this.
    /// </summary>
    public void Exit(int? exitCode)
    {
        List<ScreenWatcher> watchers;
        lock (_gate)
        {
            if (_ended) return;
            if (_watchers.Count > 0) TickLocked();
            _ended = true;
            foreach (var w in _watchers)
            {
                var exit = new WatchEvent("exit", 0, 0) { ExitCode = exitCode };
                // A full queue is emptied by the failed offer, so the snapshot and the exit after it both
                // fit: the final screen and the end are never lost.
                if (!w.TryOffer(exit))
                {
                    if (_prev is { } last) OfferSnapshot(w, last, _prevRev, _lastState, "gap");
                    w.TryOffer(exit);
                }
            }
            watchers = _watchers.ToList();
            _watchers.Clear();
        }
        _timer.Dispose();
        foreach (var w in watchers) w.Complete();
    }

    /// <summary>Stops without an exit line (the daemon is going away, or no watcher is left).</summary>
    public void Close()
    {
        List<ScreenWatcher> watchers;
        lock (_gate)
        {
            _ended = true;
            watchers = _watchers.ToList();
            _watchers.Clear();
        }
        _timer.Dispose();
        foreach (var w in watchers) w.Abort();
    }
}
