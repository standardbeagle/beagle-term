using System.Diagnostics;

namespace BeagleTerm.App;

/// <summary>
/// Makes a stalled UI thread a named failure instead of a window Windows ghosts as "Not Responding"
/// with nothing in the log. The installed app's only trace of a 31.8s freeze was the message that
/// happened to need the UI thread next (<c>attention:request held the read thread 31781ms</c>),
/// which pointed at the wrong code.
///
/// <para>
/// Once a second a dedicated thread hands the UI thread a no-op and times how long it took to run.
/// That thread is the only one that ever waits, and it waits for nobody else, so the probe cannot
/// itself stall anything (a pool thread is never parked on it). A watchdog timer reads the probe in
/// flight, so a freeze is reported WHILE it lasts — a process killed in the middle of one still
/// leaves the line — and again with its full length when it ends. Each line carries what usually
/// explains a stall: the outbound backlog waiting for the UI thread, the managed heap, and private
/// bytes (memory paged out is the other half of the reported freezes).
/// </para>
///
/// <para>
/// Rate-limited: at most one line per <c>reportEvery</c>, except that a freeze reported as ongoing
/// always gets its closing line. The sink is <see cref="DiagnosticLog"/>, which only enqueues.
/// </para>
/// </summary>
internal sealed class UiResponsivenessProbe : IDisposable
{
    private readonly Action<Action> _invokeOnUi;
    private readonly Func<string> _describe;
    private readonly Action<string> _report;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _threshold;
    private readonly TimeSpan _reportEvery;
    private readonly ManualResetEventSlim _stop = new();
    private readonly Thread _thread;
    private readonly Timer _watchdog;
    private readonly object _gate = new();

    private long _inFlightSince;      // Stopwatch timestamp of the probe in flight; 0 when none
    private bool _ongoingChecked;     // the watchdog has judged the probe in flight
    private bool _ongoingLogged;      // ...and wrote a line about it, so its end must be written too
    private long _lastReportAt;       // Stopwatch timestamp of the last line written
    private int _suppressed;

    /// <param name="invokeOnUi">Runs the action on the UI thread and returns once it has run (Photino's <c>Invoke</c>).</param>
    /// <param name="describe">State worth knowing at the moment of a stall; called only when reporting.</param>
    /// <param name="report">The log sink; must not block.</param>
    public UiResponsivenessProbe(Action<Action> invokeOnUi, Func<string> describe, Action<string> report,
        TimeSpan? interval = null, TimeSpan? threshold = null, TimeSpan? reportEvery = null)
    {
        _invokeOnUi = invokeOnUi;
        _describe = describe;
        _report = report;
        _interval = interval ?? TimeSpan.FromSeconds(1);
        _threshold = threshold ?? TimeSpan.FromSeconds(1);
        _reportEvery = reportEvery ?? TimeSpan.FromSeconds(10);
        _thread = new Thread(Loop) { IsBackground = true, Name = "ui-responsiveness-probe" };
        _watchdog = new Timer(_ => CheckInFlight(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        _thread.Start();
        _watchdog.Change(_threshold, _threshold);
    }

    private void Loop()
    {
        while (!_stop.Wait(_interval))
        {
            var started = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                _inFlightSince = started;
                _ongoingChecked = false;
                _ongoingLogged = false;
            }

            try { _invokeOnUi(static () => { }); }
            catch (Exception ex)
            {
                // The window is going away; there is nothing left to measure.
                DiagnosticLog.Log($"[UiProbe] stopped: {ex.Message}");
                return;
            }

            var took = Stopwatch.GetElapsedTime(started);
            bool wasOngoing;
            lock (_gate)
            {
                _inFlightSince = 0;
                wasOngoing = _ongoingLogged;
            }
            if (_stop.IsSet) return;
            if (took >= _threshold)
                Report($"UI thread was unresponsive for {took.TotalMilliseconds:F0}ms", force: wasOngoing);
        }
    }

    private void CheckInFlight()
    {
        long since;
        lock (_gate)
        {
            since = _inFlightSince;
            if (since == 0 || _ongoingChecked) return;
            if (Stopwatch.GetElapsedTime(since) < _threshold) return;
            _ongoingChecked = true;
        }
        if (Report($"UI thread unresponsive for {Stopwatch.GetElapsedTime(since).TotalMilliseconds:F0}ms so far", force: false))
        {
            lock (_gate)
            {
                if (_inFlightSince == since) _ongoingLogged = true;
            }
        }
    }

    /// <returns>True when the line was written, false when the rate limit swallowed it.</returns>
    private bool Report(string what, bool force)
    {
        int suppressed;
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            if (!force && _lastReportAt != 0 && Stopwatch.GetElapsedTime(_lastReportAt, now) < _reportEvery)
            {
                _suppressed++;
                return false;
            }
            _lastReportAt = now;
            suppressed = _suppressed;
            _suppressed = 0;
        }

        string state;
        try { state = _describe(); }
        catch (Exception ex) { state = $"state unavailable: {ex.Message}"; }
        var tail = suppressed > 0 ? $"; {suppressed} more stall line(s) suppressed since the last" : "";
        _report($"[UiProbe] {what}; {state}{tail}");
        return true;
    }

    /// <summary>The usual suspects: what is queued for the UI thread, and how much memory we hold.</summary>
    internal static string DescribeProcess(int outboundMessages, long outboundChars)
    {
        long privateBytes;
        try
        {
            using var self = Process.GetCurrentProcess();
            privateBytes = self.PrivateMemorySize64;
        }
        catch { privateBytes = -1; }
        var gc = GC.GetGCMemoryInfo();
        return $"outbound backlog {outboundMessages} msg / {outboundChars} chars, " +
               $"GC heap {gc.HeapSizeBytes / (1024 * 1024)} MB (committed {gc.TotalCommittedBytes / (1024 * 1024)} MB), " +
               $"private {(privateBytes < 0 ? "?" : (privateBytes / (1024 * 1024)).ToString())} MB, " +
               $"machine memory load {gc.MemoryLoadBytes * 100 / Math.Max(1, gc.TotalAvailableMemoryBytes)}%";
    }

    public void Dispose()
    {
        _stop.Set();
        _watchdog.Dispose();
    }
}
