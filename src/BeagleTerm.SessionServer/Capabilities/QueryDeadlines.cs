namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// The time limits of the db.* statements that are running now, kept by ONE thread of its own.
///
/// <para>
/// A pool timer (<c>CancellationTokenSource.CancelAfter</c>) runs its callback on a pool thread, so
/// the limit was late exactly when it was needed: with every pool thread busy (the statement itself
/// holds one) a 2 s limit stopped a query after 8.3 s. This thread waits for nothing but the clock.
/// </para>
///
/// <para>
/// An expired limit is called again every <see cref="RepeatInterval"/> until it is disposed, because one
/// <c>sqlite3_interrupt</c> can be lost: SQLite clears the flag when a statement starts and no other
/// is active, so an interrupt that lands just before <c>sqlite3_step</c> stops nothing.
/// </para>
///
/// <para>
/// At most one thread, however many limits: it starts with the first one and ends once it wakes and
/// finds none. Both are decided under <see cref="_gate"/>, so a limit is never left to a thread that
/// is on its way out. <c>onExpired</c> runs under it too: after <see cref="IDisposable.Dispose"/> returns
/// it does not run again, so it can never touch a connection that was given back.
/// </para>
/// </summary>
internal sealed class QueryDeadlines(TimeProvider? time = null, Action<Thread>? start = null)
{
    internal static readonly TimeSpan RepeatInterval = TimeSpan.FromMilliseconds(50);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Action<Thread> _start = start ?? (static thread => thread.UnsafeStart());
    private readonly object _gate = new();
    private readonly List<Limit> _limits = [];
    private bool _running;

    /// <summary>
    /// Calls <paramref name="onExpired"/> once <paramref name="limit"/> has passed, and again until the
    /// result is disposed. It must be quick and must not wait for anything. Throws when no thread can be
    /// started: a statement must not run without its limit.
    /// </summary>
    public IDisposable Start(TimeSpan limit, Action onExpired)
    {
        lock (_gate)
        {
            if (!_running)
            {
                _start(new Thread(Run) { IsBackground = true, Name = "db query limits" });
                _running = true;
            }
            var entry = new Limit(this, _time.GetTimestamp(), limit, onExpired);
            _limits.Add(entry);
            Monitor.Pulse(_gate);
            return entry;
        }
    }

    /// <summary>Has the thread look at the clock again, for a test that moved it.</summary>
    internal void LookAgain()
    {
        lock (_gate) Monitor.Pulse(_gate);
    }

    private void Run()
    {
        lock (_gate)
        {
            while (_limits.Count > 0)
            {
                var next = TimeSpan.MaxValue;
                foreach (var limit in _limits)
                {
                    var left = limit.Left(_time);
                    if (left <= TimeSpan.Zero)
                    {
                        limit.Expire(_time);
                        left = RepeatInterval;
                    }
                    if (left < next) next = left;
                }
                // Up to the next whole millisecond: a shorter wait would wake just before the limit.
                Monitor.Wait(_gate, (int)Math.Min(Math.Ceiling(next.TotalMilliseconds), int.MaxValue));
            }
#if STATEWALK_SEAMS
            StatewalkSeams.At("db.limits.leaving");
#endif
            _running = false;
        }
    }

    private sealed class Limit(QueryDeadlines owner, long since, TimeSpan after, Action onExpired) : IDisposable
    {
        private long _since = since;
        private TimeSpan _after = after;

        public TimeSpan Left(TimeProvider time) => _after - time.GetElapsedTime(_since);

        public void Expire(TimeProvider time)
        {
            _since = time.GetTimestamp();
            _after = RepeatInterval;
            try
            {
                onExpired();
            }
            catch (Exception ex)
            {
                // This thread is nobody's request: an exception that left it would end the daemon, and
                // every terminal with it. The limit stays and is called again.
                ServerLog.Log($"[QueryDeadlines] a limit could not be enforced: {ex}");
            }
        }

        // The thread is not woken for this: it finds the list empty when its wait ends, and until then
        // the next query uses it.
        public void Dispose()
        {
            lock (owner._gate) owner._limits.Remove(this);
        }
    }
}
