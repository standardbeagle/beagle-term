using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// What an item's agent left in its folder: the newest commit, the paths that differ from main, and whether any of it is not
/// committed. Of a branch (<see cref="BacklogMain.BranchAsync"/>) without a <paramref name="Tip"/>: it could not be read now.
/// <paramref name="OffMain"/>: that commit is not one of main's.
/// </summary>
internal sealed record WorkDone(string? Tip, IReadOnlyList<string> Paths, bool Uncommitted, bool OffMain = false);

/// <summary>
/// Reads a repository for the backlog's plans, over the host's <c>git</c>: what main is now, what changed there since a
/// commit, what an agent changed, and whether that is on main. It changes nothing but the repository's own copy of
/// <c>origin</c>'s main branch, which it brings up to date at most once in <see cref="FetchEvery"/>.
/// <para>What cannot be told is never reported as "nothing changed": it is an error, or the whole repository
/// (<see cref="Everything"/>).</para>
/// </summary>
internal sealed class BacklogMain(TimeProvider? time = null)
{
    /// <summary>All of the repository, as a path (<see cref="WorkArea.Normalize"/>).</summary>
    internal static readonly IReadOnlyList<string> Everything = [""];
    /// <summary>
    /// Stands for the commit in a folder without git: there is no main to compare with and no copy to work on, so the
    /// whole folder is one area and its items run one after the other (<c>BacklogService.SetPlan</c>).
    /// </summary>
    internal static readonly string NoGit = "files:" + new string('0', 40);
    internal static readonly TimeSpan FetchEvery = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(25), ReadTimeout = TimeSpan.FromSeconds(15);
    /// <summary>How many of main's commits are compared with an item's work to find the one it became.</summary>
    private const int MaxCompared = 50;
    /// <summary>More paths than this do not go on a command line; the work then counts as not found on main.</summary>
    private const int MaxComparedPaths = 500;
    /// <summary>More changed paths than this are not kept one by one: the change then counts as one of the whole repository.</summary>
    internal const int MaxPaths = 5000;

    private sealed class Fetched
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long? At;
        public bool Failed;
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Fetched> _fetched = new(StringComparer.Ordinal);

    /// <summary>Main now, and what changed since <paramref name="since"/> (null: nothing is compared).</summary>
    public async Task<MainNow> ReadAsync(string folder, string? since, CancellationToken ct)
    {
        if (RepoIdentityResolver.Locate(folder) is null)
            return Directory.Exists(folder) ? new MainNow(NoGit, since is null || since == NoGit ? [] : Everything) : new MainNow(null, [], "The project's folder is gone");
        var (reference, remote) = await MainOfAsync(folder, ct).ConfigureAwait(false);
        if (reference is null) return new MainNow(null, [], "The repository has no main branch");
        if (remote && !await FetchAsync(folder, reference["refs/remotes/origin/".Length..], ct).ConfigureAwait(false))
            return new MainNow(null, [], "The project's main branch can't be fetched from its remote");
        if (await ShaAsync(folder, reference, ct).ConfigureAwait(false) is not { } head)
            return new MainNow(null, [], "The project's main branch can't be read");
        return new MainNow(head, since is null || since == head ? [] : await ChangedAsync(folder, since, head, ct).ConfigureAwait(false));
    }

    /// <summary>The paths that differ between two commits; <see cref="Everything"/> when one is gone or there are too many to read.</summary>
    public async Task<IReadOnlyList<string>> ChangedAsync(string folder, string from, string to, CancellationToken ct) =>
        await PathsAsync(folder, ["diff", "--name-only", "--no-renames", "--no-ext-diff", "-z", "--end-of-options", from, to, "--"], ct).ConfigureAwait(false) ?? Everything;

    /// <summary>What was changed in an item's folder compared with where it left main. Null when it cannot be read.</summary>
    public async Task<WorkDone?> WorkAsync(string folder, CancellationToken ct)
    {
        if (!Directory.Exists(folder)) return null;
        var (reference, _) = await MainOfAsync(folder, ct).ConfigureAwait(false);
        if (reference is null || await ShaAsync(folder, "HEAD", ct).ConfigureAwait(false) is not { } tip) return null;
        if (await ForkAsync(folder, tip, reference, ct).ConfigureAwait(false) is not { } fork) return null;
        // Against the commit it left main at, so what it took over from main since is not its own.
        var changed = await PathsAsync(folder, ["diff", "--name-only", "--no-renames", "--no-ext-diff", "-z", fork, "--"], ct).ConfigureAwait(false);
        var added = await PathsAsync(folder, ["ls-files", "--others", "--exclude-standard", "--full-name", "-z", "--", ":/"], ct).ConfigureAwait(false);
        var open = await PathsAsync(folder, ["diff", "--name-only", "--no-renames", "--no-ext-diff", "-z", "HEAD", "--"], ct).ConfigureAwait(false);
        if (changed is null || added is null || open is null) return new WorkDone(tip, Everything, Uncommitted: true, OffMain: fork != tip);
        return new WorkDone(tip, [.. changed.Concat(added).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], added.Count + open.Count > 0, OffMain: fork != tip);
    }

