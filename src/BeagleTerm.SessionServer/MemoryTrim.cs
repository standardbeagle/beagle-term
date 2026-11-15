using System.Runtime.InteropServices;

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
/// gone — this runs one blocking, compacting, aggressive gen2 collection (which also decommits the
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
            var sw = System.Diagnostics.Stopwatch.StartNew();

            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            var native = TrimNativeHeap();

            var managedAfter = GC.GetTotalMemory(forceFullCollection: false);
            var workingSetAfter = Environment.WorkingSet;
            Interlocked.Increment(ref _completed);
            ServerLog.Log(
                $"memory trim ({reason}) in {sw.ElapsedMilliseconds}ms: " +
                $"managed {Mb(managedBefore)} -> {Mb(managedAfter)} MB, " +
                $"working set {Mb(workingSetBefore)} -> {Mb(workingSetAfter)} MB, malloc_trim={native}",
                "memory");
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

/// <summary>
/// Schedules a <see cref="MemoryTrim"/> once the daemon has had no client for <see cref="Quiet"/>,
/// and calls it off if one attaches first. The last client leaving is when a daemon has just
/// released the most (its connection's buffers, its sessions' output, every request's garbage) and
/// is about to idle for hours; the debounce keeps a page reload — detach, reattach a second later —
/// from paying a blocking collection for nothing.
/// </summary>
internal sealed class IdleMemoryTrimmer : IDisposable
{
    internal static readonly TimeSpan Quiet = TimeSpan.FromSeconds(30);

    private readonly Func<bool> _stillIdle;
    private readonly Action<string> _trim;
    private readonly TimeSpan _quiet;
    private readonly object _lock = new();
    private Timer? _timer;
    private long _generation;
    private bool _disposed;

    /// <param name="stillIdle">Re-checked when the timer fires: true when there is still no client.</param>
    /// <param name="trim">What to run; <see cref="MemoryTrim.Schedule"/> unless a test says otherwise.</param>
    /// <param name="quiet">The debounce; <see cref="Quiet"/> unless a test says otherwise.</param>
    internal IdleMemoryTrimmer(Func<bool> stillIdle, Action<string>? trim = null, TimeSpan? quiet = null)
    {
        _stillIdle = stillIdle;
        _trim = trim ?? MemoryTrim.Schedule;
        _quiet = quiet ?? Quiet;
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
            _timer?.Dispose();
            _timer = null;
        }
    }
}
