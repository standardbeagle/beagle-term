using BeagleTerm.Utilities;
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
///
/// <para>
/// It also writes one memory line every <c>memoryEvery</c> (15 minutes), stalled or not. The
/// installed GUI reached 2 GB private bytes over two days with a 139 MB working set and nothing
/// recorded how it got there; a line per quarter hour says whether the growth is the managed heap
/// (and which generation), committed-but-free GC memory, or native memory the GC never sees
/// (private bytes rising while the heap does not), without attaching anything to the process.
/// </para>
/// </summary>
internal sealed class UiResponsivenessProbe : IDisposable
{
    private readonly Action<Action> _invokeOnUi;
    private readonly Func<string> _describe;
    private readonly Action<string> _report;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _minimizedInterval;
    private volatile bool _minimized;
    private readonly AutoResetEvent _restored = new(false);
    private readonly TimeSpan _threshold;
    private readonly TimeSpan _reportEvery;
    private readonly ManualResetEventSlim _stop = new();
    private readonly Thread _thread;
    private readonly ITimer _watchdog;
    private readonly ITimer? _memory;
    private readonly TimeSpan _memoryEvery;
    private readonly object _gate = new();

    private long _inFlightSince;      // Stopwatch timestamp of the probe in flight; 0 when none
    private bool _ongoingChecked;     // the watchdog has judged the probe in flight
    private bool _ongoingLogged;      // ...and wrote a line about it, so its end must be written too
    private long _lastReportAt;       // Stopwatch timestamp of the last line written
    private int _suppressed;

    private readonly CallbackGuard _loopGuard = new("ui probe report", m => DiagnosticLog.Log(m));

