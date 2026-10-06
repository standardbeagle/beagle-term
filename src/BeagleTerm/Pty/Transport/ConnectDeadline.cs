namespace BeagleTerm.Pty.Transport;

/// <summary>
/// A cancellation deadline that counts MACHINE time only. It can be suspended while the operation
/// it bounds is waiting on a person, and resumes with whatever budget was left.
///
/// <para>
/// Every connect budget in the transports was sized for machines — a TCP handshake, a daemon
/// warming a runspace, an SFTP upload — and then applied to steps that wait on a human: the
/// password dialog, the "replace the running server?" confirmation. A person who answers at
/// second 16 of a 15s budget has done nothing wrong, yet the connect had already been reported as
/// timed out and their answer went nowhere. The fix is not a bigger number (a bigger number makes
/// a dead host take that much longer to report), it is to stop the clock while the question is on
/// screen and start it again when the answer arrives.
/// </para>
/// <para>
/// <see cref="Suspend"/> is reentrant: nested suspensions are counted and the clock restarts only
/// when the outermost one is disposed. Rescheduling relies on
/// <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> replacing, not adding to, the
/// pending timer — the same property <c>SessionBridge</c> uses for its silence deadline.
/// </para>
/// </summary>
public sealed class ConnectDeadline : IDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly TimeProvider _time;
    private readonly object _gate = new();

    // Time-provider timestamp at which the current running interval began; meaningful only while
    // _suspensions == 0.
    private long _runningSince;

    // Machine time consumed by completed running intervals.
    private TimeSpan _consumed;
    private int _suspensions;
    private bool _disposed;

    /// <param name="budget">Total machine-time budget.</param>
    /// <param name="timeProvider">Clock source; tests inject a fake one. Defaults to the system clock.</param>
    public ConnectDeadline(TimeSpan budget, TimeProvider? timeProvider = null)
    {
        Budget = budget;
        _time = timeProvider ?? TimeProvider.System;
        _cts = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _time);
        _runningSince = _time.GetTimestamp();
        _cts.CancelAfter(budget);
    }

    /// <summary>The total machine-time budget.</summary>
    public TimeSpan Budget { get; }

    /// <summary>Cancelled when the machine-time budget is exhausted.</summary>
    public CancellationToken Token => _cts.Token;

    public bool IsExpired => _cts.IsCancellationRequested;

    public bool IsSuspended
    {
        get { lock (_gate) return _suspensions > 0; }
    }

    /// <summary>Machine time consumed so far; suspended intervals are not counted.</summary>
    public TimeSpan Elapsed
    {
        get
        {
            lock (_gate)
            {
                return _suspensions > 0
                    ? _consumed
                    : _consumed + _time.GetElapsedTime(_runningSince);
            }
        }
    }

    /// <summary>
    /// Stops the clock until the returned handle is disposed. Use around anything that waits on
    /// a person. A deadline that has already expired stays expired — this cannot un-cancel.
    /// </summary>
    public IDisposable Suspend()
    {
        lock (_gate)
        {
            if (!_disposed && _suspensions++ == 0)
            {
                _consumed += _time.GetElapsedTime(_runningSince);
                if (!_cts.IsCancellationRequested)
                    _cts.CancelAfter(Timeout.InfiniteTimeSpan);
            }
        }

        return new Suspension(this);
    }

    private void Resume()
    {
        lock (_gate)
        {
            if (_disposed || _suspensions == 0)
                return;

            if (--_suspensions == 0)
            {
                _runningSince = _time.GetTimestamp();
                var remaining = Budget - _consumed;
                if (!_cts.IsCancellationRequested)
                    _cts.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _cts.Dispose();
    }

    private sealed class Suspension : IDisposable
    {
        private readonly ConnectDeadline _owner;
        private int _resumed;

        public Suspension(ConnectDeadline owner) => _owner = owner;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _resumed, 1) == 0)
                _owner.Resume();
        }
    }
}
