using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>
/// The work of this host's GitHub repositories: one cached read per repository, however many windows and agents ask.
///
/// <list type="bullet">
/// <item>An answer younger than <see cref="Fresh"/> is given as it is.</item>
/// <item>After that GitHub is asked whether any pull request or issue changed, with a conditional request that costs
/// nothing when none did. The work is read again when one did, when a check or a merge queue is under way (their progress
/// changes no pull request) or checks are about to start, and at least every <see cref="FullEvery"/>: a finished check that
/// is run again shows by then.</item>
/// <item>A login's points are its owner's: below <see cref="KeepPoints"/> of them reading pauses until GitHub fills them up.</item>
/// <item>Where reads find a check or a merge queue the same each time, those nobody waits for come further and further apart, and
/// once it is stalled (<see cref="WorkStages.IsStalled"/>) it is not under way any more (<see cref="GitHubPullRequest.StillSince"/>).</item>
/// <item>The pull requests past the first page are read every <see cref="FurtherEvery"/> at most, whoever asks, and kept in between.
/// Where one of their pages could not be read, the next read comes soon (<see cref="Held.Cut"/>).</item>
/// <item>A read nobody waits for (<see cref="BackgroundAsync"/>) trusts "nothing changed" for longer, spends at most
/// <see cref="BackgroundPoints"/> an hour (<see cref="ShareOf"/> of them, so that busy repositories leave some to the others),
/// and none once twice <see cref="KeepPoints"/> are left: it never brings those who wait to that pause. Held back, the work stays as old as it was and is said to be (<see cref="GitHubWorkStates.RateLimited"/>).</item>
/// </list>
/// A failed read keeps the work of the last good one, with its time (<see cref="GitHubWork"/>).
/// </summary>
internal sealed partial class GitHubRepos(IGitHubCli cli, TimeProvider? time = null)
{
    internal static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan FullEvery = TimeSpan.FromMinutes(5);
    /// <summary>How long to wait when GitHub says "too many" without saying until when.</summary>
    internal static readonly TimeSpan PauseUnsaid = TimeSpan.FromMinutes(1);
    /// <summary>GitHub fills an allowance up every hour, so a longer pause can only be a clock that was set.</summary>
    internal static readonly TimeSpan MaxPause = TimeSpan.FromHours(1);
    /// <summary>How long after its last change a pull request without checks may still be about to get some, and GitHub be working out whether it can merge.</summary>
    internal static readonly TimeSpan ChecksStartWithin = TimeSpan.FromMinutes(5);
    internal const int KeepPoints = 1000;
    /// <summary>What reads that nobody waits for may spend in an hour, on a server with GitHub's own allowance.</summary>
    internal const int BackgroundPoints = 1000;
    /// <summary>How long such a read trusts that nothing changed, and how long where a check or a merge queue is under way.</summary>
    internal static readonly TimeSpan BackgroundFullEvery = TimeSpan.FromHours(1);
    internal static readonly TimeSpan BackgroundUnderWayEvery = TimeSpan.FromMinutes(3);
    /// <summary>The longest such a read waits where something is under way. Sooner than what it found would be too old to say that it runs (<see cref="WorkStages.MovesOnFor"/>).</summary>
    internal static readonly TimeSpan BackgroundStillEvery = TimeSpan.FromMinutes(10);
    /// <summary>How often the pull requests past the first page are read, also for somebody who waits.</summary>
    internal static readonly TimeSpan FurtherEvery = TimeSpan.FromMinutes(10);
    /// <summary>Unread for this long, a repository in which something changed, or nothing did, may have all of the budget.</summary>
    internal static readonly TimeSpan LongUnread = TimeSpan.FromHours(1);
    internal static readonly TimeSpan LongUnchanged = TimeSpan.FromHours(6);
    /// <summary>A refresh nobody waits for that comes sooner after a read than this only asks GitHub whether anything changed.</summary>
    internal static readonly TimeSpan RefreshGap = TimeSpan.FromMinutes(1);
    /// <summary>More than a host has projects (<see cref="Projects.ProjectRegistry.MaxProjects"/>): forgetting some of those would have an overview read them again at every ask.</summary>
    internal const int MaxRepos = 512;
    /// <summary>GitHub asks its callers not to send many requests at once.</summary>
    internal const int MaxReads = 4;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Repo> _repos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _pausedUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _reads = new(MaxReads, MaxReads);

