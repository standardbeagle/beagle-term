namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// Reads that go on behind an answer which has gone out: the line they wait in, and the readers that work it off
/// (tests/Statewalk/models/checked/project-overview-reads.kdl). It reads what it is asked for and nothing else, and keeps nothing.
/// <list type="bullet">
/// <item>One thing is in line once. What is asked for as urgent, or has waited <see cref="Patience"/>, goes first; then whoever waits longest.</item>
/// <item>A refresh is served by a read that starts after it: asked while its thing is being read, it takes another turn.</item>
/// <item>One place (a repository, a folder) is read once at a time, so one that hangs holds one reader and not all of them.</item>
/// <item>A read that has not ended by the limit is given up: its reader goes on, those in line for its place have had their
/// turn, and the place is left alone until that read ends after all.</item>
/// <item>Once the line is disposed, nothing in it is started.</item>
/// </list>
/// </summary>
/// <param name="read">Reads one thing; its token ends with the limit and with the line.</param>
/// <param name="placeOf">Where a thing is read.</param>
internal sealed class ReadLine<T>(int maxReads, TimeSpan limit, TimeProvider time, Func<T, ReadLine<T>.Turn, CancellationToken, Task> read,
    Func<T, string> placeOf, IEqualityComparer<T>? same = null) : IAsyncDisposable where T : notnull
{
    /// <summary>One that has waited this long goes with the urgent ones, so that those cannot keep it out for good.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    internal readonly record struct Turn(bool Urgent, bool Refresh);

    private readonly record struct Waiting(DateTimeOffset Since, long Order, Turn Turn);

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<T, Waiting> _line = new(same);
    private readonly HashSet<T> _running = new(same);
    /// <summary>Those a read runs in, a given-up one too.</summary>
    private readonly HashSet<string> _busy = new(StringComparer.Ordinal);
    private readonly HashSet<string> _givenUp = new(StringComparer.Ordinal);
    private readonly List<Task> _readers = [];
    private int _reading;
    private long _order;
    private bool _stopped;

    /// <summary>Puts these in line, in this order, and starts reading.</summary>
    public void Ask(IEnumerable<(T What, bool Urgent)> asked, bool refresh = false)
    {
        lock (_gate)
        {
            if (_stopped) return;
            foreach (var (what, urgent) in asked)
            {
                if (_line.TryGetValue(what, out var waiting)) _line[what] = waiting with { Turn = new Turn(urgent, waiting.Turn.Refresh || refresh) };
                // A read that runs answers a plain ask; it may have looked before whatever a refresh is about.
                else if ((refresh || !_running.Contains(what)) && !_givenUp.Contains(placeOf(what)))
                    _line[what] = new Waiting(time.GetUtcNow(), _order++, new Turn(urgent, refresh));
            }
            _readers.RemoveAll(r => r.IsCompleted);
            for (var free = Math.Min(maxReads - _reading, _line.Count); free > 0; free--)
            {
                _reading++;
                _readers.Add(Task.Run(WorkOffAsync));
            }
        }
    }

    /// <summary>Whether it is being read or in line for it.</summary>
    public bool IsComing(T what) { lock (_gate) return _line.ContainsKey(what) || _running.Contains(what); }

    /// <summary>Done when the readers that run now have worked off the line.</summary>
    internal Task Idle { get { lock (_gate) return Task.WhenAll(_readers); } }

    private async Task WorkOffAsync()
    {
        while (Next() is { } next)
        {
            var place = placeOf(next.What);
            var hangs = await ReadAsync(next.What, next.Turn).ConfigureAwait(false);
            lock (_gate)
            {
                _running.Remove(next.What);
                if (hangs is null)
                {
                    _busy.Remove(place);
                    continue;
                }
                _givenUp.Add(place);
                foreach (var what in _line.Keys.Where(w => placeOf(w) == place).ToList()) _line.Remove(what);
            }
            _ = hangs.ContinueWith(ended =>
            {
                _ = ended.Exception;
                lock (_gate)
                {
                    _busy.Remove(place);
                    _givenUp.Remove(place);
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    /// <summary>The next turn, taken; null ends the reader that asks.</summary>
    private (T What, Turn Turn)? Next()
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            var free = _stopped ? [] : _line.Where(t => !_busy.Contains(placeOf(t.Key))).ToList();
            if (free.Count == 0)
            {
                _reading--;
                return null;
            }
            var (what, waiting) = free.MinBy(t => (t.Value.Turn.Urgent || now - t.Value.Since >= Patience ? 0 : 1, t.Value.Order));
            _line.Remove(what);
            _running.Add(what);
            _busy.Add(placeOf(what));
            return (what, waiting.Turn);
        }
    }

    /// <summary>The read itself where it was given up and still runs; null when it ended.</summary>
    private async Task<Task?> ReadAsync(T what, Turn turn)
    {
        using var end = new CancellationTokenSource(limit, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, end.Token);
        var ct = either.Token;
        // One that blocks its thread (a program does not even start in a folder that hangs) is given up from outside.
        var reading = Task.Run(() => read(what, turn, ct), CancellationToken.None);
        try { await reading.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return reading; }
        catch (Exception ex) { ServerLog.Log($"project work: a read behind an answer ended with {ex.GetType().Name}"); }
        return null;
    }

    /// <summary>Empties the line and returns when no reader runs. A read that hangs, nobody waits for.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _stopped = true;
            _line.Clear();
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        await Idle.ConfigureAwait(false);
    }
}