    /// <summary>
    /// What a branch changed since it left main, wherever it is checked out. Null when it is main itself, or is neither here
    /// nor on the remote (any more); without a tip when that cannot be told now.
    /// </summary>
    public async Task<WorkDone?> BranchAsync(string folder, string branch, CancellationToken ct)
    {
        var unknown = new WorkDone(null, Everything, false);
        var (reference, _) = await MainOfAsync(folder, ct).ConfigureAwait(false);
        if (reference is null) return unknown;
        if (reference == "refs/heads/" + branch || reference == "refs/remotes/origin/" + branch) return null;
        var (tip, told) = await CommitAsync(folder, "refs/heads/" + branch, ct).ConfigureAwait(false);
        if (told && tip is null) (tip, told) = await CommitAsync(folder, "refs/remotes/origin/" + branch, ct).ConfigureAwait(false);
        return !told ? unknown : tip is null ? null : await ChangedByAsync(folder, tip, ct).ConfigureAwait(false);
    }

    /// <summary>What the work up to <paramref name="tip"/> changed since it left main; <see cref="Everything"/> when that cannot be read.</summary>
    public async Task<WorkDone> ChangedByAsync(string folder, string tip, CancellationToken ct)
    {
        var (reference, _) = await MainOfAsync(folder, ct).ConfigureAwait(false);
        if (reference is null) return new WorkDone(tip, Everything, false);
        var fork = await ForkAsync(folder, tip, reference, ct).ConfigureAwait(false);
        return new WorkDone(tip, fork is null ? Everything : fork == tip ? [] : await ChangedAsync(folder, fork, tip, ct).ConfigureAwait(false), false, OffMain: fork is not null && fork != tip);
    }

    /// <summary>
    /// Whether the work up to <paramref name="tip"/> is on main: the commit itself is, or one of main's commits since has
    /// every file it changed exactly as it left them (a squash merge). False also when it cannot be told.
    /// </summary>
    public async Task<bool> HasLandedAsync(string folder, string tip, CancellationToken ct)
    {
        var (reference, _) = await MainOfAsync(folder, ct).ConfigureAwait(false);
        if (reference is null || await ForkAsync(folder, tip, reference, ct).ConfigureAwait(false) is not { } fork) return false;
        if (fork == tip) return true;
        var paths = await PathsAsync(folder, ["diff", "--name-only", "--no-renames", "--no-ext-diff", "-z", fork, tip, "--"], ct).ConfigureAwait(false);
        if (paths is null || paths.Count > MaxComparedPaths) return false;
        if (paths.Count == 0) return true;
        string[] only = ["--", .. paths.Select(p => ":(top,literal)" + p)];
        var log = await GitAsync(folder, ["rev-list", "--first-parent", "--max-count=" + MaxCompared, "--reverse", $"{fork}..{reference}", .. only], ReadTimeout, ct).ConfigureAwait(false);
        if (log.ExitCode != 0) return false;
        foreach (var commit in log.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var same = await GitAsync(folder, ["diff", "--quiet", "--no-ext-diff", tip, commit.Trim(), .. only], ReadTimeout, ct).ConfigureAwait(false);
            if (same.ExitCode == 0 && !same.TimedOut) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether a commit that has landed was made beside main: it came in by a merge, or as another commit (a squash). One of main's
    /// own line, which a folder also stands on that only took main over, was not. False when it cannot be told.
    /// </summary>
    public async Task<bool> WasOffMainAsync(string folder, string tip, CancellationToken ct)
    {
        var (reference, _) = await MainOfAsync(folder, ct).ConfigureAwait(false);
        if (reference is null || await ForkAsync(folder, tip, reference, ct).ConfigureAwait(false) is not { } fork) return false;
        if (fork != tip) return true;
        var since = await GitAsync(folder, ["rev-list", "--first-parent", $"{tip}..{reference}"], ReadTimeout, ct).ConfigureAwait(false);
        if (since.ExitCode != 0 || since.TimedOut || since.Truncated) return false;
        // The oldest of main's commits that does not hold it follows it directly, when it is one of main's own.
        return since.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries) is [.., var next]
            && await ShaAsync(folder, next.Trim() + "^1", ct).ConfigureAwait(false) is { } before && before != tip;
    }

    /// <summary>The branch work ends up on: <c>origin</c>'s own default, else its main or master; without a remote the local one, else what is checked out.</summary>
    private static async Task<(string? Reference, bool Remote)> MainOfAsync(string folder, CancellationToken ct)
    {
        var named = await GitAsync(folder, ["symbolic-ref", "--quiet", "refs/remotes/origin/HEAD"], ReadTimeout, ct).ConfigureAwait(false);
        if (named.TimedOut) return (null, false);
        var target = named.Stdout.Trim();
        if (named.ExitCode == 0 && target.StartsWith("refs/remotes/origin/", StringComparison.Ordinal)) return (target, true);
        foreach (var candidate in new[] { "refs/remotes/origin/main", "refs/remotes/origin/master", "refs/heads/main", "refs/heads/master", "HEAD" })
        {
            var (sha, told) = await CommitAsync(folder, candidate, ct).ConfigureAwait(false);
            // The next one would be another branch, and work could count as merged into it.
            if (!told) return (null, false);
            if (sha is not null) return (candidate, candidate.StartsWith("refs/remotes/", StringComparison.Ordinal));
        }
        return (null, false);
    }

    /// <summary>Brings the copy of origin's main up to date, unless that was tried a moment ago. False: it is not known to be.</summary>
    private async Task<bool> FetchAsync(string folder, string branch, CancellationToken ct)
    {
        var common = await GitAsync(folder, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ReadTimeout, ct).ConfigureAwait(false);
        var state = _fetched.GetOrAdd(common.ExitCode == 0 ? common.Stdout.Trim() : folder, _ => new Fetched());
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (state.At is { } at && _time.GetElapsedTime(at) < FetchEvery) return !state.Failed;
            var fetch = await GitAsync(folder, ["fetch", "--quiet", "--no-tags", "--no-recurse-submodules", "--no-auto-maintenance", "--no-write-fetch-head",
                "origin", $"+refs/heads/{branch}:refs/remotes/origin/{branch}"], FetchTimeout, ct).ConfigureAwait(false);
            (state.At, state.Failed) = (_time.GetTimestamp(), fetch.ExitCode != 0 || fetch.TimedOut);
            // What git says can hold the remote's address, and that can hold a password.
            if (state.Failed) ServerLog.Log($"backlog: fetching {branch} for {folder} failed ({(fetch.TimedOut ? "no answer in time" : "exit " + fetch.ExitCode)})");
            return !state.Failed;
        }
        finally { state.Gate.Release(); }
    }