    /// <param name="Behind">A read that nobody waited for left it at this; one who waits gets another.</param>
    /// <param name="FurtherAt">When the pull requests past the first page were read, all of them; null where there are none or some failed.</param>
    /// <param name="Cut">One of those pages could not be read, so the list is shorter than it could be.</param>
    /// <param name="Changed">GitHub said that something changed since <paramref name="ReadAt"/>, and it was not read since.</param>
    private sealed record Held(GitHubWork Work, DateTimeOffset TriedAt, DateTimeOffset? ReadAt, string? ETag, bool Behind = false,
        DateTimeOffset? FurtherAt = null, bool Cut = false, bool Changed = false);

    private sealed class Repo
    {
        public required SharedRead<Held> Read { get; init; }
        /// <summary>Written only by the one read that runs.</summary>
        public Held? Last { get; set; }
        public DateTimeOffset AskedAt { get; set; }
        /// <summary>How many wait for its answer.</summary>
        public int Waiting { get; set; }
    }

    /// <summary>What reads that nobody waits for have spent on a server.</summary>
    private sealed class Spending
    {
        public int Budget { get; set; } = BackgroundPoints;
        /// <summary>The login has few points left until then.</summary>
        public DateTimeOffset? LowUntil { get; set; }
        /// <summary>The last hour's, the oldest first.</summary>
        public Queue<(DateTimeOffset At, int Points)> Spent { get; } = new();
    }

    private readonly Dictionary<string, Spending> _background = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A repository on GitHub, taken from an origin as <see cref="RepoUrlNormalizer"/> writes it.</summary>
    internal readonly record struct Name(string Host, string Owner, string Repository)
    {
        public string Full => $"{Owner}/{Repository}";
        public bool IsGitHubCom => Host == "github.com";
    }

    [GeneratedRegex(@"\A(?<host>[a-z0-9][a-z0-9.-]*)(:\d+)?/(?<owner>[A-Za-z0-9_][A-Za-z0-9_-]*)/(?<name>[A-Za-z0-9._-]+)\z")]
    private static partial Regex OriginForm();

    /// <summary>Null for an origin no GitHub repository can have: a folder, a deeper path.</summary>
    internal static Name? Parse(string? origin)
    {
        if (origin is null || OriginForm().Match(origin) is not { Success: true } m) return null;
        var name = m.Groups["name"].Value;
        if (name is "." or "..") return null;
        var host = m.Groups["host"].Value;
        // GitHub's address for SSH through a firewall.
        if (host is "ssh.github.com" or "www.github.com") host = "github.com";
        return new Name(host, m.Groups["owner"].Value, name);
    }

    /// <summary>The last answer about a repository, however old and without asking GitHub; null when it was never read. The same object until another read ends.</summary>
    internal GitHubWork? Peek(string? origin) => Parse(origin) is { } name ? LastOf(name)?.Work : NoRepository;

    /// <summary>Whether the last read of a repository was tried this long ago, or never; false for an origin there is nothing to read from.</summary>
    internal bool IsOlder(string? origin, TimeSpan than) => Parse(origin) is { } name && (LastOf(name) is not { } last || !Younger(last.TriedAt, than));

    private Held? LastOf(Name name) { lock (_gate) return _repos.TryGetValue($"{name.Host}/{name.Full}", out var repo) ? repo.Last : null; }

