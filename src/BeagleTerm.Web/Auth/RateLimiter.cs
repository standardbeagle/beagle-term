namespace BeagleTerm.Web.Auth;

/// <summary>
/// A sliding-window limit: at most <c>limit</c> takes per key per <c>window</c>. Bounded: it tracks at most
/// <see cref="MaxKeys"/> keys, pruning the idle ones first; past that every take is refused (fail closed),
/// so a stream of invented keys costs memory once and then nothing.
/// </summary>
internal sealed class RateLimiter
{
    public const int MaxKeys = 4096;

    private readonly int _limit;
    private readonly TimeSpan _window;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, Queue<DateTimeOffset>> _takes = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public RateLimiter(int limit, TimeSpan window, TimeProvider time)
    {
        _limit = limit;
        _window = window;
        _time = time;
    }

    /// <summary>Takes one for <paramref name="key"/>; false (and how long to wait) when it is at its limit.</summary>
    public bool TryTake(string key, out TimeSpan retryAfter)
    {
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (!_takes.TryGetValue(key, out var q))
            {
                if (_takes.Count >= MaxKeys) Prune(now);
                if (_takes.Count >= MaxKeys)
                {
                    retryAfter = _window;
                    return false;
                }
                _takes[key] = q = new Queue<DateTimeOffset>();
            }
            while (q.Count > 0 && now - q.Peek() >= _window) q.Dequeue();
            if (q.Count >= _limit)
            {
                retryAfter = _window - (now - q.Peek());
                if (retryAfter < TimeSpan.FromSeconds(1)) retryAfter = TimeSpan.FromSeconds(1);
                return false;
            }
            q.Enqueue(now);
            retryAfter = TimeSpan.Zero;
            return true;
        }
    }

    /// <summary>Drops every key with no take inside the window. Called by the host's sweep.</summary>
    public void Prune() { lock (_lock) Prune(_time.GetUtcNow()); }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, q) in _takes.ToArray())
        {
            while (q.Count > 0 && now - q.Peek() >= _window) q.Dequeue();
            if (q.Count == 0) _takes.Remove(key);
        }
    }

    internal int KeyCount { get { lock (_lock) return _takes.Count; } }
}
