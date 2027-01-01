using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>How bringing a branch or a commit here from origin ended. <c>Late</c>: it goes on, and there is no answer yet.</summary>
internal enum FetchResult { Done, Failed, NoBranch, Late }

/// <summary>Where the fetch of a branch stands (statewalk model <c>backlog-fetch</c>).</summary>
internal enum FetchPhase { Idle, Running, AnsweredLate, Stopping, BackedOff }

/// <summary>A branch that could not be fetched more than once in a row: since when, how often, and when it is tried again by itself.</summary>
internal sealed record FetchTrouble(string Branch, DateTimeOffset Since, int Failures, DateTimeOffset NextAt);

/// <summary>Runs a git that downloads, until it ends, it is quiet for too long, or its time is up; <paramref name="ending"/> is told of the last two.</summary>
internal delegate Task<ProcessRunner.BoundedResult> DownloadRunner(string folder, IReadOnlyList<string> args, Action ending, CancellationToken ct);

/// <summary>
/// Brings a repository's copy of <c>origin</c>'s branches up to date, each at most once in <see cref="Every"/>, and one at a time in a repository.
/// <para>Whoever asks has an answer within <see cref="Answer"/>, but the download goes on without them: one that were ended by that clock
/// would begin from nothing each time, and never be done. It ends by itself, when nothing came for <see cref="Quiet"/>, or after
/// <see cref="Most"/>.</para>
/// <para>After a failure the next try waits twice as long as the one before, up to <see cref="LongestWait"/>, unless somebody asks for it
/// (<see cref="TryAnew"/>) or something else has reached the remote meanwhile. What a failed try left on the disk is removed
/// (<see cref="GitTempPacks"/>).</para>
/// </summary>
/// <param name="merged">When a merge was last heard of in a repository, by its git folder.</param>
internal sealed class BacklogFetch(TimeProvider time, Func<string, DateTime?>? merged = null)
{
    internal static readonly TimeSpan Every = TimeSpan.FromSeconds(60), LongestWait = TimeSpan.FromHours(1);
    /// <summary>A file nobody wrote to for this long is of a download that is over, and what such files there are is looked at once in as long.</summary>
    internal static readonly TimeSpan OldAfter = TimeSpan.FromDays(1);
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(25);

    /// <summary>How long after a try began whoever asks is told that it goes on.</summary>
    internal TimeSpan Answer { get; init; } = TimeSpan.FromSeconds(25);
    internal TimeSpan Quiet { get; init; } = TimeSpan.FromMinutes(5);
    internal TimeSpan Most { get; init; } = TimeSpan.FromHours(2);
    /// <summary>Tests put their own here.</summary>
    internal DownloadRunner? Download { get; init; }

    /// <summary>A fetch under way.</summary>
    private sealed class Try(string branch, long began)
    {
        public string Branch => branch;
        public long Began => began;
        public volatile bool Ending;
        /// <summary>The user asked for it meanwhile: if this try fails, the next does not wait.</summary>
        public volatile bool Anew;
        public readonly TaskCompletionSource<FetchResult> Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>How the last try ended. <c>Failures</c>: in a row, this one too. <c>Seen</c>: what was known of the remote when it began.</summary>
    private sealed record Last(FetchResult Result, long At, int Failures, DateTimeOffset Since, string? Seen, bool IsCommit)
    {
        public bool Anew { get; init; }
        public TimeSpan Wait => Failures < 2 ? Every : TimeSpan.FromTicks(Math.Min(LongestWait.Ticks, Every.Ticks << Math.Min(Failures - 1, 16)));
    }

    /// <summary>Of one repository; changed only under its own lock.</summary>
    private sealed class Repository
    {
        public Try? Running;
        public readonly Dictionary<string, Last> Lasts = new(StringComparer.Ordinal);
        /// <summary>When each was last asked for.</summary>
        public readonly Dictionary<string, long> Asked = new(StringComparer.Ordinal);
        public long? CleanedAt;
    }

    private readonly ConcurrentDictionary<string, Repository> _repositories = new(StringComparer.Ordinal);
    private CancellationTokenSource _ending = new();

    private static string PlaceOf(string folder) => RepositoryGit.PlaceOf(folder) ?? folder;