    /// <summary>For somebody who waits for the answer.</summary>
    public async Task<GitHubWork> GetAsync(string? origin, bool refresh, CancellationToken ct)
    {
        if (Parse(origin) is not { } name) return NoRepository;
        var repo = RepoOf(name);
        lock (_gate) repo.Waiting++;
        try
        {
            var held = await repo.Read.GetAsync(refresh, ct).ConfigureAwait(false);
            // It joined a read that began when nobody waited, and that left it at less.
            while (held.Behind) held = await repo.Read.GetAsync(refresh, ct).ConfigureAwait(false);
            return held.Work;
        }
        finally { lock (_gate) repo.Waiting--; }
    }

    /// <summary>For an answer that has gone out already: <see cref="Peek"/> has what this read finds. A refresh is served by a read that starts after it, as in <see cref="GetAsync"/>. It ends when that read does.</summary>
    internal Task BackgroundAsync(string? origin, bool refresh) =>
        Parse(origin) is { } name ? RepoOf(name).Read.GetAsync(refresh, CancellationToken.None) : Task.CompletedTask;

    private Repo RepoOf(Name name)
    {
        lock (_gate)
        {
            var key = $"{name.Host}/{name.Full}";
            if (!_repos.TryGetValue(key, out var repo))
            {
                if (_repos.Count >= MaxRepos)
                    foreach (var old in _repos.Where(r => !r.Value.Read.Busy).OrderBy(r => r.Value.AskedAt).Take(MaxRepos / 4).ToList())
                        _repos.Remove(old.Key);
                Repo made = null!;
                made = new Repo { Read = new SharedRead<Held>(forced => ReadAsync(name, made, forced), h => Younger(h.TriedAt, Fresh) && !h.Behind) };
                _repos[key] = repo = made;
            }
            repo.AskedAt = _time.GetUtcNow();
            return repo;
        }
    }

    private async Task<Held> ReadAsync(Name name, Repo repo, bool forced)
    {
        await _reads.WaitAsync().ConfigureAwait(false);
        try { return repo.Last = await ReadNowAsync(name, repo, forced).ConfigureAwait(false); }
        catch (Exception ex)
        {
            ServerLog.Log($"project work: reading a repository failed ({ex.GetType().Name})");
            return repo.Last = Failed(name, repo.Last, GitHubWorkStates.Error);
        }
        finally { _reads.Release(); }
    }

    private bool NobodyWaits(Repo repo) { lock (_gate) return repo.Waiting == 0; }

