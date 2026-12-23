namespace BeagleTerm.SessionServer;

/// <summary>
/// Runs work that blocks for seconds on a thread of its own, and hands the outcome back as a task.
///
/// <para>
/// Building a PowerShell host, or waiting for the one being built
/// (<see cref="HostConstructionGate"/>), holds its thread the whole time. On the thread pool, whose
/// minimum is the number of cores, two such waits are every thread a 2-core machine has: during a cold
/// start the first connect and the first health probe both waited there for the prewarm, and timers,
/// heartbeats and other terminals' output came up to 0.8 s late until the pool added a thread.
/// </para>
/// </summary>
internal static class DedicatedThread
{
    /// <summary>
    /// The task completes when <paramref name="work"/> has returned, or faults with what it threw. The
    /// thread is a background one: a build still running does not keep the process alive. It starts
    /// with the caller's execution context (<c>AsyncLocal</c> values, culture), as pool work does. A
    /// thread the system refuses to start faults the task too.
    /// </summary>
    public static Task<T> Run<T>(string name, Func<T> work)
    {
        // Continuations go to the pool: they must not run on, and so hold, the thread that is ending.
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            new Thread(() =>
            {
                try { done.SetResult(work()); }
                catch (Exception ex) { done.SetException(ex); }
            })
            { IsBackground = true, Name = name }.Start();
        }
        catch (Exception ex) { done.SetException(ex); }
        return done.Task;
    }
}

/// <summary>
/// One session build at a time, for every path that builds a session manager's host in this daemon
/// (<c>sm.connect</c>, and a live upgrade rebuilding what it was handed).
///
/// <para>
/// What bounds the threads: waiting for a turn is asynchronous and holds none, so a restore of many
/// desktops has one build thread, however many wait. Connects under one key wait for each other before
/// they get here (<c>SessionManagerRegistry.EnterKeyLockAsync</c>), so repeated reconnects add none
/// either. The wait for a turn is bounded, like <see cref="PowerShellWarmup"/>'s own: behind a build
/// that hangs, the next go ahead without a turn, and then it is one thread per session key at most.
/// </para>
/// </summary>
internal sealed class SessionBuildQueue(TimeSpan maxWait)
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private int _waiting;
    private int _building;

    /// <summary>Builds waiting for their turn; they hold no thread. For tests.</summary>
    internal int WaitingForTest => Volatile.Read(ref _waiting);

    /// <summary>Builds that have a thread now. For tests.</summary>
    internal int BuildingForTest => Volatile.Read(ref _building);

    /// <summary>
    /// Runs <paramref name="build"/> on its own thread when it is its turn. <paramref name="ct"/> ends
    /// the wait for the turn only: a build that has started is always waited for, because its result
    /// is a live runspace that somebody has to own.
    /// </summary>
    public async Task<T> BuildAsync<T>(Func<T> build, CancellationToken ct)
    {
        bool turn;
        Interlocked.Increment(ref _waiting);
        try { turn = await _turn.WaitAsync(maxWait, ct).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _waiting); }

        Interlocked.Increment(ref _building);
        try { return await DedicatedThread.Run("session-build", build).ConfigureAwait(false); }
        finally
        {
            Interlocked.Decrement(ref _building);
            if (turn) _turn.Release();
        }
    }
}
