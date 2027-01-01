using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Branches;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>How bringing a branch or a commit here from origin ended.</summary>
internal enum FetchResult { Done, Failed, NoBranch }

/// <summary>Brings a repository's copy of <c>origin</c>'s branches up to date, each at most once in <see cref="Every"/>.</summary>
internal sealed class BacklogFetch(TimeProvider time)
{
    internal static readonly TimeSpan Every = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(25);

    private sealed class Fetched
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long? At;
        public FetchResult Result;
    }

    private readonly ConcurrentDictionary<(string Repository, string Branch), Fetched> _fetched = new();

    /// <summary>Brings the copy of a branch of origin up to date, unless that was tried a moment ago.</summary>
    /// <param name="commit">It is not a branch but a commit, which is only brought here.</param>
    public async Task<FetchResult> FetchAsync(string folder, string branch, CancellationToken ct, bool commit = false)
    {
        var state = _fetched.GetOrAdd((RepositoryGit.PlaceOf(folder) ?? folder, branch), _ => new Fetched());
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (state.At is { } at && time.GetElapsedTime(at) < Every) return state.Result;
            var fetch = await RepositoryGit.ReadAsync(folder, ["fetch", "--quiet", "--no-tags", "--no-recurse-submodules", "--no-auto-maintenance", "--no-write-fetch-head",
                "origin", commit ? branch : $"+refs/heads/{branch}:refs/remotes/origin/{branch}"], ct, Timeout).ConfigureAwait(false);
            var result = fetch is { ExitCode: 0, TimedOut: false } ? FetchResult.Done
                : !commit && !fetch.TimedOut && await RepositoryGit.ReadAsync(folder, ["ls-remote", "--exit-code", "origin", "refs/heads/" + branch], ct, Timeout).ConfigureAwait(false)
                    is { ExitCode: 2, TimedOut: false } ? FetchResult.NoBranch : FetchResult.Failed;
            (state.At, state.Result) = (time.GetTimestamp(), result);
            // What git says can hold the remote's address, and that can hold a password.
            if (result != FetchResult.Done) ServerLog.Log($"backlog: fetching {branch} for {folder} failed ({(fetch.TimedOut ? "no answer in time" : "exit " + fetch.ExitCode)})");
            return result;
        }
        finally { state.Gate.Release(); }
    }
}