    private static async Task<string?> ShaAsync(string folder, string reference, CancellationToken ct) =>
        (await CommitAsync(folder, reference, ct).ConfigureAwait(false)).Sha;

    /// <summary>The commit a name stands for, or null when there is no such name; <c>Told</c> is false when git gave no answer to that.</summary>
    private static async Task<(string? Sha, bool Told)> CommitAsync(string folder, string reference, CancellationToken ct)
    {
        var r = await GitAsync(folder, ["rev-parse", "--verify", "--quiet", "--end-of-options", reference + "^{commit}"], ReadTimeout, ct).ConfigureAwait(false);
        if (!r.TimedOut && r.ExitCode == 0 && r.Stdout.Trim() is { Length: > 0 } sha) return (sha, true);
        return (null, !r.TimedOut && r.ExitCode == 1);
    }

    private static async Task<string?> ForkAsync(string folder, string tip, string reference, CancellationToken ct)
    {
        var r = await GitAsync(folder, ["merge-base", tip, reference], ReadTimeout, ct).ConfigureAwait(false);
        return r.ExitCode == 0 && r.Stdout.Trim() is { Length: > 0 } sha ? sha : null;
    }

    private static async Task<IReadOnlyList<string>?> PathsAsync(string folder, IReadOnlyList<string> args, CancellationToken ct)
    {
        var r = await GitAsync(folder, args, ReadTimeout, ct).ConfigureAwait(false);
        if (r.ExitCode != 0 || r.TimedOut || r.Truncated) return null;
        var paths = r.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return paths.Length > MaxPaths ? null : paths;
    }

    private static Task<ProcessRunner.BoundedResult> GitAsync(string folder, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
        ProcessRunner.RunCappedAsync("git",
            ["-C", folder, "-c", "core.fsmonitor=false", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"), .. args], ct,
            new ProcessRunner.Options
            {
                Timeout = timeout,
                MaxOutputBytes = 4 << 20,
                NullStandardInput = true,
                OutputEncoding = System.Text.Encoding.UTF8,
                // Nobody is there to answer: a remote that asks for a password fails instead, and opens no window.
                Environment = new Dictionary<string, string>
                {
                    ["GIT_TERMINAL_PROMPT"] = "0", ["GCM_INTERACTIVE"] = "never", ["SSH_ASKPASS_REQUIRE"] = "never",
                    ["GIT_OPTIONAL_LOCKS"] = "0", ["LC_ALL"] = "C",
                },
            });
}
