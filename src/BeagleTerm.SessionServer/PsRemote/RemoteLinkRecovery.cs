namespace BeagleTerm.SessionServer.PsRemote;

/// <summary>Where the recovery of one remote link stands. The states of tests/Statewalk/models/checked/psremote-recovery.kdl.</summary>
internal enum RemoteLinkPhase
{
    /// <summary>Nothing to do: the link is up, or the session is being ended.</summary>
    Idle,
    /// <summary>The host is being asked.</summary>
    Trying,
    /// <summary>Waiting for the next try.</summary>
    Waiting,
    /// <summary>No more tries by itself; the user's press, or a connect of the tab, starts again.</summary>
    Ended,
    /// <summary>The host refused the credentials. They are never sent again.</summary>
    Refused,
    /// <summary>The user stopped it. A try already on its way may still bring the link back; no other follows until somebody asks.</summary>
    Stopped,
}

internal enum RemoteLinkResult
{
    Up,
    /// <summary>It may work later.</summary>
    Retry,
    /// <summary>The same answer every time, until somebody changes something.</summary>
    Hopeless,
    Refused,
}

internal readonly record struct RemoteLinkAnswer(RemoteLinkResult Result, string? Error = null);

/// <summary>A link state for a window (<c>connection:stateChanged</c>'s words).</summary>
/// <param name="Again">The window asked, and this was said before.</param>
internal readonly record struct RemoteLinkReport(string State, string? Error = null, bool Again = false);