    /// <summary>Brings the copy of a branch of origin up to date, unless that was tried a moment ago. Ended by <paramref name="ct"/>, the download goes on.</summary>
    /// <param name="commit">It is not a branch but a commit, which is only brought here.</param>
    public async Task<FetchResult> FetchAsync(string folder, string branch, CancellationToken ct, bool commit = false)
    {
        var place = PlaceOf(folder);
        var repository = _repositories.GetOrAdd(place, _ => new());
        var asked = time.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Last? known;
            lock (repository)
            {
                repository.Asked[branch] = asked;
                // While another branch is fetched, what is known of this one is still an answer.
                known = repository.Running?.Branch == branch ? null : repository.Lasts.GetValueOrDefault(branch);
            }
            var moved = known is { Failures: > 0 } && !IsDue(known) && known.Seen is { } before && await SeenAsync(place, folder, branch).ConfigureAwait(false) != before;
            Try running;
            lock (repository)
            {
                if (repository.Running?.Branch != branch && repository.Lasts.GetValueOrDefault(branch) is { } last && !IsDue(last) && !(moved && last == known)) return last.Result;
                if (repository.Running is null)
                {
                    var mine = repository.Running = new(branch, time.GetTimestamp());
                    var ending = _ending.Token;
                    _ = Task.Run(() => RunAsync(repository, mine, place, folder, commit, ending), CancellationToken.None);
                }
                running = repository.Running;
            }
            // One that waited for its turn has waited already.
            var left = Answer - time.GetElapsedTime(Math.Min(running.Began, asked));
            try { await running.Ended.Task.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, time, ct).ConfigureAwait(false); }
            catch (TimeoutException) { return FetchResult.Late; }
            if (running.Branch == branch) return await running.Ended.Task.ConfigureAwait(false);
            // It was another branch's: now it is this one's turn.
        }
    }

    private bool IsDue(Last last) => last.Anew || time.GetElapsedTime(last.At) >= last.Wait;

    /// <summary>The user wants something of this repository: what waits after a failure is tried again when it is next asked for.</summary>
    public void TryAnew(string folder)
    {
        if (!_repositories.TryGetValue(PlaceOf(folder), out var repository)) return;
        lock (repository)
        {
            if (repository.Running is { } running) running.Anew = true;
            foreach (var (branch, last) in repository.Lasts.Where(l => l.Value.Failures > 0).ToList()) repository.Lasts[branch] = last with { Anew = true };
        }
    }

    /// <summary>Ends what is under way: this server hands over, or ends.</summary>
    public void EndAll() => Interlocked.Exchange(ref _ending, new()).Cancel();

    /// <summary>The branches of a repository that failed more than once in a row, and still do. Not one that nobody asks for any more: it is not tried again.</summary>
    public IReadOnlyList<FetchTrouble> TroublesIn(string folder)
    {
        if (!_repositories.TryGetValue(PlaceOf(folder), out var repository)) return [];
        lock (repository)
            return [.. from l in repository.Lasts
                where l.Value is { Failures: > 1, IsCommit: false } && time.GetElapsedTime(repository.Asked[l.Key]) < 2 * LongestWait
                orderby l.Key
                select new FetchTrouble(l.Key, l.Value.Since, l.Value.Failures, time.GetUtcNow() + l.Value.Wait - time.GetElapsedTime(l.Value.At))];
    }

    internal FetchPhase PhaseOf(string folder, string branch)
    {
        if (!_repositories.TryGetValue(PlaceOf(folder), out var repository)) return FetchPhase.Idle;
        lock (repository)
            return repository.Running is { } running
                ? running.Ending ? FetchPhase.Stopping : time.GetElapsedTime(running.Began) >= Answer ? FetchPhase.AnsweredLate : FetchPhase.Running
                : repository.Lasts.GetValueOrDefault(branch) is { Failures: > 0 } ? FetchPhase.BackedOff : FetchPhase.Idle;
    }

    /// <summary>One try, from its start until nothing of it is left but what it brought. Never throws.</summary>
    private async Task RunAsync(Repository repository, Try mine, string place, string folder, bool commit, CancellationToken ct)
    {
        var (result, why) = (FetchResult.Failed, "");
        string? seen = null;
        try
        {
            CleanOld(repository, place, folder);
            // Before it begins: what reaches the remote while it hangs is news too.
            seen = await SeenAsync(place, folder, mine.Branch).ConfigureAwait(false);
            (result, why) = await DownloadAsync(mine, place, folder, commit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) { why = ct.IsCancellationRequested ? "this server ends it" : ex.GetType().Name; }
        Last last;
        lock (repository)
        {
            var before = repository.Lasts.GetValueOrDefault(mine.Branch);
            var failures = result == FetchResult.Failed ? (before?.Failures ?? 0) + 1 : 0;
            last = new(result, time.GetTimestamp(), failures, failures > 1 ? before!.Since : time.GetUtcNow(), seen, commit) { Anew = failures > 0 && (mine.Anew || ct.IsCancellationRequested) };
            repository.Lasts[mine.Branch] = last;
            repository.Running = null;
        }
        // What git says can hold the remote's address, and that can hold a password.
        if (result != FetchResult.Done) ServerLog.Log($"backlog: fetching {mine.Branch} for {folder} failed ({why})"
            + (last.Failures > 1 ? $", {last.Failures} times in a row; the next try is in {last.Wait.TotalMinutes:0} min" : ""));
        mine.Ended.SetResult(result);
    }

    private async Task<(FetchResult Result, string Why)> DownloadAsync(Try mine, string place, string folder, bool commit, CancellationToken ct)
    {
        var packs = GitTempPacks.Before(place);
        var fetched = false;
        try
        {
            // Without --quiet: what it writes as it goes on is how one that gets on is told from one that hangs.
            var fetch = await (Download ?? RunGitAsync)(folder, ["fetch", "--progress", "--no-tags", "--no-recurse-submodules", "--no-auto-maintenance", "--no-write-fetch-head",
                "origin", commit ? mine.Branch : $"+refs/heads/{mine.Branch}:refs/remotes/origin/{mine.Branch}"], () => mine.Ending = true, ct).ConfigureAwait(false);
            fetched = fetch is { ExitCode: 0, TimedOut: false };
            if (fetched) return (FetchResult.Done, "");
            if (fetch.TimedOut) return (FetchResult.Failed, "nothing came any more, or it took too long");
            var why = "exit " + fetch.ExitCode;
            return !commit && await RepositoryGit.ReadAsync(folder, ["ls-remote", "--exit-code", "origin", "refs/heads/" + mine.Branch], ct, AskTimeout).ConfigureAwait(false)
                is { ExitCode: 2, TimedOut: false } ? (FetchResult.NoBranch, why) : (FetchResult.Failed, why);
        }
        finally
        {
            if (!fetched && await packs.RemoveNewAsync().ConfigureAwait(false) is { Files: > 0 } freed)
                ServerLog.Log($"backlog: removed what the fetch of {mine.Branch} left in {folder}: {Megabytes(freed.Bytes)} MB");
        }
    }

    private Task<ProcessRunner.BoundedResult> RunGitAsync(string folder, IReadOnlyList<string> args, Action ending, CancellationToken ct) =>
        RepositoryGit.DownloadAsync(folder, args, Quiet, Most, ending, ct);

    /// <summary>Downloads that were ended before they removed what they left, by an earlier version or with this server.</summary>
    private void CleanOld(Repository repository, string place, string folder)
    {
        lock (repository)
        {
            if (repository.CleanedAt is { } at && time.GetElapsedTime(at) < OldAfter) return;
            repository.CleanedAt = time.GetTimestamp();
        }
        if (GitTempPacks.RemoveOld(place, OldAfter) is { Files: > 0 } freed)
            ServerLog.Log($"backlog: removed {freed.Files} unfinished downloads in {folder} that nothing uses: {Megabytes(freed.Bytes)} MB freed");
    }

    private static string Megabytes(long bytes) => (bytes / 1e6).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What tells that something else reached the remote: this copy of its branch, git's note of the last fetch (ours writes none), a merge that was heard of.</summary>
    private async Task<string> SeenAsync(string place, string folder, string branch)
    {
        var (tip, _) = await new GitRefs().TipAsync(folder, "refs/remotes/origin/" + branch, CancellationToken.None).ConfigureAwait(false);
        return $"{tip} {File.GetLastWriteTimeUtc(Path.Combine(place, "FETCH_HEAD")).Ticks} {merged?.Invoke(place)?.Ticks}";
    }
}