    /// <param name="invokeOnUi">Runs the action on the UI thread and returns once it has run (Photino's <c>Invoke</c>).</param>
    /// <param name="describe">State worth knowing at the moment of a stall; called only when reporting.</param>
    /// <param name="report">The log sink; must not block.</param>
    public UiResponsivenessProbe(Action<Action> invokeOnUi, Func<string> describe, Action<string> report,
        TimeSpan? interval = null, TimeSpan? threshold = null, TimeSpan? reportEvery = null,
        TimeSpan? memoryEvery = null, TimeSpan? minimizedInterval = null, TimeProvider? time = null)
    {
        var clock = time ?? TimeProvider.System;
        _invokeOnUi = invokeOnUi;
        _describe = describe;
        _report = report;
        _interval = interval ?? TimeSpan.FromSeconds(1);
        _minimizedInterval = minimizedInterval ?? TimeSpan.FromSeconds(10);
        _threshold = threshold ?? TimeSpan.FromSeconds(1);
        _reportEvery = reportEvery ?? TimeSpan.FromSeconds(10);
        _thread = new Thread(Loop) { IsBackground = true, Name = "ui-responsiveness-probe" };
        _watchdog = clock.CreateTimer(CallbackGuard.ForTimer("ui probe watchdog", m => DiagnosticLog.Log(m), CheckInFlight, clock), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _memoryEvery = memoryEvery ?? TimeSpan.FromMinutes(15);
        if (_memoryEvery > TimeSpan.Zero)
            _memory = clock.CreateTimer(CallbackGuard.ForTimer("ui probe memory report", m => DiagnosticLog.Log(m), ReportMemory, clock), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void ReportMemory()
    {
        string line;
        try { line = DescribeMemory(); }
        catch (Exception ex) { line = $"unavailable: {ex.Message}"; }
        _report($"[UiProbe] memory: {line}");
    }

    /// <summary>
    /// Where the process's memory is: private bytes against the GC's own accounting, per generation,
    /// plus handles and threads (a native leak usually drags one of them along).
    /// </summary>
    internal static string DescribeMemory()
    {
        long privateBytes = -1, workingSet = -1;
        int handles = -1, threads = -1;
        try
        {
            using var self = Process.GetCurrentProcess();
            privateBytes = self.PrivateMemorySize64;
            workingSet = self.WorkingSet64;
            handles = self.HandleCount;
            threads = self.Threads.Count;
        }
        catch { /* reported as -1 */ }

        static long Mb(long bytes) => bytes < 0 ? -1 : bytes / (1024 * 1024);
        var gc = GC.GetGCMemoryInfo(GCKind.Any);
        // GenerationInfo is a span: copy what is wanted out of it (a local function cannot capture it).
        var gens = gc.GenerationInfo;
        Span<long> after = stackalloc long[5];
        for (var i = 0; i < after.Length; i++) after[i] = i < gens.Length ? Mb(gens[i].SizeAfterBytes) : -1;
        long g0 = after[0], g1 = after[1], g2 = after[2], loh = after[3], poh = after[4];
        return $"private {Mb(privateBytes)} MB, working set {Mb(workingSet)} MB, " +
               $"GC heap {Mb(gc.HeapSizeBytes)} MB (committed {Mb(gc.TotalCommittedBytes)} MB, " +
               $"fragmented {Mb(gc.FragmentedBytes)} MB; gen0 {g0} / gen1 {g1} / gen2 {g2} / " +
               $"LOH {loh} / POH {poh} MB after the last GC), " +
               $"GCs {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, " +
               $"handles {handles}, threads {threads}";
    }

    public void Start()
    {
        _thread.Start();
        // The watchdog is armed per probe (Loop), not on a period: an idle app's UI thread answers in
        // microseconds, and a timer firing every second to find nothing in flight was a wakeup for nothing.
        _memory?.Change(_memoryEvery, _memoryEvery);
    }

    private void Loop()
    {
        // While minimized nobody is watching the window freeze, so it is asked a tenth as often.
        // A restore ends the long wait at once, so a stall right after it is still seen.
        var waits = new[] { _stop.WaitHandle, _restored };
        while (WaitHandle.WaitAny(waits, _minimized ? _minimizedInterval : _interval) != 0)
        {
            var started = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                _inFlightSince = started;
                _ongoingChecked = false;
                _ongoingLogged = false;
            }

            try { _watchdog.Change(_threshold, Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) { return; }
            try { _invokeOnUi(static () => { }); }
            catch (Exception ex)
            {
                // The window is going away; there is nothing left to measure.
                DiagnosticLog.Log($"[UiProbe] stopped: {ex.Message}");
                return;
            }

            var took = Stopwatch.GetElapsedTime(started);
            try { _watchdog.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) { return; }
            bool wasOngoing;
            lock (_gate)
            {
                _inFlightSince = 0;
                wasOngoing = _ongoingLogged;
            }
            if (_stop.IsSet) return;
            if (took >= _threshold)
                // The probe's own thread: what escapes here ends the app.
                _loopGuard.Invoke(() => Report($"UI thread was unresponsive for {took.TotalMilliseconds:F0}ms", force: wasOngoing));
        }
    }

    private void CheckInFlight()
    {
        long since;
        lock (_gate)
        {
            since = _inFlightSince;
            if (since == 0 || _ongoingChecked) return;
            var left = _threshold - Stopwatch.GetElapsedTime(since);
            if (left > TimeSpan.Zero)
            {
                // Timers run on a coarser clock than Stopwatch and may fire a moment early. The watchdog is armed
                // once per probe, so returning here left the freeze unreported for as long as it lasted.
                try { _watchdog.Change(left + TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan); }
                catch (ObjectDisposedException) { }
                return;
            }
            _ongoingChecked = true;
        }
        Report($"UI thread unresponsive for {Stopwatch.GetElapsedTime(since).TotalMilliseconds:F0}ms so far",
            force: false, ongoingSince: since);
    }

    /// <param name="ongoingSince">
    /// The probe in flight an "ongoing" line is about. Noted with the decision to write it, not after the sink returns:
    /// a freeze ending in between would find nothing noted, and the rate limit would swallow its closing line.
    /// </param>
    private void Report(string what, bool force, long ongoingSince = 0)
    {
        int suppressed;
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            if (!force && _lastReportAt != 0 && Stopwatch.GetElapsedTime(_lastReportAt, now) < _reportEvery)
            {
                _suppressed++;
                return;
            }
            _lastReportAt = now;
            if (ongoingSince != 0 && _inFlightSince == ongoingSince) _ongoingLogged = true;
            suppressed = _suppressed;
            _suppressed = 0;
        }

        string state;
        try { state = _describe(); }
        catch (Exception ex) { state = $"state unavailable: {ex.Message}"; }
        var tail = suppressed > 0 ? $"; {suppressed} more stall line(s) suppressed since the last" : "";
        _report($"[UiProbe] {what}; {state}{tail}");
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

    /// <summary>The window was minimized or restored (AppHost's own minimize report).</summary>
    public void SetMinimized(bool minimized)
    {
        _minimized = minimized;
        if (!minimized) _restored.Set();
    }

    public void Dispose()
    {
        _stop.Set();
        _watchdog.Dispose();
        // _restored is not disposed: the probe thread may be about to wait on it, and a disposed handle would throw there.
        _memory?.Dispose();
    }
}