    private async Task<Held> ReadNowAsync(Name name, Repo repo, bool forced)
    {
        var last = repo.Last;
        if (PausedUntil(name.Host) is not null) return Failed(name, last, GitHubWorkStates.RateLimited);
        // The question alone costs nothing only where nothing changed since the last read.
        if (last?.ReadAt is null && NobodyWaits(repo) && HeldBackUntil(name.Host) is { } later) return HeldBack(name, last, later);
        // That something changed is known already: asking again would cost a request each time and say the same.
        if (last is { ReadAt: not null, Changed: true } && NobodyWaits(repo)
            && HeldBackUntil(name.Host, ShareOf(last, changed: true, _time.GetUtcNow())) is { } still) return HeldBack(name, last, still, changed: true);

        // An origin on another host is asked about only where gh has a login for it: a repository's address is not sent
        // to a server that is not GitHub.
        if (!name.IsGitHubCom && last?.ReadAt is null)
        {
            var login = await cli.RunAsync(["auth", "status", "--hostname", name.Host], CancellationToken.None).ConfigureAwait(false);
            if (login is null) return Failed(name, last, GitHubWorkStates.NotInstalled);
            if (login.ExitCode != 0)
            {
                var said = login.Stdout + login.Stderr;
                if (!login.Complete) return Failed(name, last, GitHubWorkStates.Error);
                if (said.Contains("not logged into any", StringComparison.Ordinal) || said.Contains("not found among authenticated", StringComparison.Ordinal))
                    return new Held(NotGitHub(name.Host), _time.GetUtcNow(), null, null);
                // There is a login and gh could not try it, or it failed: the request below says which.
                if (!said.Contains("log in to", StringComparison.Ordinal)) return Failed(name, last, GitHubWorkStates.Error);
            }
        }

        // Asked before the read, never after it: a change between the two is then read once too often, not missed.
        var (changed, etag, stopped) = await ChangedAsync(name, last?.ETag).ConfigureAwait(false);
        if (stopped is not null) return Failed(name, last, stopped);
        var now = _time.GetUtcNow();
        var nobody = NobodyWaits(repo);
        if (!changed && last?.ReadAt is not null && Trusted(last, forced, nobody, now))
            return last with
            {
                TriedAt = now, Changed = false, Behind = nobody && !Trusted(last, forced: false, nobody: false, now),
                Work = last.Work with { State = GitHubWorkStates.Ok, Text = null, ResumesAt = null, CheckedAt = now.ToUnixTimeMilliseconds() },
            };

        if (nobody && HeldBackUntil(name.Host, ShareOf(last, changed, now)) is { } until) return HeldBack(name, last, until, changed);

        var (answer, read) = await AskAsync(name, GitHubAnswer.Query, null, nobody).ConfigureAwait(false);
        if (answer is null) return Failed(name, last, GitHubWorkStates.NotInstalled);
        if (read?.Work is not { } work) return Failed(name, last, read?.State ?? StateOf(answer));
        (DateTimeOffset? furtherAt, var cut) = (null, false);
        if (read.After is { } after)
        {
            var kept = KeptPast(work, last);
            if (last is { FurtherAt: { } at } && Younger(at, FurtherEvery)) (work, furtherAt) = (With(work, kept, last.Work.Partial), at);
            else
            {
                (work, cut) = await FurtherAsync(name, work, after, nobody).ConfigureAwait(false);
                if (cut) work = With(work, kept, partial: false);
                else furtherAt = now;
            }
        }
        // The time the read began: a change during it may be missing from it.
        var readAt = now.ToUnixTimeMilliseconds();
        return new Held(WithStill(work, last?.Work, readAt) with { ReadAt = readAt, CheckedAt = readAt }, now, now, etag, FurtherAt: furtherAt, Cut: cut);
    }

    /// <summary>What an earlier read found that is not on the first page now, without what was merged since. One that was closed stays until the further pages are read again.</summary>
    private static List<GitHubPullRequest> KeptPast(GitHubWork first, Held? last)
    {
        if (last?.Work is not { ReadAt: { } readAt } before) return [];
        var gone = first.Merged.Select(m => m.Number).ToHashSet();
        return [.. before.PullRequests.Where(p => !gone.Contains(p.Number)).Select(p => p with { ReadAt = p.ReadAt ?? readAt })];
    }

    /// <summary>The work with these after its own, the last changed first, up to <see cref="GitHubAnswer.MaxOpen"/>.</summary>
    private static GitHubWork With(GitHubWork work, List<GitHubPullRequest> kept, bool partial)
    {
        var have = work.PullRequests.Select(p => p.Number).ToHashSet();
        return work with
        {
            PullRequests = [.. work.PullRequests.Concat(kept.Where(p => !have.Contains(p.Number)).OrderByDescending(p => p.UpdatedAt)).Take(GitHubAnswer.MaxOpen)],
            Partial = work.Partial || partial,
        };
    }

