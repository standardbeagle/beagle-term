namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// Reads behind <c>project.overview</c> what its answer found old, after the answer has gone out. Only an ask puts a
/// repository in line, so nothing is read while nobody asks; the line an ask left is still worked off after it
/// (tests/Statewalk/models/checked/project-overview-reads.kdl).
/// <list type="bullet">
/// <item>At most <see cref="MaxReads"/> repositories are read at a time, each by one read, those with something under way first.</item>
/// <item>A refresh is served by a read that starts after it: asked while its repository is being read, it takes another turn.</item>
/// <item>A read that failed has had its turn; the next ask after the age limit tries again. Where a login's requests are
/// used up, or the share of them such reads may have, <see cref="GitHubRepos"/> says so without reading.</item>
/// <item>Once the daemon stops, nothing in line is started.</item>
/// </list>
/// </summary>
internal sealed class OverviewReads(HostWork host) : IAsyncDisposable
{
    /// <summary>How old a read may be before an ask has it done again, where something is under way and elsewhere.</summary>
    internal static readonly TimeSpan UnderWayEvery = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan OthersEvery = TimeSpan.FromMinutes(5);
    internal const int MaxReads = 2;

    private sealed class Turn
    {
        public required DateTimeOffset Since { get; init; }
        public required long Order { get; init; }
        public bool UnderWay { get; set; }
        public bool Refresh { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>By repository address: several projects can have one.</summary>
    private readonly Dictionary<string, Turn> _line = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);
    private int _readers;
    private long _order;
    private bool _stopped;

    /// <summary>Puts in line what is due, and starts reading.</summary>
    public void Ask(IEnumerable<(string Origin, bool UnderWay)> repositories, bool refresh)
    {
        // Two projects of one repository are one read, under way when either is.
        var asked = repositories.GroupBy(r => r.Origin, r => r.UnderWay, StringComparer.OrdinalIgnoreCase).Select(g => (Origin: g.Key, UnderWay: g.Any(u => u)))
            .Select(r => (r.Origin, r.UnderWay, Due: refresh || Due(r.Origin, r.UnderWay))).ToList();
        lock (_gate)
        {
            if (_stopped) return;
            foreach (var (origin, underWay, due) in asked)
            {
                if (_line.TryGetValue(origin, out var waiting))
                {
                    waiting.UnderWay = underWay;
                    waiting.Refresh |= refresh;
                }
                // A read that runs answers a plain ask; it may have looked before whatever a refresh is about.
                else if (due && (refresh || !_running.Contains(origin)))
                    _line[origin] = new Turn { Since = host.Time.GetUtcNow(), Order = _order++, UnderWay = underWay, Refresh = refresh };
            }
            for (var free = Math.Min(MaxReads - _readers, _line.Count); free > 0; free--)
            {
                _readers++;
                _ = Task.Run(ReadLineAsync);
            }
        }
    }

    /// <summary>Whether a repository is being read or in line for it.</summary>
    public bool IsReading(string origin) { lock (_gate) return _line.ContainsKey(origin) || _running.Contains(origin); }

    private bool Due(string origin, bool underWay)
    {
        var every = underWay ? UnderWayEvery : OthersEvery;
        return host.GitHub.IsOlder(origin, every) || host.Tasks.IsOlder(origin, every);
    }

    private async Task ReadLineAsync()
    {
        while (Next() is { } next)
        {
            try
            {
                var every = next.Turn.UnderWay ? UnderWayEvery : OthersEvery;
                await Task.WhenAll(
                    next.Turn.Refresh || host.GitHub.IsOlder(next.Origin, every) ? host.GitHub.BackgroundAsync(next.Origin, next.Turn.Refresh, _stop.Token) : Task.CompletedTask,
                    next.Turn.Refresh || host.Tasks.IsOlder(next.Origin, every) ? host.Tasks.ReadAsync(next.Origin, next.Turn.Refresh, _stop.Token) : Task.CompletedTask)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex) { ServerLog.Log($"project overview: a read ended with {ex.GetType().Name}"); }
            lock (_gate) _running.Remove(next.Origin);
        }
    }

    /// <summary>The next turn, taken; null ends the reader that asks.</summary>
    private (string Origin, Turn Turn)? Next()
    {
        lock (_gate)
        {
            var now = host.Time.GetUtcNow();
            // One that has waited as long as a read may be old goes with the first, so that busy projects cannot keep it out for good.
            var next = _stopped ? default : _line.Where(t => !_running.Contains(t.Key))
                .OrderBy(t => t.Value.UnderWay || now - t.Value.Since >= OthersEvery ? 0 : 1).ThenBy(t => t.Value.Order).FirstOrDefault();
            if (next.Key is null)
            {
                _readers--;
                if (_stopped && _readers == 0) _ended.TrySetResult();
                return null;
            }
            _line.Remove(next.Key);
            _running.Add(next.Key);
            return (next.Key, next.Value);
        }
    }

    /// <summary>Drops the line and returns when no reader runs. What a program it started still reads, nobody waits for.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _stopped = true;
            _line.Clear();
            if (_readers == 0) _ended.TrySetResult();
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        await _ended.Task.ConfigureAwait(false);
    }
}
