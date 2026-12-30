using System.Runtime.InteropServices;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Gives memory the daemon no longer uses back to the OS, at the quiet points where it has just
/// stopped using a lot of it.
///
/// <para>
/// A deployed Linux daemon measured 176 MB RSS idle and 275-322 MB after use, and the managed
/// heap was the minority: the GC's regions stay committed after the objects in them die (29-67 MB
/// never compacted back), and glibc keeps freed native memory in its arenas (25-56 MB). Neither
/// shrinks on its own in a process that then sits idle — which a daemon mostly does. So at the
/// points that follow a burst — the prewarm host disposed, a spare host built, the last client
/// gone — and in a lull with clients attached (<see cref="LullRule"/>) this runs one blocking, compacting, aggressive gen2 collection (which also decommits the
/// freed regions) and then <c>malloc_trim(0)</c>, which returns free arena pages.
/// </para>
/// <para>
/// Always on a background thread, never a request path: an aggressive collection pauses the
/// process for tens to hundreds of milliseconds, which is fine at a quiet point and wrong in the
/// middle of someone's keystroke. Rate-limited to once per <see cref="MinInterval"/>, so a caller
/// can schedule it freely. Never throws: <c>malloc_trim</c> is glibc-only (musl has none, nor does
/// Windows or macOS), and a missing entry point just means there is nothing to trim natively.
/// <c>BEAGLE_MEMORY_TRIM=off</c> switches it off.
/// </para>
/// </summary>
internal static class MemoryTrim
{
    internal const string EnvVar = "BEAGLE_MEMORY_TRIM";
    internal static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(30);

    private static long _lastStartTicks; // Environment.TickCount64 at the last run's start; 0 = never
    private static int _running;
    private static long _completed;
    private static int _nativeTrimUnavailable;
    private static readonly TrimPauses Pauses = new();
    private static long _liveAfterLast;

    /// <summary>Managed bytes in use just after the last trim; 0 before the first.</summary>
    internal static long LiveAfterLast => Interlocked.Read(ref _liveAfterLast);

    /// <summary>How long a trim is likely to stop the process now, judged from the ones that ran.</summary>
    internal static TimeSpan ExpectedPause(long managedBytes) => Pauses.Expect(managedBytes);

    /// <summary>See <see cref="TrimPauses.Forget"/>.</summary>
    internal static void ForgetPauses() => Pauses.Forget();

    /// <summary>How long ago the last trim began; the longest there is when none has.</summary>
    internal static TimeSpan SinceLast =>
        Interlocked.Read(ref _lastStartTicks) is var last and not 0 ? TimeSpan.FromMilliseconds(Environment.TickCount64 - last) : TimeSpan.MaxValue;

    /// <summary>Trims that have run in this process.</summary>
    public static long Completed => Interlocked.Read(ref _completed);

    public static bool Enabled => IsEnabled(Environment.GetEnvironmentVariable(EnvVar));

