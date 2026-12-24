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
    /// <summary>How long after its last change a pull request without checks may still be about to get some.</summary>
    internal static readonly TimeSpan ChecksStartWithin = TimeSpan.FromMinutes(5);
    internal const int KeepPoints = 1000;
    /// <summary>More than an overview shows (<see cref="ProjectOverviews.MaxProjects"/>): forgetting some of those would have them read again at every ask.</summary>
    internal const int MaxRepos = 256;
    /// <summary>GitHub asks its callers not to send many requests at once.</summary>
    internal const int MaxReads = 4;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Repo> _repos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _pausedUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _reads = new(MaxReads, MaxReads);

    private sealed record Held(GitHubWork Work, DateTimeOffset TriedAt, DateTimeOffset? ReadAt, string? ETag);

    private sealed class Repo
    {
        public required SharedRead<Held> Read { get; init; }
        /// <summary>Written only by the one read that runs.</summary>
        public Held? Last { get; set; }
        public DateTimeOffset AskedAt { get; set; }
    }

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

    public async Task<GitHubWork> GetAsync(string? origin, bool refresh, CancellationToken ct)
    {
        if (Parse(origin) is not { } name) return NoRepository;
        Repo repo;
        lock (_gate)
        {
            var key = $"{name.Host}/{name.Full}";
            if (!_repos.TryGetValue(key, out repo!))
            {
                if (_repos.Count >= MaxRepos)
                    foreach (var old in _repos.Where(r => !r.Value.Read.Busy).OrderBy(r => r.Value.AskedAt).Take(MaxRepos / 4).ToList())
                        _repos.Remove(old.Key);
                Repo made = null!;
                made = new Repo { Read = new SharedRead<Held>(forced => ReadAsync(name, made, forced), h => Younger(h.TriedAt, Fresh)) };
                _repos[key] = repo = made;
            }
            repo.AskedAt = _time.GetUtcNow();
        }
        return (await repo.Read.GetAsync(refresh, ct).ConfigureAwait(false)).Work;
    }

    private async Task<Held> ReadAsync(Name name, Repo repo, bool forced)
    {
        await _reads.WaitAsync().ConfigureAwait(false);
        try { return repo.Last = await ReadNowAsync(name, repo.Last, forced).ConfigureAwait(false); }
        catch (Exception ex)
        {
            ServerLog.Log($"project work: reading a repository failed ({ex.GetType().Name})");
            return repo.Last = Failed(name, repo.Last, GitHubWorkStates.Error);
        }
        finally { _reads.Release(); }
    }

    private async Task<Held> ReadNowAsync(Name name, Held? last, bool forced)
    {
        if (PausedUntil(name.Host) is not null) return Failed(name, last, GitHubWorkStates.RateLimited);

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
        if (!forced && !changed && last?.ReadAt is { } readAt && Younger(readAt, FullEvery) && !UnderWay(last.Work, now))
            return last with
            {
                TriedAt = now,
                Work = last.Work with { State = GitHubWorkStates.Ok, Text = null, ResumesAt = null, CheckedAt = now.ToUnixTimeMilliseconds() },
            };

        var answer = await cli.RunAsync(["api", "graphql", "--hostname", name.Host, "-f", "query=" + GitHubAnswer.Query,
            "-f", "owner=" + name.Owner, "-f", "name=" + name.Repository], CancellationToken.None).ConfigureAwait(false);
        if (answer is null) return Failed(name, last, GitHubWorkStates.NotInstalled);
        var read = answer.Complete ? GitHubAnswer.Parse(answer.Stdout, name.Host) : null;
        if (read?.Points is { } points) Mind(name.Host, points);
        if (read?.Work is not { } work) return Failed(name, last, read?.State ?? StateOf(answer));
        // The time the read began: a change during it may be missing from it.
        return new Held(work with { ReadAt = now.ToUnixTimeMilliseconds(), CheckedAt = now.ToUnixTimeMilliseconds() }, now, now, etag);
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

    /// <summary>Work that moves without its pull request changing.</summary>
    private static bool UnderWay(GitHubWork work, DateTimeOffset now) =>
        work.PullRequests.Any(p => p.Checks.Running > 0 || p.MergeQueue is not null || p.Mergeable == "unknown"
            || (p.Checks.State == "none" && now.ToUnixTimeMilliseconds() - p.UpdatedAt < ChecksStartWithin.TotalMilliseconds));

    /// <summary>A time that lies ahead is not young: the clock was set back since.</summary>
    private bool Younger(DateTimeOffset at, TimeSpan than) => _time.GetUtcNow() - at is var age && age >= TimeSpan.Zero && age < than;

    private void Mind(string host, GitHubPoints points)
    {
        // A server with a smaller allowance keeps a fifth of it.
        if (points.Remaining >= Math.Min(KeepPoints, points.Limit / 5)) return;
        var now = _time.GetUtcNow();
        var until = points.ResetAt - now > MaxPause ? now + MaxPause : points.ResetAt;
        lock (_gate)
            if (!_pausedUntil.TryGetValue(host, out var set) || set < until) _pausedUntil[host] = until;
    }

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
        }, now, last?.ReadAt, last?.ETag);
    }

    private static readonly GitHubWork NoRepository = NotGitHub(null);

    private static GitHubWork NotGitHub(string? host) => new(GitHubWorkStates.NotGitHub, host is null
        ? "This project has no GitHub repository"
        : $"gh has no login for {host}. If it is a GitHub server, run: gh auth login --hostname {host}", host);
}