/// <summary>
/// Brings a dropped remoting link back: quickly at first, then every <see cref="SlowInterval"/> for as long as the host
/// keeps the session, and at once when somebody asks (<see cref="TryNow"/>). A refused credential ends it for good,
/// because every further try counts towards locking the account out.
/// </summary>
/// <param name="attempt">One try. It throws only when cancelled.</param>
/// <param name="isDown">Whether the link is down now.</param>
/// <param name="report">Tells the window. Called under this object's lock, so that states leave in order: it must not wait.</param>
internal sealed class RemoteLinkRecovery(string host, Func<CancellationToken, Task<RemoteLinkAnswer>> attempt,
    Func<bool> isDown, Action<RemoteLinkReport> report, TimeProvider? time = null)
{
    /// <summary>The curve the bridge managers use.</summary>
    private static readonly TimeSpan[] s_backoff =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8),
         TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(30)];

    /// <summary>Tries on the fast curve, made whatever the host keeps (as RemoteConnectionManagerBase).</summary>
    internal const int FastAttempts = 30;

    internal static readonly TimeSpan SlowInterval = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private RemoteLinkPhase _phase;
    private CancellationTokenSource? _run; // the running recovery's; a loop whose own is not here has been cancelled
    private TaskCompletionSource? _wake;
    private DateTimeOffset _droppedAt;
    private TimeSpan _kept;
    private int _tries;
    private string? _error;

    internal RemoteLinkPhase Phase { get { lock (_gate) return _phase; } }

    /// <summary>The link dropped. <paramref name="kept"/> is how long the host keeps the session from now; zero when it keeps none.</summary>
    public void Dropped(TimeSpan kept)
    {
        lock (_gate)
        {
            // A run in progress looks at the link again before it calls itself done.
            // Stopped: the link that is down still is, and says so once more (Disconnected, then Broken).
            if (_run is not null || _phase is RemoteLinkPhase.Refused or RemoteLinkPhase.Stopped) return;
            // By the clock, not by the timer: a computer that sleeps uses up the host's time too.
            _droppedAt = _time.GetUtcNow();
            _kept = kept;
            Start();
        }
    }

    /// <summary>Tries at once if the link is down, and tells the window in every case.</summary>
    public RemoteLinkReport TryNow()
    {
        lock (_gate)
        {
            switch (_phase)
            {
                case RemoteLinkPhase.Trying:
                    return Say(new("reconnecting", Again: true));
                case RemoteLinkPhase.Waiting:
                    _tries = 0;
                    _wake!.TrySetResult();
                    return Say(new("reconnecting", Again: true));
                case RemoteLinkPhase.Stopped when _run is not null:
                    _tries = 0;
                    _phase = RemoteLinkPhase.Trying; // the try on its way is this one's first
                    return Say(new("reconnecting"));
                case var _ when !isDown():
                    if (_phase == RemoteLinkPhase.Stopped) _phase = RemoteLinkPhase.Idle;
                    return Say(new("connected", Again: true));
                case RemoteLinkPhase.Refused:
                    return Say(new("failed", _error, Again: true));
                default:
                    Start();
                    return new("reconnecting");
            }
        }
    }

    /// <summary>
    /// The user stops the tries, until <see cref="TryNow"/>. A try on its way is not cut off: the SDK cannot take a connect
    /// back, so the link could come up later with nobody told and the command in it unread.
    /// </summary>
    public RemoteLinkReport Stop()
    {
        lock (_gate)
        {
            switch (_phase)
            {
                case RemoteLinkPhase.Trying:
                    break;
                case RemoteLinkPhase.Waiting:
                    _run = null;
                    _wake!.TrySetResult(); // its loop finds that it is no longer the one, and ends
                    break;
                case var _ when !isDown():
                    return Say(new("connected", Again: true));
                default:
                    return Say(new("failed", _error, Again: true));
            }
            _phase = RemoteLinkPhase.Stopped;
            _error = $"Stopped reconnecting to {host}. Reconnect tries again.";
            return Say(new("failed", _error));
        }
    }

    /// <summary>
    /// Stops trying: the session is being ended. A later <see cref="TryNow"/> starts again. What the user stopped stays
    /// <see cref="RemoteLinkPhase.Stopped"/>, for a session that is not ended after all.
    /// </summary>
    public void Cancel()
    {
        CancellationTokenSource? run;
        lock (_gate)
        {
            run = _run;
            if (run is null) return;
            _run = null;
            if (_phase != RemoteLinkPhase.Stopped) _phase = RemoteLinkPhase.Idle;
        }
        run.Cancel(); // outside the lock: what waits on the token may continue on this thread
    }

    /// <summary>
    /// The link is up. That is news only where the user stopped the tries and <see cref="Cancel"/> then let go of the one on
    /// its way: the connect went on, and nobody else says what came of it or lets the next drop count.
    /// </summary>
    public void CameUp()
    {
        lock (_gate)
        {
            if (_run is null && _phase == RemoteLinkPhase.Stopped && !isDown()) End(RemoteLinkPhase.Idle, new("connected"));
        }
    }

    private void Start()
    {
        var run = _run = new CancellationTokenSource();
        _tries = 0;
        _phase = RemoteLinkPhase.Trying;
        Say(new("reconnecting"));
        _ = Task.Run(() => RunAsync(run));
    }

    private async Task RunAsync(CancellationTokenSource run)
    {
        while (true)
        {
            RemoteLinkAnswer answer;
            try { answer = await attempt(run.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (run.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                ServerLog.Log($"psremote: recovery attempt faulted: {ex.GetType().Name}", "psremote");
                answer = new(RemoteLinkResult.Retry, $"Lost the PowerShell remoting session to {host}");
            }

            using var delay = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
            Task due, woken;
            lock (_gate)
            {
                if (_run != run)
                {
                    CameUp();
                    return;
                }
                switch (answer.Result)
                {
                    case RemoteLinkResult.Up when !isDown():
                        End(RemoteLinkPhase.Idle, new("connected"));
                        return;
                    case RemoteLinkResult.Up:
                        // Dropped again before this was over, and that drop started nothing because this ran.
                        _droppedAt = _time.GetUtcNow();
                        if (_phase != RemoteLinkPhase.Stopped) break;
                        _run = null;
                        return;
                    case RemoteLinkResult.Refused:
                        End(RemoteLinkPhase.Refused, new("failed", answer.Error));
                        return;
                    case RemoteLinkResult.Hopeless:
                        End(RemoteLinkPhase.Ended, new("failed", answer.Error));
                        return;
                    case var _ when _phase == RemoteLinkPhase.Stopped:
                        // A try can fail after its connect: the link is there, and a later drop has to count again.
                        if (!isDown()) End(RemoteLinkPhase.Idle, new("connected"));
                        else _run = null;
                        return;
                }

                var left = _kept - (_time.GetUtcNow() - _droppedAt);
                if (++_tries >= FastAttempts && left <= TimeSpan.Zero)
                {
                    End(RemoteLinkPhase.Ended, new("failed", $"Gave up reconnecting to {host}"));
                    return;
                }
                var wait = _tries < FastAttempts ? s_backoff[Math.Min(_tries, s_backoff.Length) - 1]
                    : left < SlowInterval ? left : SlowInterval;
                _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                woken = _wake.Task;
                due = Task.Delay(wait, _time, delay.Token);
                _phase = RemoteLinkPhase.Waiting;
                Say(new("reconnecting", answer.Error));
            }

            await Task.WhenAny(due, woken).ConfigureAwait(false);
            delay.Cancel();
            lock (_gate)
            {
                if (_run != run) return;
                _phase = RemoteLinkPhase.Trying;
            }
        }
    }

    private void End(RemoteLinkPhase phase, RemoteLinkReport last)
    {
        _run = null;
        _phase = phase;
        _error = last.Error;
        Say(last);
    }

    private RemoteLinkReport Say(RemoteLinkReport state)
    {
        try { report(state); }
        catch (Exception ex) { ServerLog.Log($"psremote: state report failed: {ex.GetType().Name}", "psremote"); }
        return state;
    }
}