    /// <summary>
    /// The work with since when what is under way in it was found the same (<see cref="GitHubPullRequest.StillSince"/>). Two reads far
    /// apart do not say that nothing moved between them, so that begins anew, unless it was stalled already.
    /// </summary>
    private static GitHubWork WithStill(GitHubWork work, GitHubWork? last, long readAt)
    {
        var before = (last?.PullRequests ?? []).ToDictionary(p => p.Number);
        // Waiting and started ones each: a job that starts after a long wait has moved.
        static (string, int, int, int, int, int, int?, string?) Found(GitHubPullRequest p) => (p.HeadCommit, p.Checks.Passed, p.Checks.Failed,
            p.Checks.Skipped + p.Checks.Cancelled, p.Checks.Running, p.Checks.InProgress, p.MergeQueue?.Position, p.MergeQueue?.State);
        long Since(GitHubPullRequest p) =>
            before.TryGetValue(p.Number, out var was) && Found(was) == Found(p) && was.StillSince is { } since
            && (WorkStages.IsStalled(was, last!) || (readAt - (was.ReadAt ?? last!.ReadAt) is { } gap && gap >= 0 && gap < WorkStages.MovesOnFor.TotalMilliseconds))
                ? since : readAt;
        return work with
        {
            PullRequests = [.. work.PullRequests.Select(p => p.ReadAt is not null || !WorkStages.MovesByItself(p) ? p : p with { StillSince = Since(p) })],
        };
    }

    private async Task<(CliAnswer? Answer, GitHubRead? Read)> AskAsync(Name name, string query, string? after, bool nobody)
    {
        List<string> args = ["api", "graphql", "--hostname", name.Host, "-f", "query=" + query, "-f", "owner=" + name.Owner, "-f", "name=" + name.Repository];
        if (after is not null) args.AddRange(["-f", "after=" + after]);
        var answer = await cli.RunAsync(args, CancellationToken.None).ConfigureAwait(false);
        var read = answer is { Complete: true } ? GitHubAnswer.Parse(answer.Stdout, name.Host) : null;
        if (nobody && answer is not null) Spend(name.Host, read?.Points?.Cost ?? 0);
        if (read?.Points is { } points) Mind(name.Host, points);
        return (answer, read);
    }

    /// <summary>
    /// The work with its open pull requests past the first page, up to <see cref="GitHubAnswer.MaxOpen"/>. A page that cannot be read
    /// cuts the list there.
    /// </summary>
    private async Task<(GitHubWork Work, bool Cut)> FurtherAsync(Name name, GitHubWork work, string? after, bool nobody)
    {
        var all = work.PullRequests.ToList();
        // One that changes between two pages moves to the front and can be on both.
        var seen = all.Select(p => p.Number).ToHashSet();
        var (partial, cut) = (work.Partial, false);
        for (var pages = 0; pages < GitHubAnswer.MaxOpen / 50 && after is not null && all.Count < GitHubAnswer.MaxOpen; pages++)
        {
            var read = PausedUntil(name.Host) is null ? (await AskAsync(name, GitHubAnswer.FurtherQuery, after, nobody).ConfigureAwait(false)).Read : null;
            if (read?.Work is not { } page)
            {
                cut = true;
                break;
            }
            partial |= page.Partial;
            all.AddRange(page.PullRequests.Where(p => seen.Add(p.Number)).Select(p => p with { Brief = true }));
            after = read.After == after ? null : read.After;
        }
        return (work with { PullRequests = all.Count > GitHubAnswer.MaxOpen ? all[..GitHubAnswer.MaxOpen] : all, Partial = partial }, cut);
    }

    /// <summary>Whether a pull request or issue changed since <paramref name="etag"/>; true when that is not known.</summary>
    private async Task<(bool Changed, string? ETag, string? Stopped)> ChangedAsync(Name name, string? etag)
    {
        List<string> args = ["api", "-i", "--hostname", name.Host,
            $"repos/{name.Owner}/{name.Repository}/issues?state=all&sort=updated&direction=desc&per_page=1"];
        if (etag is not null) args.AddRange(["-H", "If-None-Match: " + etag]);
        var answer = await cli.RunAsync(args, CancellationToken.None).ConfigureAwait(false);
        if (answer is null) return (true, null, GitHubWorkStates.NotInstalled);
        var status = answer.Complete ? StatusOf(answer.Stdout) : 0;
        if (PointsOf(answer.Stdout) is { } points) Mind(name.Host, points);
        return status switch
        {
            304 => (false, etag, null),
            // 410: issues are switched off there; its pull requests are still to be read.
            200 or 410 => (true, ETagOf(answer.Stdout), null),
            404 or 451 => (true, null, GitHubWorkStates.NotFound),
            _ => (true, null, StateOf(answer)),
        };
    }

