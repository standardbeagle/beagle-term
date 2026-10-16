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
/// The wait is bounded. A prewarm that hangs must never be able to block sessions forever, and
/// building concurrently is slow, not wrong — so on timeout we proceed anyway.
/// </para>
/// </summary>
internal static class PowerShellWarmup
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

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
        var entered = Gate.Wait(MaxWait);
        if (!entered)
            ServerLog.Log($"host construction '{label}' proceeding unserialized after {MaxWait.TotalSeconds}s wait", "warmup");

        try
        {
            return build();
        }
        finally
        {
            if (entered) Gate.Release();
        }
    }
}
