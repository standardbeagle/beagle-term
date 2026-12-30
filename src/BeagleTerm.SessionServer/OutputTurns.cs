using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Whose output goes to a window next, on one connection. What answers a key goes at once, up to <see cref="AfterAKey"/> of it; all
/// other output takes turns, one piece for each terminal, while the link has room (<see cref="LinkWindow"/>). Everything else the
/// session server writes goes at once and is counted. Off until the window has been told to say what it receives (<see cref="Start"/>): an older window never says it.
/// </summary>
internal sealed class OutputTurns(TimeProvider clock)
{
    /// <summary>The window is told: from the next line on, say what you receive (<see cref="ReceivedMethod"/>).</summary>
    internal const string CountMethod = "$/countReceived";
    /// <summary><c>{bytes}</c>: received since the last time, line ends included.</summary>
    internal const string ReceivedMethod = "$/received";
    /// <summary>The parameter of <c>health</c> by which a window offers it.</summary>
    internal const string Param = "countReceived";

    /// <summary>
    /// So much of the output of the terminal typed in goes at once after each key, before compression: an echo, or a screen drawn
    /// anew. A program that goes on writing takes turns from there, or it would keep every other terminal waiting for ever.
    /// </summary>
    internal const int AfterAKey = 16 * 1024;

    /// <summary>A window that says nothing for so long while output waits for it is not waited for until it speaks again.</summary>
    internal static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(10);

    private readonly Lock _lock = new();
    private readonly LinkWindow _link = new(clock);
    private readonly List<(string Terminal, int Bytes, TaskCompletionSource<bool> Turn)> _waiting = [];
    private string? _typedIn;
    private int _atOnce; // of the terminal typed in, since the last key
    private bool _on, _silent;
    private bool _taken; // a turn was given, and its output has not been written yet
    private long _receivedAt, _waitingSince;
    private ITimer? _silence;

    /// <summary>Bytes the window has not said it received (tests).</summary>
    internal long OnItsWay { get { lock (_lock) return _link.OnItsWay; } }
    internal int Waiting { get { lock (_lock) return _waiting.Count; } }

    internal void Start()
    {
        lock (_lock) (_on, _receivedAt) = (true, clock.GetTimestamp());
    }

    /// <summary>The user typed in <paramref name="terminal"/>. A program's own question answered by its window is not typing.</summary>
    internal void TypedIn(string terminal)
    {
        TaskCompletionSource<bool>? turn = null;
        lock (_lock)
        {
            (_typedIn, _atOnce) = (terminal, AfterAKey);
            turn = TakeTypedInLocked();
        }
        turn?.TrySetResult(false);
    }

    // Its own flood must not stand in front of its echo either: twice what the others may have on the way.
    private bool GoesAtOnceLocked(string terminal, int bytes)
    {
        if (terminal != _typedIn || _atOnce <= 0 || _link.OnItsWay >= 2 * _link.Size) return false;
        _atOnce -= bytes;
        return true;
    }

    private TaskCompletionSource<bool>? TakeTypedInLocked()
    {
        var at = _waiting.FindIndex(w => w.Terminal == _typedIn);
        if (at < 0 || !GoesAtOnceLocked(_waiting[at].Terminal, _waiting[at].Bytes)) return null;
        var turn = _waiting[at].Turn;
        _waiting.RemoveAt(at);
        return turn;
    }

    /// <summary>
    /// Completes when <paramref name="terminal"/> may write one piece of output; true: in turn, and <see cref="Written"/> must follow.
    /// Once <paramref name="stop"/> is cancelled it waits no longer and the piece goes at once: its reader is to end, and what it has
    /// read must be written first.
    /// </summary>
    internal async Task<bool> TakeAsync(string terminal, int bytes, CancellationToken stop)
    {
        var turn = Take(terminal, bytes);
        if (turn.IsCompleted) return await turn;
        using var _ = stop.Register(() => LetGo(turn));
        return await turn;
    }

    private void LetGo(Task<bool> turn)
    {
        TaskCompletionSource<bool>? mine = null;
        lock (_lock)
        {
            var at = _waiting.FindIndex(w => w.Turn.Task == turn);
            if (at < 0) return; // it has its turn
            mine = _waiting[at].Turn;
            _waiting.RemoveAt(at);
        }
        mine.TrySetResult(false);
    }

    /// <inheritdoc cref="TakeAsync"/>
    internal Task<bool> Take(string terminal, int bytes)
    {
        lock (_lock)
        {
            if (!_on || _silent || GoesAtOnceLocked(terminal, bytes)) return Task.FromResult(false);
            if (!_taken && _waiting.Count == 0 && _link.HasRoom)
            {
                _taken = true;
                return Task.FromResult(true);
            }
            if (_waiting.Count == 0)
            {
                _waitingSince = clock.GetTimestamp();
                _silence ??= clock.CreateTimer(_ => CallbackGuard.Run("silent window", m => ServerLog.Log(m), StopWaitingIfSilent),
                    null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _silence.Change(SilenceLimit, Timeout.InfiniteTimeSpan);
            }
            var turn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Add((terminal, bytes, turn));
            return turn.Task;
        }
    }

    private void StopWaitingIfSilent()
    {
        List<TaskCompletionSource<bool>> all;
        lock (_lock)
        {
            if (_waiting.Count == 0) return;
            var left = SilenceLimit - clock.GetElapsedTime(Math.Max(_receivedAt, _waitingSince));
            if (left > TimeSpan.Zero)
            {
                _silence?.Change(left, Timeout.InfiniteTimeSpan);
                return;
            }
            _silent = true;
            all = TakeAllLocked();
        }
        ServerLog.Log($"a window did not say what it received for {SilenceLimit.TotalSeconds:0}s; its output does not wait until it does");
        foreach (var turn in all) turn.TrySetResult(false);
    }

    private List<TaskCompletionSource<bool>> TakeAllLocked()
    {
        var all = _waiting.ConvertAll(w => w.Turn);
        _waiting.Clear();
        return all;
    }

    /// <summary>A line is about to be written, whosever it is.</summary>
    internal void Sending(int bytes)
    {
        lock (_lock) if (_on) _link.Send(bytes);
    }

    /// <summary>The output a turn was taken for is written, or will not be.</summary>
    internal void Written()
    {
        lock (_lock) _taken = false;
        GiveTurns();
    }

    internal void Received(long bytes)
    {
        lock (_lock)
        {
            if (!_on || bytes <= 0) return;
            _link.ReceivedMore(bytes);
            _receivedAt = clock.GetTimestamp();
            _silent = false; // what was written meanwhile has been counted
        }
        GiveTurns();
    }

    /// <summary>Nobody waits any more: the connection has ended.</summary>
    internal void End()
    {
        List<TaskCompletionSource<bool>> all;
        lock (_lock)
        {
            _on = false;
            _silence?.Dispose();
            _silence = null;
            all = TakeAllLocked();
        }
        foreach (var turn in all) turn.TrySetResult(false);
    }

    private void GiveTurns()
    {
        TaskCompletionSource<bool>? typed, next = null;
        lock (_lock)
        {
            typed = TakeTypedInLocked();
            if (!_taken && _waiting.Count > 0 && _link.HasRoom)
            {
                next = _waiting[0].Turn;
                _waiting.RemoveAt(0);
                _taken = true;
            }
        }
        typed?.TrySetResult(false);
        next?.TrySetResult(true);
    }
}
