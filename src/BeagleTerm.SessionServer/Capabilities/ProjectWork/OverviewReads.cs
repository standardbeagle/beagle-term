namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// Reads behind <c>project.overview</c> what its answer found old, after the answer has gone out (<see cref="ReadLine{T}"/>).
/// Only an ask puts a repository in line, so nothing is read while nobody asks; the line an ask left is still worked off after it.
/// Those with something under way go first, then the longest unread. A read that failed has had its turn; the next ask after the
/// age limit tries again. Where a login's requests are used up, or the share of them such reads may have, <see cref="GitHubRepos"/>
/// says so without reading.
/// </summary>
internal sealed class OverviewReads : IAsyncDisposable
{
    /// <summary>How old a read may be before an ask has it done again, where something is under way and elsewhere.</summary>
    internal static readonly TimeSpan UnderWayEvery = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan OthersEvery = TimeSpan.FromMinutes(5);
    /// <summary>Longer than all the programs one read starts are given together.</summary>
    internal static readonly TimeSpan ReadLimit = TimeSpan.FromMinutes(10);
    internal const int MaxReads = 2;

    private readonly HostWork _host;
    /// <summary>By repository address: several projects can have one.</summary>
    private readonly ReadLine<string> _line;

    public OverviewReads(HostWork host)
    {
        _host = host;
        _line = new ReadLine<string>(MaxReads, ReadLimit, host.Time, ReadAsync, origin => origin.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Puts in line what is due, and starts reading.</summary>
    public void Ask(IEnumerable<(string Origin, bool UnderWay)> repositories, bool refresh)
    {
        // Two projects of one repository are one read, under way when either is.
        var asked = repositories.GroupBy(r => r.Origin, r => r.UnderWay, StringComparer.OrdinalIgnoreCase).Select(g => (Origin: g.Key, UnderWay: g.Any(u => u)));
        _line.Ask([.. asked.Where(r => refresh || IsOld(r.Origin, r.UnderWay)).OrderBy(r => _host.GitHub.Peek(r.Origin)?.ReadAt ?? 0)], refresh);
    }

    /// <summary>Whether a repository is being read or in line for it.</summary>
    public bool IsReading(string origin) => _line.IsComing(origin);

    private bool IsOld(string origin, bool underWay)
    {
        var every = underWay ? UnderWayEvery : OthersEvery;
        return _host.GitHub.IsOlder(origin, every) || _host.Tasks.IsOlder(origin, every);
    }

    /// <summary>
    /// Ends when both reads have, and not with the token: they are shared, so they go on when this one is given up, and the line has
    /// to know that its repository is still being read.
    /// </summary>
    private Task ReadAsync(string origin, ReadLine<string>.Turn turn, CancellationToken ct)
    {
        var every = turn.Urgent ? UnderWayEvery : OthersEvery;
        return Task.WhenAll(
            turn.Refresh || _host.GitHub.IsOlder(origin, every) ? _host.GitHub.BackgroundAsync(origin, turn.Refresh) : Task.CompletedTask,
            turn.Refresh || _host.Tasks.IsOlder(origin, every) ? _host.Tasks.ReadAsync(origin, turn.Refresh, CancellationToken.None) : Task.CompletedTask);
    }

    public ValueTask DisposeAsync() => _line.DisposeAsync();
}
