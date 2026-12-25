namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// The one gate in front of every request that changes what a live upgrade hands over
/// (docs/design/live-upgrade.md §5.6; tests/Statewalk/models/handover-requests-race.kdl).
///
/// <para>
/// The connections a daemon already has stay served while its successor starts, and the successor starts from a description
/// and from files it reads once. What the old daemon did for a request after that reached nobody, though the client was
/// told it was done: an acknowledged message was offered again, an answered question could be answered twice. It is
/// a property of the request being served THEN, not of any one store, so it is settled here, once, for all of them.
/// </para>
/// <para>
/// <see cref="CloseAsync"/> before anything is described: the requests under way are finished first, and the ones that
/// arrive wait. Then either <see cref="PassOn"/>, the successor serves and each waiting request (and each later one, until
/// this daemon has stopped) is settled as its <see cref="HandoverRule"/> says, or <see cref="Reopen"/>, the hand-over failed
/// and this daemon serves them itself. A request that waited is therefore served once, by the daemon that has
/// the state, or its client is told that nothing was done.
/// </para>
/// <para>
/// What acts on a terminal (<see cref="IsOfTerminals"/>) is served here all the while, for the terminals are ours until the
/// successor has them. <see cref="LetGoAsync"/> ends that before this daemon forgets them: those under way are finished, and the
/// ones that arrive wait for <see cref="PassOn"/>. A key typed then was refused as if its terminal had ended
/// (tests/Statewalk/models/checked/terminal-let-go.kdl).
/// </para>
/// <para>
/// A numbered key is the exception: which numbers were taken is described with the terminal, so from <see cref="DescribingAsync"/>
/// on it waits. Written here after that, it could be typed again there (tests/Statewalk/models/typed-once.kdl).
/// </para>
/// </summary>
internal sealed class HandoverGate
{
    private enum State { Open, Closed, Described, LettingGo, PassingOn }

    private readonly object _gate = new();
    private readonly Dictionary<long, (HandoverRule Rule, string Name)> _running = [];
    private long[] _overdue = [];
    private State _state = State.Open;
    private long _next;
    private int _unsettled;
    private int _held;
    private TaskCompletionSource _changed = NewSignal();
    private TaskCompletionSource _settled = NewSignal();

    /// <summary>
    /// How long numbered keys wait after the terminals were described, all of them together: they stand behind one another.
    /// The window sends a refused key again, and asks the user first once it is old or another program is in front,
    /// which nobody would do for one that lies here.
    /// </summary>
    internal TimeSpan KeyWait { get; init; } = TimeSpan.FromSeconds(3);

    private long _keysHeldUntil;

    private TimeSpan KeyTimeLeft()
    {
        lock (_gate) return TimeSpan.FromMilliseconds(Math.Max(0, _keysHeldUntil - Environment.TickCount64));
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Requests waiting now, or being passed on.</summary>
    internal int Unsettled { get { lock (_gate) return _unsettled; } }

    /// <summary>How many requests have waited since the gate last closed.</summary>
    internal int HeldSinceClose { get { lock (_gate) return _held; } }

    /// <summary>
    /// Serves a request here with <paramref name="serve"/>, or once the successor serves settles it with
    /// <paramref name="passOn"/>; waits while it is not decided which. <paramref name="name"/> (the method) is for the log.
    /// Numbered keys wait until <see cref="KeyWait"/> after the terminals were described, then <paramref name="tooLong"/> refuses it.
    /// </summary>
    public async Task RunAsync(HandoverRule rule, string name, Func<Task> serve, Func<Task> passOn, Func<Task>? tooLong = null)
    {
        if (rule == HandoverRule.Here)
        {
            await serve().ConfigureAwait(false);
            return;
        }

        var waited = false;
        long ticket;
        while (true)
        {
            Task? decision;
            lock (_gate)
            {
                if (IsServedLocked(rule))
                {
                    // Also one that waited: from here it is a request like any other, which the next hand-over waits for.
                    if (waited) SettledOneLocked();
                    _running[ticket = _next++] = (rule, name);
                    break;
                }
                if (!waited)
                {
                    waited = true;
                    _unsettled++;
                    if (_state != State.PassingOn) _held++;
                }
                decision = _state == State.PassingOn ? null : _changed.Task;
            }
            if (decision is not null)
            {
                if (rule != HandoverRule.HereUntilDescribed || tooLong is null)
                {
                    await decision.ConfigureAwait(false);
                    continue;
                }
                try { await decision.WaitAsync(KeyTimeLeft()).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    try { await tooLong().ConfigureAwait(false); }
                    finally { lock (_gate) SettledOneLocked(); }
                    return;
                }
                continue;
            }
            try { await passOn().ConfigureAwait(false); }
            finally { lock (_gate) SettledOneLocked(); }
            return;
        }

        try
        {
#if STATEWALK_SEAMS
            StatewalkSeams.At("handover.admitted");
#endif
            await serve().ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _running.Remove(ticket);
                Signal(ref _settled);
            }
        }
    }

