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
/// One session build at a time, for <c>sm.connect</c> and for a live upgrade rebuilding what it was
/// handed.
///
/// <para>
/// What bounds the threads: waiting for a turn is asynchronous and holds none, so a restore of many
/// desktops has one build thread, however many wait and however long the queue takes, as long as each
/// build ends within <paramref name="maxWait"/>. Only behind a build that has run longer than that do
/// the waiting ones go ahead without a turn: a wedged build must not leave every other desktop
/// without a shell. Then it is one thread per session key (connects under one key wait for each other
/// before they get here, <c>SessionManagerRegistry.EnterKeyLockAsync</c>), within the dispatcher's
/// limit on requests in flight.
/// </para>
/// </summary>
internal sealed class SessionBuildQueue(TimeSpan maxWait, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private const long NoTurn = 0;
    /// <summary>When the build holding the turn began; <see cref="NoTurn"/> between two of them.</summary>
    private long _turnStarted = NoTurn;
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
        try { turn = await TakeTurnAsync(ct).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _waiting); }

        Interlocked.Increment(ref _building);
        try { return await DedicatedThread.Run("session-build", build).ConfigureAwait(false); }
        finally
        {
            Interlocked.Decrement(ref _building);
            if (turn)
            {
                Volatile.Write(ref _turnStarted, NoTurn);
                _turn.Release();
            }
        }
    }

    /// <summary>True with the turn; false when the build that has it has run for <c>maxWait</c>.</summary>
    private async Task<bool> TakeTurnAsync(CancellationToken ct)
    {
        while (true)
        {
            // The limit is on the build that holds the turn, not on this wait: twenty desktops whose
            // builds take two seconds each are a long queue, not a wedged one. So wait for what that
            // build has left; the next one to get the turn starts a limit of its own.
            var started = Volatile.Read(ref _turnStarted);
            var left = started == NoTurn ? maxWait : maxWait - _time.GetElapsedTime(started);
            // A millisecond more: the wait counts whole ones, and must not end just before the limit.
            var wait = left > TimeSpan.Zero || started == NoTurn ? left + TimeSpan.FromMilliseconds(1) : TimeSpan.Zero;
            if (await _turn.WaitAsync(wait, ct).ConfigureAwait(false)) break;
            // The same build still has it, and had no time left.
            if (wait == TimeSpan.Zero && Volatile.Read(ref _turnStarted) == started) return false;
        }
        Volatile.Write(ref _turnStarted, _time.GetTimestamp());
        return true;
    }
}
