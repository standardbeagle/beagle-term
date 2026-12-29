using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Whose output goes to a window next, on one connection. The terminal the user types in goes at once; the others take turns, one
/// piece of output each, while the link has room (<see cref="LinkWindow"/>). Everything else the session server writes goes at once and
/// is counted. Off until the window has been told to say what it receives (<see cref="Start"/>): an older window never says it.
/// </summary>
internal sealed class OutputTurns(TimeProvider clock)
{
    /// <summary>The window is told: from the next line on, say what you receive (<see cref="ReceivedMethod"/>).</summary>
    internal const string CountMethod = "$/countReceived";
    /// <summary><c>{bytes}</c>: received since the last time, line ends included.</summary>
    internal const string ReceivedMethod = "$/received";
    /// <summary>The parameter of <c>health</c> by which a window offers it.</summary>
    internal const string Param = "countReceived";

    /// <summary>A window that says nothing for so long while output waits for it is not waited for again on this connection.</summary>
    internal static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(10);

    private readonly Lock _lock = new();
    private readonly LinkWindow _link = new(clock);
    private readonly List<(string Terminal, TaskCompletionSource<bool> Turn)> _waiting = [];
    private string? _typedIn;
    private bool _on;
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
            _typedIn = terminal;
            var at = _waiting.FindIndex(w => w.Terminal == terminal);
            if (at >= 0 && TypedInHasRoomLocked)
            {
                turn = _waiting[at].Turn;
                _waiting.RemoveAt(at);
            }
        }
        turn?.TrySetResult(false);
    }

    // Its own flood must not stand in front of its echo either: twice what the others may have on the way.
    private bool TypedInHasRoomLocked => _link.OnItsWay < 2 * _link.Size;

    /// <summary>Completes when <paramref name="terminal"/> may write one piece of output; true: in turn, and <see cref="Written"/> must follow.</summary>
    internal Task<bool> Take(string terminal)
    {
        lock (_lock)
        {
            if (!_on || (terminal == _typedIn && TypedInHasRoomLocked)) return Task.FromResult(false);
            if (!_taken && _waiting.Count == 0 && _link.HasRoom)
            {
                _taken = true;
                return Task.FromResult(true);
            }
            if (_waiting.Count == 0) _waitingSince = clock.GetTimestamp();
            _silence ??= clock.CreateTimer(_ => CallbackGuard.Run("silent window", m => ServerLog.Log(m), EndIfSilent), null, SilenceLimit, SilenceLimit);
            var turn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Add((terminal, turn));
            return turn.Task;
        }
    }

    private void EndIfSilent()
    {
        lock (_lock)
            if (_waiting.Count == 0 || clock.GetElapsedTime(Math.Max(_receivedAt, _waitingSince)) < SilenceLimit) return;
        ServerLog.Log($"a window did not say what it received for {SilenceLimit.TotalSeconds:0}s; its output no longer waits for that");
        End();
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
        }
        GiveTurns();
    }

    /// <summary>Nobody waits any more: the connection has ended, or its window says nothing.</summary>
    internal void End()
    {
        List<(string, TaskCompletionSource<bool> Turn)> all;
        lock (_lock)
        {
            _on = false;
            _silence?.Dispose();
            _silence = null;
            all = [.. _waiting];
            _waiting.Clear();
        }
        foreach (var (_, turn) in all) turn.TrySetResult(false);
    }

    private void GiveTurns()
    {
        TaskCompletionSource<bool>? typed = null, next = null;
        lock (_lock)
        {
            var at = _waiting.FindIndex(w => w.Terminal == _typedIn);
            if (at >= 0 && TypedInHasRoomLocked)
            {
                typed = _waiting[at].Turn;
                _waiting.RemoveAt(at);
            }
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
