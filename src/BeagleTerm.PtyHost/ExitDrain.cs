namespace BeagleTerm.PtyHost;

/// <summary>
/// How long a program's output is still read after the program has ended. The end of the output cannot decide it alone:
/// a Windows pseudoconsole keeps its output open until it is closed, and on Linux a child left in the background holds
/// the terminal open for as long as it lives. A fixed time after the exit cannot decide it either: a window that is
/// far behind takes the output slowly, and the time ran out with output still waiting, so the end of a long listing
/// was cut off without a word.
///
/// <para>
/// So only one thing counts: how long the terminal has had NOTHING to give. The clock runs while a read waits and
/// starts again with every byte; it stands still while the reader waits for its window, or delivers. Output that is
/// there is therefore always read, however late. Two bounds keep a child that goes on writing from holding the end
/// back for good: the total time spent waiting (<see cref="EmptyLimit"/>), for one that writes now and then, and the
/// amount read since the exit (<see cref="MaxAfterExit"/>), for one that never stops. No more than a pipe's worth
/// was written before the exit and not yet read, which is far less than that amount.
/// </para>
///
/// <para>
/// The one place this is decided, for the PTY host, the session server and the window (the last two through
/// BeagleTerm.Core). Models: tests/Statewalk/models/checked/program-end.kdl, last-output.kdl.
/// </para>
/// </summary>
internal sealed class ExitDrain(TimeProvider clock, bool mayFlood) : IDisposable
{
    /// <summary>The terminal has given nothing for this long since the exit: that was all of it.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(2);

    /// <summary>All the time spent waiting for output after the exit, bytes or not.</summary>
    public static readonly TimeSpan EmptyLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Once more than this was read after the exit, a terminal something may still write to is not read again (so one read
    /// goes past it). Half of what the PTY host keeps: a child that never stops cannot push the program's own last output
    /// out of it.
    /// </summary>
    public const long MaxAfterExit = 512 * 1024;

    /// <summary>
    /// How much longer to wait for output, or null when that was all of it.
    /// </summary>
    /// <param name="quiet">How long the terminal has given nothing.</param>
    /// <param name="waited">All the time spent waiting since the exit.</param>
    /// <param name="read">The bytes read since the exit.</param>
    /// <param name="mayFlood">False when what is read was collected before (a PTY host's kept output): it ends by itself.</param>
    public static TimeSpan? Left(TimeSpan quiet, TimeSpan waited, long read, bool mayFlood)
    {
        if (mayFlood && read > MaxAfterExit) return null;
        var left = Quiet - quiet;
        if (EmptyLimit - waited < left) left = EmptyLimit - waited;
        return left > TimeSpan.Zero ? left : null;
    }

    private readonly object _gate = new();
    private CancellationTokenSource? _limit;
    private CancellationTokenRegistration _callerGaveUp;
    private CancellationToken _caller;
    private bool _known, _reading, _disposed;
    private long _since;
    private TimeSpan _waited;
    private long _read;

    /// <summary>The program has ended. Harmless a second time, and after <see cref="Dispose"/>.</summary>
    public void Known()
    {
        lock (_gate)
        {
            if (_known || _disposed) return;
            _known = true;
            if (!_reading) return;
            _since = clock.GetTimestamp();
            _limit!.CancelAfter(Quiet);
        }
    }

    /// <summary>
    /// One read of the terminal. Throws <see cref="OperationCanceledException"/> when <paramref name="caller"/> gives
    /// up, or when the program has ended and that was all of its output.
    /// </summary>
    public async ValueTask<int> ReadAsync(Func<CancellationToken, ValueTask<int>> read, CancellationToken caller)
    {
        var token = Begin(caller);
        var n = 0;
        try
        {
            n = await read(token).ConfigureAwait(false);
            return n;
        }
        finally { End(n); }
    }

    private CancellationToken Begin(CancellationToken caller)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            caller.ThrowIfCancellationRequested();
            // One source for the whole loop: a new one per read would be an allocation per chunk of output. The caller's
            // token changes when a frozen terminal is thawed.
            if (_limit is null || _limit.IsCancellationRequested || caller != _caller)
            {
                _callerGaveUp.Unregister();
                _limit?.Dispose();
                _limit = new CancellationTokenSource(Timeout.InfiniteTimeSpan, clock);
                _caller = caller;
                _callerGaveUp = caller.UnsafeRegister(static s => Cancel((CancellationTokenSource)s!), _limit);
            }
            if (_known)
            {
                if (Left(TimeSpan.Zero, _waited, _read, mayFlood) is not { } left)
                    throw new OperationCanceledException("the program has ended and its output was read");
                _since = clock.GetTimestamp();
                _limit.CancelAfter(left);
            }
            _reading = true;
            return _limit.Token;
        }
    }

    private void End(int n)
    {
        lock (_gate)
        {
            _reading = false;
            if (!_known) return;
            _waited += clock.GetElapsedTime(_since);
            _read += n;
            if (!_disposed) _limit!.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    private static void Cancel(CancellationTokenSource limit)
    {
        try { limit.Cancel(); }
        catch (ObjectDisposedException) { } // The loop has ended, or reads on under another token.
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            // Unregister, not Dispose, which waits for a cancel under way: that cancel may end the read right there, and
            // the end of the read waits for this lock.
            _callerGaveUp.Unregister();
            _limit?.Dispose();
        }
    }
}