    /// <summary>Only <c>off</c> (any case, trimmed) switches it off; unset or anything else is on.</summary>
    internal static bool IsEnabled(string? value) =>
        !string.Equals(value?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Queues a trim on the thread pool. Returns at once; never throws. A request that lands inside
    /// the rate limit is deferred to the end of it rather than dropped (at most one deferred trim
    /// is pending): the quiet points cluster — the prewarm ends and a spare host is built seconds
    /// later — and the LAST of a cluster is the one that leaves the most garbage behind it.
    /// </summary>
    public static void Schedule(string reason)
    {
        if (!Enabled) return;
        try
        {
            ThreadPool.UnsafeQueueUserWorkItem(static r => RunOrDefer((string)r!), reason);
        }
        catch
        {
            // Queueing cannot fail in practice; if it does, the daemon is simply not trimmed.
        }
    }

    private static int _deferred;

    private static void RunOrDefer(string reason)
    {
        if (TryRunNow(reason)) return;
        var last = Interlocked.Read(ref _lastStartTicks);
        if (last == 0 || Interlocked.CompareExchange(ref _deferred, 1, 0) != 0) return;
        var wait = Math.Max(1, (long)MinInterval.TotalMilliseconds - (Environment.TickCount64 - last) + 50);
        _ = Task.Delay(TimeSpan.FromMilliseconds(wait)).ContinueWith(static (_, r) =>
        {
            Volatile.Write(ref _deferred, 0);
            TryRunNow((string)r! + ", deferred");
        }, reason, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>
    /// Runs a trim on the calling thread unless one is running, one ran within
    /// <see cref="MinInterval"/>, or it is switched off. Never throws. Never call it on a request path.
    /// </summary>
    /// <returns>Whether a trim ran.</returns>
    internal static bool TryRunNow(string reason)
    {
        if (!Enabled) return false;
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return false;
        try
        {
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastStartTicks);
            if (last != 0 && now - last < (long)MinInterval.TotalMilliseconds) return false;
            Interlocked.Exchange(ref _lastStartTicks, now);

            var managedBefore = GC.GetTotalMemory(forceFullCollection: false);
            var workingSetBefore = Environment.WorkingSet;
            var pausedBefore = GC.GetTotalPauseDuration();
            var sw = System.Diagnostics.Stopwatch.StartNew();

            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            var pause = GC.GetTotalPauseDuration() - pausedBefore;
            Pauses.Add(managedBefore, pause);
            var native = TrimNativeHeap();

            var managedAfter = GC.GetTotalMemory(forceFullCollection: false);
            var workingSetAfter = Environment.WorkingSet;
            Interlocked.Exchange(ref _liveAfterLast, managedAfter);
            Interlocked.Increment(ref _completed);
            ServerLog.Log(Describe(reason, sw.Elapsed, pause, Pauses.Longest, (managedBefore, managedAfter), (workingSetBefore, workingSetAfter), native), "memory");
            return true;
        }
        catch (Exception ex)
        {
            try { ServerLog.Log($"memory trim ({reason}) failed: {ex.GetType().Name}: {ex.Message}", "memory"); }
            catch { /* logging is best effort too */ }
            return false;
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>A trim's line in the log: what it freed, how long it took, and how long it stopped the process.</summary>
    internal static string Describe(string reason, TimeSpan took, TimeSpan paused, TimeSpan longest,
        (long Before, long After) managed, (long Before, long After) workingSet, string native) =>
        $"memory trim ({reason}) in {took.TotalMilliseconds:F0}ms, paused {paused.TotalMilliseconds:F0}ms (longest {longest.TotalMilliseconds:F0}ms): " +
        $"freed {Mb(managed.Before - managed.After)} MB, managed {Mb(managed.Before)} -> {Mb(managed.After)} MB, " +
        $"working set {Mb(workingSet.Before)} -> {Mb(workingSet.After)} MB, malloc_trim={native}";

    /// <summary>Lets a test run a trim regardless of the last one. Test seam.</summary>
    internal static void ResetRateLimitForTest() => Interlocked.Exchange(ref _lastStartTicks, 0);

    private static string TrimNativeHeap()
    {
        if (!OperatingSystem.IsLinux()) return "n/a";
        if (Volatile.Read(ref _nativeTrimUnavailable) != 0) return "unavailable";
        try
        {
            return malloc_trim(0) != 0 ? "released" : "nothing";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // musl (Alpine) has no malloc_trim; remember so the next trim does not probe again.
            Volatile.Write(ref _nativeTrimUnavailable, 1);
            return "unavailable";
        }
    }

    private static long Mb(long bytes) => bytes / (1024 * 1024);

    [DllImport("libc")]
    private static extern int malloc_trim(nuint pad);
}

/// <summary>What the trims so far cost: how long the next one is likely to stop the process.</summary>
internal sealed class TrimPauses
{
    /// <summary>What a trim costs whatever the heap. The rest goes by its size: 66 ms were measured on 90 MB, up to 182 on 361.</summary>
    internal const double FixedMs = 40;
    /// <summary>What a trim costs for each MB, before any has been measured here.</summary>
    internal const double FirstGuessMsPerMb = 0.4;
    private const int Kept = 5;

    private readonly object _lock = new();
    private readonly Queue<double> _msPerMb = new(FirstGuesses);
    private static readonly double[] FirstGuesses = [FirstGuessMsPerMb, FirstGuessMsPerMb];
    private TimeSpan _longest;

    internal TimeSpan Longest { get { lock (_lock) return _longest; } }

    internal void Add(long managedBytes, TimeSpan pause)
    {
        lock (_lock)
        {
            if (pause > _longest) _longest = pause;
            _msPerMb.Enqueue(Math.Max(0, pause.TotalMilliseconds - FixedMs) / Math.Max(1, managedBytes / (1024.0 * 1024)));
            if (_msPerMb.Count > Kept) _msPerMb.Dequeue();
        }
    }

    /// <summary>
    /// Goes back to the first guess. While trims are held back for their pause none is measured, so a machine that was slow for a while
    /// would never be trimmed again.
    /// </summary>
    internal void Forget()
    {
        lock (_lock)
        {
            _msPerMb.Clear();
            foreach (var guess in FirstGuesses) _msPerMb.Enqueue(guess);
        }
    }

    /// <summary>By the median, the lower of two: the first trims run while the daemon starts, and one or two slow ones must not stop those after them.</summary>
    internal TimeSpan Expect(long managedBytes)
    {
        lock (_lock)
            return TimeSpan.FromMilliseconds(FixedMs + _msPerMb.Order().ElementAt((_msPerMb.Count - 1) / 2) * managedBytes / (1024.0 * 1024));
    }
}

/// <summary>What the runtime says about the managed heap, read without a collection.</summary>
/// <param name="Allocated">Bytes allocated since the process started.</param>
/// <param name="Managed">Bytes in use now, what died since the last collection included.</param>
/// <param name="Committed">Bytes the heap holds of the machine's memory, used or not, as of the last collection.</param>
/// <param name="Live">
/// Bytes in use just after the last trim; 0 before the first. Not after a collection of the GC's own: a background one keeps what died
/// while it ran, and a blocking one may come while a large page is on its way to a window.
/// </param>
internal readonly record struct GcFigures(long Allocated, long Managed, long Committed, long Live)
{
    /// <summary>What a trim is likely to give back: what the heap has grown by since the last one, garbage and gaps alike.</summary>
    internal long Freeable => Math.Max(0, Math.Max(Managed, Committed) - Live);

    internal static GcFigures Read() => new(GC.GetTotalAllocatedBytes(), GC.GetTotalMemory(forceFullCollection: false),
        GC.GetGCMemoryInfo(GCKind.Any).TotalCommittedBytes, MemoryTrim.LiveAfterLast);
}

/// <summary>
/// The ONE rule for a trim while clients are attached: when nobody types and little is allocated, when it is likely to free much,
/// when it is not likely to stop the process for longer than <see cref="LongestPause"/>, and when trims stop it for no more than one
/// part in <see cref="RunsPerPause"/> of the time.
/// </summary>
internal static class LullRule
{
    internal enum Verdict { Trim, Typing, Busy, LittleToFree, PauseTooLong, TooSoon }

    /// <summary>
    /// Little is going on below this rate. A hub with a dozen agents at work allocates 5 to 300 MB a second and is under it now and
    /// then; what streams output or answers large lists is far over it.
    /// </summary>
    internal const long QuietBytesPerSecond = 16L * 1024 * 1024;
    /// <summary>Less than this, or than a quarter of what is live, is not worth stopping for.</summary>
    internal const long WorthFreeing = 64L * 1024 * 1024;
    /// <summary>A limit on the expected pause: a collection cannot be broken off, and on a machine under load one can take longer than expected.</summary>
    internal static readonly TimeSpan LongestPause = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// After a trim that stopped it for 150 ms the process runs for 5 minutes before the next: a busy heap has grown back within seconds.
    /// </summary>
    internal const int RunsPerPause = 2000;

    /// <summary>What was measured longer ago than this no longer holds a trim back.</summary>
    internal static readonly TimeSpan MeasuredCounts = TimeSpan.FromHours(1);

    /// <param name="expectedPause">How long a trim is likely to stop the process now.</param>
    /// <param name="sinceLast">How long ago the last trim was, whatever it was for.</param>
    internal static Verdict Judge(GcFigures now, double allocatedPerSecond, bool typing, TimeSpan expectedPause, TimeSpan sinceLast) =>
        typing ? Verdict.Typing
        : allocatedPerSecond > QuietBytesPerSecond ? Verdict.Busy
        : now.Freeable < Math.Max(WorthFreeing, now.Live / 4) ? Verdict.LittleToFree
        : expectedPause > LongestPause ? Verdict.PauseTooLong
        : sinceLast < expectedPause * RunsPerPause ? Verdict.TooSoon
        : Verdict.Trim;
}

/// <summary>
/// Schedules a <see cref="MemoryTrim"/> once the daemon has had no client for <see cref="Quiet"/>,
/// and calls it off if one attaches first. The last client leaving is when a daemon has just
/// released the most (its connection's buffers, its sessions' output, every request's garbage) and
/// is about to idle for hours; the debounce keeps a page reload — detach, reattach a second later —
/// from paying a blocking collection for nothing.
///
/// <para>
/// A daemon that nearly always has a client would never be trimmed by that, so every <see cref="SampleEvery"/> it also reads the
/// GC's figures and trims in a lull (<see cref="LullRule"/>).
/// </para>
/// </summary>
internal sealed class IdleMemoryTrimmer : IDisposable
{
    internal static readonly TimeSpan Quiet = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(5);

    private readonly Func<bool> _stillIdle;
    private readonly Action<string> _trim;
    private readonly TimeSpan _quiet;
    private readonly object _lock = new();
    private Timer? _timer;
    private long _generation;
    private bool _disposed;
    private Timer? _sampler;
    private (GcFigures Figures, long At)? _last;
    private int _typed;

    /// <param name="stillIdle">Re-checked when the timer fires: true when there is still no client.</param>
    /// <param name="trim">What to run; <see cref="MemoryTrim.Schedule"/> unless a test says otherwise.</param>
    /// <param name="quiet">The debounce; <see cref="Quiet"/> unless a test says otherwise.</param>
    internal IdleMemoryTrimmer(Func<bool> stillIdle, Action<string>? trim = null, TimeSpan? quiet = null)
    {
        _stillIdle = stillIdle;
        _trim = trim ?? MemoryTrim.Schedule;
        _quiet = quiet ?? Quiet;
    }

    /// <summary>Starts looking for lulls.</summary>
    internal void WatchForLulls()
    {
        lock (_lock)
        {
            if (_disposed || _sampler is not null) return;
            // One at a time: the next look is set when this one, and the trim it may run, is over.
            _sampler = new Timer(CallbackGuard.ForTimer("memory trim in a lull", m => ServerLog.Log(m, "memory"), () =>
            {
                // A timer that is disposed may have one more call on its way.
                lock (_lock) if (_disposed) return;
                try
                {
                    var sinceLast = MemoryTrim.SinceLast;
                    var verdict = Sample(GcFigures.Read(), Environment.TickCount64, MemoryTrim.ExpectedPause, sinceLast, reason => MemoryTrim.TryRunNow(reason));
                    if (verdict == LullRule.Verdict.PauseTooLong && sinceLast > LullRule.MeasuredCounts) MemoryTrim.ForgetPauses();
                }
                finally { lock (_lock) if (!_disposed) _sampler?.Change(SampleEvery, Timeout.InfiniteTimeSpan); }
            }), null, SampleEvery, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Somebody typed: no trim until a whole <see cref="SampleEvery"/> has passed without.</summary>
    public void Typed() => Volatile.Write(ref _typed, 1);

    /// <summary>
    /// One look at the figures. Trims at once and never later: a trim the rate limit refuses waits for the next lull.
    /// Null on the first look, which has nothing to compare with.
    /// </summary>
    internal LullRule.Verdict? Sample(GcFigures now, long atMs, Func<long, TimeSpan> expectedPause, TimeSpan sinceLast, Action<string> trim)
    {
        var typing = Interlocked.Exchange(ref _typed, 0) != 0;
        var before = _last;
        _last = (now, atMs);
        if (before is not { } b || atMs <= b.At) return null;
        var perSecond = (now.Allocated - b.Figures.Allocated) * 1000.0 / (atMs - b.At);
        var verdict = LullRule.Judge(now, perSecond, typing, expectedPause(now.Managed), sinceLast);
        if (verdict == LullRule.Verdict.Trim)
            trim($"lull, {perSecond / (1024 * 1024):F1} MB/s allocated, about {now.Freeable / (1024 * 1024)} MB to free");
        return verdict;
    }

    /// <summary>The last client left: (re)starts the quiet period.</summary>
    public void BecameIdle()
    {
        lock (_lock)
        {
            if (_disposed) return;
            var generation = ++_generation;
            _timer?.Dispose();
            _timer = new Timer(Fire, generation, _quiet, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>A client attached: whatever was pending is called off.</summary>
    public void Active()
    {
        lock (_lock)
        {
            _generation++;
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void Fire(object? state)
    {
        lock (_lock)
        {
            if (_disposed || (long)state! != _generation) return;
            _timer?.Dispose();
            _timer = null;
        }
        try
        {
            if (_stillIdle()) _trim($"no clients for {_quiet.TotalSeconds:F0}s");
        }
        catch (Exception ex)
        {
            ServerLog.Log($"idle memory trim skipped: {ex.GetType().Name}: {ex.Message}", "memory");
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _sampler?.Dispose();
            _timer?.Dispose();
            _timer = null;
        }
    }
}