    [GeneratedRegex(@"\AHTTP/[\d.]+ (\d{3})")] private static partial Regex StatusLine();
    // The value goes back into a header: only what an entity tag may hold.
    [GeneratedRegex("^etag:[ \\t]*((?:W/)?\"[\\x21\\x23-\\x7e]{1,200}\")[ \\t]*\\r?$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ETagLine();

    private static int StatusOf(string response) => StatusLine().Match(response) is { Success: true } m ? int.Parse(m.Groups[1].ValueSpan) : 0;

    [GeneratedRegex(@"^x-ratelimit-(remaining|limit|reset):[ \t]*(\d{1,10})[ \t]*\r?$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex PointsLine();

    private static string HeadersOf(string response)
    {
        var body = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return body < 0 ? response : response[..(body + 2)];
    }

    private static string? ETagOf(string response) => ETagLine().Match(HeadersOf(response)) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>These requests have an allowance of their own, beside the one the full read is paid from.</summary>
    private static GitHubPoints? PointsOf(string response)
    {
        long? remaining = null, limit = null, reset = null;
        foreach (Match m in PointsLine().Matches(HeadersOf(response)))
        {
            var value = long.Parse(m.Groups[2].ValueSpan);
            switch (m.Groups[1].Value.ToLowerInvariant())
            {
                case "remaining": remaining = value; break;
                case "limit": limit = value; break;
                default: reset = value; break;
            }
        }
        return remaining is { } r && limit is { } l && reset is { } at
            ? new GitHubPoints((int)Math.Min(r, int.MaxValue), (int)Math.Min(l, int.MaxValue), DateTimeOffset.FromUnixTimeSeconds(at)) : null;
    }

    /// <summary>What a request that gave no usable answer ran into. Exit 4 is gh's own "sign in first".</summary>
    internal static string StateOf(CliAnswer answer)
    {
        if (!answer.Complete) return GitHubWorkStates.Error;
        if (answer.ExitCode == 4 || answer.Stderr.Contains("HTTP 401", StringComparison.Ordinal)) return GitHubWorkStates.NotSignedIn;
        if (answer.Stderr.Contains("rate limit", StringComparison.OrdinalIgnoreCase) || answer.Stderr.Contains("HTTP 429", StringComparison.Ordinal))
            return GitHubWorkStates.RateLimited;
        // A login that may not see it: an organisation's sign-on it has not done, say.
        return answer.Stderr.Contains("HTTP 403", StringComparison.Ordinal) ? GitHubWorkStates.NotFound : GitHubWorkStates.Error;
    }

    /// <summary>Whether the last read still stands, now that GitHub says nothing changed.</summary>
    private bool Trusted(Held last, bool forced, bool nobody, DateTimeOffset now)
    {
        if (last.ReadAt is not { } readAt) return false;
        // Those past the first page have a time of their own. Counted from the last read of that page, theirs could be nearly twice
        // FurtherEvery apart, and too far to say that something did not move in between (WithStill).
        if (last.FurtherAt is { } further && !Younger(further, FurtherEvery)
            && last.Work.PullRequests.Any(p => IsPast(p) && WorkStages.MovesByItself(p) && !WorkStages.IsStalled(p, last.Work))) return false;
        if (nobody) return Younger(readAt, forced ? RefreshGap : UnderWayEvery(last, now) ?? BackgroundFullEvery);
        return !forced && Younger(readAt, last.Cut ? BackgroundUnderWayEvery : FullEvery)
            && !last.Work.PullRequests.Any(p => !IsPast(p) && UnderWayEvery(p, last.Work, now) is not null);
    }

    /// <summary>How long a read that nobody waits for trusts that nothing changed where work moves without its pull request changing, or is missing; null where neither is so.</summary>
    private static TimeSpan? UnderWayEvery(Held last, DateTimeOffset now) =>
        last.Work.PullRequests.Select(p => UnderWayEvery(p, last.Work, now)).Append(last.Cut ? BackgroundUnderWayEvery : null).Min();

    private static TimeSpan? UnderWayEvery(GitHubPullRequest p, GitHubWork work, DateTimeOffset now)
    {
        if (WorkStages.MovesByItself(p) && !WorkStages.IsStalled(p, work))
        {
            if (IsPast(p)) return FurtherEvery;
            // As long again as it was found the same already.
            var still = TimeSpan.FromMilliseconds((work.ReadAt - p.StillSince) ?? 0);
            return still < BackgroundUnderWayEvery ? BackgroundUnderWayEvery : still > BackgroundStillEvery ? BackgroundStillEvery : still;
        }
        // Checks start soon after a push. Whether it can merge, GitHub works out anew after a push and after every merge, and only
        // when somebody looks: a large repository always has some it does not say it of.
        var pushed = Within(p.UpdatedAt, now);
        return (p.Checks.State == "none" && pushed) || (p.Mergeable == "unknown" && (pushed || work.Merged.Any(m => Within(m.MergedAt, now))))
            ? BackgroundUnderWayEvery : null;
    }

    private static bool Within(long at, DateTimeOffset now) => now.ToUnixTimeMilliseconds() - at < ChecksStartWithin.TotalMilliseconds;

    /// <summary>It is past the first page, so reading that one again brings nothing new of it.</summary>
    private static bool IsPast(GitHubPullRequest p) => p.Brief || p.ReadAt is not null;

    /// <summary>
    /// How much of the budget a read may use up: all of it where the repository was never read or not for long, so that the points
    /// that come free are not always taken by the same busy ones; else three quarters, and half where nothing changed.
    /// </summary>
    private double ShareOf(Held? last, bool changed, DateTimeOffset now)
    {
        if (last?.ReadAt is not { } readAt) return 1;
        var moves = changed || UnderWayEvery(last, now) is not null;
        return !Younger(readAt, moves ? LongUnread : LongUnchanged) ? 1 : moves ? 0.75 : 0.5;
    }

    /// <summary>A time that lies ahead is not young: the clock was set back since.</summary>
    private bool Younger(DateTimeOffset at, TimeSpan than) => _time.GetUtcNow() - at is var age && age >= TimeSpan.Zero && age < than;

    private void Mind(string host, GitHubPoints points)
    {
        // A server with a smaller allowance keeps a fifth of it.
        var keep = Math.Min(KeepPoints, points.Limit / 5);
        var now = _time.GetUtcNow();
        var until = points.ResetAt - now > MaxPause ? now + MaxPause : points.ResetAt;
        lock (_gate)
        {
            var background = SpendingOn(host);
            background.Budget = Math.Min(BackgroundPoints, keep);
            if (points.Remaining < 2 * keep) background.LowUntil = until;
        }
        if (points.Remaining >= keep) return;
        lock (_gate)
            if (!_pausedUntil.TryGetValue(host, out var set) || set < until) _pausedUntil[host] = until;
    }

    private Spending SpendingOn(string host) => _background.TryGetValue(host, out var s) ? s : _background[host] = new Spending();

    /// <summary>Counts what a read that nobody waits for cost. An answer that does not say counts as one point.</summary>
    private void Spend(string host, int points) { lock (_gate) SpendingOn(host).Spent.Enqueue((_time.GetUtcNow(), Math.Max(1, points))); }

    /// <summary>Until when reads that nobody waits for are held back on a server; null when they are not.</summary>
    /// <param name="share">How much of the budget they may use up.</param>
    private DateTimeOffset? HeldBackUntil(string host, double share = 1)
    {
        lock (_gate)
        {
            var (s, now) = (SpendingOn(host), _time.GetUtcNow());
            // What lies ahead was counted before the clock was set back, and counts no more.
            while (s.Spent.TryPeek(out var oldest) && !(now - oldest.At is var age && age >= TimeSpan.Zero && age < TimeSpan.FromHours(1))) s.Spent.Dequeue();
            if (s.LowUntil is { } low && (low <= now || low - now > MaxPause)) s.LowUntil = null;
            var (spent, until) = (s.Spent.Sum(p => p.Points), s.LowUntil);
            foreach (var (at, points) in s.Spent)
            {
                if (spent < s.Budget * share) break;
                spent -= points;
                if (until is null || until < at + TimeSpan.FromHours(1)) until = at + TimeSpan.FromHours(1);
            }
            return until;
        }
    }

    /// <summary>Not a pause: who waits is still served. The work, if any, stays with its age.</summary>
    private Held HeldBack(Name name, Held? last, DateTimeOffset until, bool changed = false) => new((last?.Work ?? new GitHubWork("", Host: name.Host, Repo: name.Full)) with
    {
        State = GitHubWorkStates.RateLimited, ResumesAt = until.ToUnixTimeMilliseconds(),
        Text = "Read less often for now, so your GitHub login keeps requests for your own use",
    }, _time.GetUtcNow(), last?.ReadAt, last?.ETag, Behind: true, last?.FurtherAt, last?.Cut ?? false, changed);

    private DateTimeOffset? PausedUntil(string host)
    {
        lock (_gate)
        {
            if (!_pausedUntil.TryGetValue(host, out var until)) return null;
            var left = until - _time.GetUtcNow();
            if (left > TimeSpan.Zero && left <= MaxPause) return until;
            _pausedUntil.Remove(host);
            return null;
        }
    }

    private Held Failed(Name name, Held? last, string state)
    {
        var now = _time.GetUtcNow();
        DateTimeOffset? resumes = null;
        if (state == GitHubWorkStates.RateLimited)
        {
            resumes = PausedUntil(name.Host) ?? now + PauseUnsaid;
            lock (_gate) _pausedUntil[name.Host] = resumes.Value;
        }
        var work = last?.Work ?? new GitHubWork(state, Host: name.Host, Repo: name.Full);
        // What is wrong with the login or the repository is asked about again, held back or not: "read less often" would hide it.
        var changed = state == GitHubWorkStates.RateLimited && last is { Changed: true };
        return new Held(work with
        {
            State = state, ResumesAt = resumes?.ToUnixTimeMilliseconds(),
            Text = state switch
            {
                GitHubWorkStates.NotInstalled => "GitHub's command line, gh, is not on this machine. Install it and run: gh auth login",
                GitHubWorkStates.NotSignedIn => name.IsGitHubCom
                    ? "gh has no working login on this machine. Run: gh auth login"
                    : $"gh has no working login for {name.Host} on this machine. Run: gh auth login --hostname {name.Host}",
                GitHubWorkStates.NotFound => $"{name.Host} has no {name.Full}, or this machine's gh login may not see it",
                GitHubWorkStates.RateLimited => "Paused so your GitHub login keeps requests for your own use",
                _ => $"{name.Host} could not be read just now",
            },
        }, now, last?.ReadAt, last?.ETag, FurtherAt: last?.FurtherAt, Cut: last?.Cut ?? false, Changed: changed);
    }

    private static readonly GitHubWork NoRepository = NotGitHub(null);

    private static GitHubWork NotGitHub(string? host) => new(GitHubWorkStates.NotGitHub, host is null
        ? "This project has no GitHub repository"
        : $"gh has no login for {host}. If it is a GitHub server, run: gh auth login --hostname {host}", host);
}
