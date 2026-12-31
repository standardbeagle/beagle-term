namespace BeagleTerm.PowerShell;

/// <summary>
/// Work a process does once, before anything that needs it: whoever comes first starts it, everybody else waits until it
/// has ended. An attempt that throws is over for all who waited for it, and the next caller starts a new one; only work
/// that returned counts as done.
///
/// <para>
/// The work runs on a thread of its own at normal priority. On its first caller's thread it would have that one's
/// priority, and the daemon's prewarm, usually the first, runs at the lowest, with sessions waiting for it.
/// </para>
/// <para>
/// The wait has no time limit, so <paramref name="work"/> must wait for nothing its callers may hold.
/// </para>
/// </summary>
internal sealed class LoadOnce(Action work, string threadName)
{
    private readonly object _gate = new();
    private volatile bool _done;
    private Task? _attempt;
    private int _waiting;

    public bool Done => _done;

    /// <summary>Test seam: how many callers stand in <see cref="Ensure"/> until the attempt ends.</summary>
    internal int Waiting => Volatile.Read(ref _waiting);

    /// <summary>Returns once the work is done; throws what the attempt it waited for threw.</summary>
    public void Ensure()
    {
        if (_done) return;
        Task attempt;
        lock (_gate)
        {
            if (_done) return;
            attempt = _attempt ??= Start();
        }
        Interlocked.Increment(ref _waiting);
        try { attempt.GetAwaiter().GetResult(); }
        finally { Interlocked.Decrement(ref _waiting); }
    }

    private Task Start()
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            Exception? failure = null;
            try { work(); }
            catch (Exception ex) { failure = ex; }
            // Before the waiters are told: one that asks again at once must find the outcome, not this attempt.
            lock (_gate)
            {
                _done = failure is null;
                _attempt = null;
            }
            if (failure is null) ended.SetResult();
            else ended.SetException(failure);
        })
        { IsBackground = true, Name = threadName }.UnsafeStart();
        return ended.Task;
    }
}
