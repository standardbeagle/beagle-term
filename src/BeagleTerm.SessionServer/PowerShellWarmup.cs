namespace BeagleTerm.SessionServer;

/// <summary>
/// Serializes PowerShell host construction within the daemon, so the background prewarm and the
/// first real session cooperate instead of racing.
///
/// <para>
/// Measured on Windows (Debug), cold daemon. Constructing a <c>PowerShellHost</c> is by far the
/// slowest thing this process does, and almost all of it is one-time-per-process rather than
/// per-runspace:
/// </para>
/// <list type="bullet">
/// <item>first host in a cold process: <c>~6500ms</c> (<c>psbashModule=4263</c>, <c>inject=1050</c>,
///   <c>setLocation=610</c>, <c>iss=603</c>)</item>
/// <item>a host built after one has already completed: <c>~1733ms</c> (<c>psbashModule=1084</c>,
///   <c>setLocation=24</c>, <c>iss=11</c>)</item>
/// <item>a host built <i>concurrently</i> with another: <c>~4844ms</c> — the per-process costs are
///   paid twice and contend, so the second one gets almost none of the benefit</item>
/// </list>
///
/// <para>
/// That last line is why this gate exists. Without it the prewarm and an early <c>sm.connect</c>
/// overlap, and the session pays nearly the full cold price anyway — which is how the previous
/// bare-runspace prewarm measured as no improvement at all: it warmed <c>runspaceOpen</c> (32ms of
/// 6500) and nothing else.
/// </para>
///
/// <para>
/// The wait is bounded. A prewarm that hangs must never be able to block sessions forever, so on timeout
/// we proceed anyway. Two builds at once are slow, not wrong, because the one part that must not overlap,
/// the SDK's first load of its own cmdlets and providers, has its own guard (<c>DefaultSessionState</c>).
/// That one is taken inside this gate, never the other way round.
/// </para>
/// </summary>
internal static class PowerShellWarmup
{
    private static readonly HostConstructionGate Gate = new();

    /// <summary>
    /// Upper bound on how long a session will wait for an in-flight host construction. Generous
    /// relative to the ~6.5s cold cost, because waiting is cheaper than duplicating it, but finite
    /// so a wedged prewarm degrades to "slow" rather than "dead".
    /// </summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Runs <paramref name="build"/> with at most one PowerShell host under construction at a time.
    /// </summary>
    public static T Serialize<T>(string label, Func<T> build)
    {
        var slow = SlowStartForTests.Session;
        return Gate.Serialize(label, () => { if (slow > TimeSpan.Zero) Thread.Sleep(slow); return build(); }, MaxWait);
    }
}

/// <summary>
/// One-at-a-time host construction, with priority inheritance.
///
/// <para>
/// The prewarm builds at <see cref="ThreadPriority.Lowest"/> so it never competes with real work.
/// But the first <c>sm.connect</c> does not compete with it — it WAITS for it, here, and a waiter
/// gains nothing from the holder being polite. That is a priority inversion: measured, a session
/// waited 6.2s on a prewarm that took 8.7s (21.7s under load), while the CPU went to everything
/// else. So a caller that has to wait raises the holder to its own priority for the rest of the
/// build, and the holder gets its own priority back when it releases.
/// </para>
/// </summary>
internal sealed class HostConstructionGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private Thread? _holder;
    private ThreadPriority? _holderOriginalPriority;

    /// <summary>The thread building now, if any. For tests and diagnostics.</summary>
    internal Thread? Holder { get { lock (_sync) return _holder; } }

    public T Serialize<T>(string label, Func<T> build, TimeSpan maxWait)
    {
        var entered = _gate.Wait(0);
        if (!entered)
        {
            BoostHolderTo(Thread.CurrentThread.Priority, label);
            entered = _gate.Wait(maxWait);
            if (!entered)
                ServerLog.Log($"host construction '{label}' proceeding unserialized after {maxWait.TotalSeconds}s wait", "warmup");
        }

        if (entered)
            lock (_sync) { _holder = Thread.CurrentThread; _holderOriginalPriority = null; }

        try
        {
            return build();
        }
        finally
        {
            if (entered)
            {
                lock (_sync)
                {
                    if (_holderOriginalPriority is { } original)
                        TrySetPriority(Thread.CurrentThread, original);
                    _holder = null;
                    _holderOriginalPriority = null;
                }
                _gate.Release();
            }
        }
    }

    private void BoostHolderTo(ThreadPriority waiterPriority, string label)
    {
        lock (_sync)
        {
            if (_holder is not { } holder) return;
            var current = holder.Priority;
            if (current >= waiterPriority) return;
            if (!TrySetPriority(holder, waiterPriority)) return;
            // The FIRST boost records what to restore; a later, higher one must not overwrite it.
            _holderOriginalPriority ??= current;
            ServerLog.Log($"host construction '{label}' waiting on '{holder.Name ?? "?"}': raised it {current} -> {waiterPriority}", "warmup");
        }
    }

    private static bool TrySetPriority(Thread thread, ThreadPriority priority)
    {
        try
        {
            thread.Priority = priority;
            return true;
        }
        catch (Exception ex) when (ex is ThreadStateException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}
