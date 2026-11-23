namespace BeagleTerm.SessionServer;

/// <summary>
/// tmux <c>wait-for</c> channels, which the fake tmux used to answer as a no-op. tmux's own rules:
/// <list type="bullet">
/// <item><description><c>wait-for -S ch</c> wakes every waiter; with none waiting, the channel is
/// marked woken and the NEXT wait returns at once (a signal is never lost to a race).</description></item>
/// <item><description><c>wait-for ch</c> waits for a signal.</description></item>
/// <item><description><c>-L</c> / <c>-U</c> lock and unlock; a lock is handed to waiters in
/// order. A lock whose holder died stays held until the daemon restarts — as in tmux.</description></item>
/// </list>
/// A channel with nothing pending is forgotten, so the count is bounded by what is in use.
/// </summary>
internal sealed class WaitChannels
{
    internal const int MaxChannels = 256;
    internal const int MaxNameChars = 64;

    internal enum Outcome { Ok, TimedOut, TooMany, NotLocked }

    private sealed class Channel
    {
        public bool Woken;
        public int Waiters;
        public TaskCompletionSource Signal = NewSignal();
        public bool Locked;
        public readonly LinkedList<TaskCompletionSource> LockWaiters = new();
        public bool Idle => !Woken && Waiters == 0 && !Locked && LockWaiters.Count == 0;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Channel> _channels = new(StringComparer.Ordinal);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>A channel name: 1-64 of letters, digits and <c>._-:</c>.</summary>
    internal static bool IsValidName(string? name) =>
        name is { Length: > 0 and <= MaxNameChars } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':');

    private Channel? GetOrAdd(string name)
    {
        if (_channels.TryGetValue(name, out var ch)) return ch;
        if (_channels.Count >= MaxChannels) return null;
        return _channels[name] = new Channel();
    }

    private void ForgetIfIdle(string name, Channel ch)
    {
        if (ch.Idle && _channels.TryGetValue(name, out var current) && ReferenceEquals(current, ch)) _channels.Remove(name);
    }

    public Outcome Signal(string name)
    {
        TaskCompletionSource? wake = null;
        lock (_lock)
        {
            if (GetOrAdd(name) is not { } ch) return Outcome.TooMany;
            if (ch.Waiters > 0)
            {
                wake = ch.Signal;
                ch.Signal = NewSignal();
                ch.Waiters = 0;
                ch.Woken = false;
            }
            else
            {
                ch.Woken = true;
            }
            ForgetIfIdle(name, ch);
        }
        wake?.TrySetResult();
        return Outcome.Ok;
    }

    public async Task<Outcome> WaitAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        Task signal;
        Channel ch;
        lock (_lock)
        {
            if (GetOrAdd(name) is not { } c) return Outcome.TooMany;
            ch = c;
            if (ch.Woken)
            {
                ch.Woken = false;
                ForgetIfIdle(name, ch);
                return Outcome.Ok;
            }
            ch.Waiters++;
            signal = ch.Signal.Task;
        }
        try
        {
            await signal.WaitAsync(timeout, ct).ConfigureAwait(false);
            return Outcome.Ok;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            lock (_lock)
            {
                // Woken at the same instant: the signal counted us, so we were woken.
                if (signal.IsCompletedSuccessfully) return Outcome.Ok;
                if (ch.Waiters > 0) ch.Waiters--;
                ForgetIfIdle(name, ch);
            }
            if (ex is OperationCanceledException) throw;
            return Outcome.TimedOut;
        }
    }

    public async Task<Outcome> LockAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        TaskCompletionSource mine;
        LinkedListNode<TaskCompletionSource> node;
        Channel ch;
        lock (_lock)
        {
            if (GetOrAdd(name) is not { } c) return Outcome.TooMany;
            ch = c;
            if (!ch.Locked)
            {
                ch.Locked = true;
                return Outcome.Ok;
            }
            mine = NewSignal();
            node = ch.LockWaiters.AddLast(mine);
        }
        try
        {
            await mine.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            return Outcome.Ok;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            lock (_lock)
            {
                // Handed the lock as we gave up: give it on rather than leak it.
                if (mine.Task.IsCompletedSuccessfully) HandOnLocked(name, ch);
                else if (node.List is not null) ch.LockWaiters.Remove(node);
                ForgetIfIdle(name, ch);
            }
            if (ex is OperationCanceledException) throw;
            return Outcome.TimedOut;
        }
    }

    public Outcome Unlock(string name)
    {
        lock (_lock)
        {
            if (!_channels.TryGetValue(name, out var ch) || !ch.Locked) return Outcome.NotLocked;
            HandOnLocked(name, ch);
            return Outcome.Ok;
        }
    }

    /// <summary>The holder lets go: the next waiter holds it now, or nobody does.</summary>
    private void HandOnLocked(string name, Channel ch)
    {
        if (ch.LockWaiters.First is { } next)
        {
            ch.LockWaiters.RemoveFirst();
            next.Value.TrySetResult(); // stays locked: ownership moves to that waiter
        }
        else
        {
            ch.Locked = false;
            ForgetIfIdle(name, ch);
        }
    }

    /// <summary>Test seam.</summary>
    internal int Count { get { lock (_lock) return _channels.Count; } }
}