    private bool IsServedLocked(HandoverRule rule) => _state switch
    {
        State.Open => true,
        State.Closed => IsOfTerminals(rule) || rule == HandoverRule.HereUntilDescribed,
        State.Described => IsOfTerminals(rule),
        _ => false,
    };

    private void SettledOneLocked()
    {
        _unsettled--;
        Signal(ref _settled);
    }

    /// <summary>
    /// From here on no request that changes what is handed over is served. Returns once those under way are done, or after
    /// <paramref name="bound"/>; the names of those that had to be done and are not (empty: go on). The gate stays closed
    /// either way, until <see cref="Reopen"/> or <see cref="PassOn"/>.
    /// </summary>
    public async Task<IReadOnlyList<string>> CloseAsync(TimeSpan bound)
    {
        lock (_gate)
        {
            _state = State.Closed;
            _held = 0;
        }
        // A spawn is waited for too, so that its terminal moves; one that takes longer is cut off, as it always was.
        await WaitAsync(() => !_running.Values.Any(r => r.Rule is HandoverRule.PassOn or HandoverRule.StartThere), bound).ConfigureAwait(false);
        lock (_gate)
        {
            var late = _running.Where(r => r.Value.Rule == HandoverRule.PassOn).ToList();
            _overdue = [.. late.Select(r => r.Key)];
            return late.Select(r => r.Value.Name).Order(StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>
    /// Waits, at most <paramref name="bound"/>, until the requests the last <see cref="CloseAsync"/> named have ended; others that
    /// came since do not count. True: closing again will not find them.
    /// </summary>
    public Task<bool> OverdueDoneAsync(TimeSpan bound) => WaitAsync(() => !_overdue.Any(_running.ContainsKey), bound);

    /// <summary>Served here for as long as this daemon has the terminals.</summary>
    private static bool IsOfTerminals(HandoverRule rule) => rule is HandoverRule.HereThenPassOn or HandoverRule.HereThenHangUp;

    /// <summary>
    /// The terminals are about to be described: no numbered key is written here from now on. Returns once those under way are done,
    /// or after <paramref name="bound"/> (false: one is still being written, and the record says that it is not known).
    /// </summary>
    public Task<bool> DescribingAsync(TimeSpan bound)
    {
        lock (_gate)
        {
            _state = State.Described;
            _keysHeldUntil = Environment.TickCount64 + (long)KeyWait.TotalMilliseconds;
        }
        return WaitAsync(() => !_running.Values.Any(r => r.Rule == HandoverRule.HereUntilDescribed), bound);
    }

    /// <summary>
    /// The successor has the terminals, and this daemon is about to forget them: no request for one is served here from now on.
    /// Returns once those under way are done, or after <paramref name="bound"/> (false: one still runs, and may not find its
    /// terminal). <see cref="PassOn"/> comes next.
    /// </summary>
    public Task<bool> LetGoAsync(TimeSpan bound)
    {
        lock (_gate) _state = State.LettingGo;
        return WaitAsync(() => !_running.Values.Any(r => IsOfTerminals(r.Rule) || r.Rule == HandoverRule.HereUntilDescribed), bound);
    }

    /// <summary>The hand-over did not happen: what waited is served here.</summary>
    public void Reopen() => Decide(State.Open);

    /// <summary>The successor serves: what waited, and what still comes, is passed on to it.</summary>
    public void PassOn() => Decide(State.PassingOn);

    private void Decide(State state)
    {
        lock (_gate)
        {
            if (_state == State.Open && state == State.Open) return;
            _state = state;
            Signal(ref _changed);
        }
    }

    /// <summary>Waits until everything that waited has been passed on and answered, at most <paramref name="bound"/>.</summary>
    public Task<bool> SettledAsync(TimeSpan bound) => WaitAsync(() => _unsettled == 0, bound);

    /// <summary>Waits (bounded) until <paramref name="done"/>, read under the lock, holds.</summary>
    private async Task<bool> WaitAsync(Func<bool> done, TimeSpan bound)
    {
        using var over = new CancellationTokenSource(bound);
        while (true)
        {
            Task settled;
            lock (_gate)
            {
                if (done()) return true;
                settled = _settled.Task;
            }
            try { await settled.WaitAsync(over.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }
    }

    private static void Signal(ref TaskCompletionSource signal)
    {
        signal.TrySetResult();
        signal = NewSignal();
    }
}
