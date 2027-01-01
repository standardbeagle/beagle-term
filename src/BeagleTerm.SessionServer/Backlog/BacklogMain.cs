using System.Collections.Concurrent;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Capabilities;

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
/// <para>Main is the repository's own default, or the base branch a caller names (<see cref="BacklogItem.BaseBranch"/>).</para>
/// <para>Work whose pull request was merged is finished, whatever branch it was merged into (<see cref="MergedBranches"/>).</para>
/// <para>What cannot be told is never reported as "nothing changed": it is an error, or the whole repository
/// (<see cref="Everything"/>).</para>
/// </summary>
internal sealed class BacklogMain(TimeProvider? time = null, MergedBranches? merged = null)
{
    /// <summary>All of the repository, as a path (<see cref="WorkArea.Normalize"/>).</summary>
    internal static readonly IReadOnlyList<string> Everything = [""];
    /// <summary>
    /// Stands for the commit in a folder without git: there is no main to compare with and no copy to work on, so the
    /// whole folder is one area and its items run one after the other (<c>BacklogService.SetPlan</c>).
    /// </summary>
    internal static readonly string NoGit = "files:" + new string('0', 40);
    internal static readonly TimeSpan FetchEvery = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(25);
    /// <summary>How many of main's commits are compared with an item's work to find the one it became.</summary>
    private const int MaxCompared = 50;
    /// <summary>More paths than this do not go on a command line; the work then counts as not found on main.</summary>
    private const int MaxComparedPaths = 500;

    private const string Origin = "refs/remotes/origin/", Heads = "refs/heads/";

    private enum Fetch { Done, Failed, NoBranch }

    private sealed class Fetched
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long? At;
        public Fetch Result;
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    public MergedBranches Merged { get; } = merged ?? new(null, time);
    private readonly ConcurrentDictionary<(string Repository, string Branch), Fetched> _fetched = new();
    /// <summary>What git calls the shared folder of a repository, which is what its merges are on record under, by <see cref="RepositoryGit.PlaceOf"/>.</summary>
    private readonly ConcurrentDictionary<string, string> _names = new(StringComparer.Ordinal);
    /// <summary>When a repository was last seen to have a merged commit. Git throws away what no branch has, so it is asked again after <see cref="HadFor"/>.</summary>
    private readonly ConcurrentDictionary<(string Repository, string Commit), long> _had = new();
    private static readonly TimeSpan HadFor = TimeSpan.FromDays(1);

    /// <summary>Main now, and what changed since <paramref name="since"/> (null: nothing is compared).</summary>
    public async Task<MainNow> ReadAsync(string folder, string? since, CancellationToken ct, string? baseBranch = null)
    {
        if (RepoIdentityResolver.Locate(folder) is null)
            return Directory.Exists(folder) && baseBranch is not null ? new MainNow(null, [], $"The project's folder is not in git, so it has no branch {baseBranch}")
                : Directory.Exists(folder) ? new MainNow(NoGit, since is null || since == NoGit ? [] : Everything) : new MainNow(null, [], "The project's folder is gone");
        var name = baseBranch is null ? "The project's main branch" : $"The branch {baseBranch}";
        // One that is named may never have been fetched, so the remote is asked before it is looked for here.
        var fetched = baseBranch is null ? Fetch.Done : await HasOriginAsync(folder, ct).ConfigureAwait(false) switch
        {
            true => await FetchAsync(folder, baseBranch, ct).ConfigureAwait(false),
            false => Fetch.Done,
            null => Fetch.Failed,
        };
        if (fetched == Fetch.Failed) return new MainNow(null, [], $"{name} can't be fetched from its remote");
        var refs = new GitRefs();
        var (reference, remote, head) = await refs.MainAsync(folder, ct, baseBranch).ConfigureAwait(false);
        // Not on the remote: one that was never pushed is here all the same, and what is left of one that was removed there is not the branch.
        if (baseBranch is not null && (reference is null || fetched == Fetch.NoBranch && remote))
            return (await refs.TipAsync(folder, Heads + baseBranch, ct).ConfigureAwait(false)).Told
                ? new MainNow(null, [], $"The repository has no branch {baseBranch}") { NoBranch = true } : new MainNow(null, [], $"{name} can't be read");
        if (reference is null) return new MainNow(null, [], "The repository has no main branch");
        if (baseBranch is null && remote)
        {
            if (await FetchAsync(folder, reference[Origin.Length..], ct).ConfigureAwait(false) != Fetch.Done)
                return new MainNow(null, [], $"{name} can't be fetched from its remote");
            head = (await new GitRefs().TipAsync(folder, reference, ct).ConfigureAwait(false)).Sha;
        }
        if (head is null)
            return new MainNow(null, [], $"{name} can't be read");
        return new MainNow(head, since is null || since == head ? [] : await ChangedAsync(folder, since, head, ct).ConfigureAwait(false))
            { Branch = reference.StartsWith(Origin, StringComparison.Ordinal) ? reference[Origin.Length..] : reference.StartsWith(Heads, StringComparison.Ordinal) ? reference[Heads.Length..] : null };
    }

    /// <summary>The paths that differ between two commits; <see cref="Everything"/> when one is gone or there are too many to read.</summary>
    public async Task<IReadOnlyList<string>> ChangedAsync(string folder, string from, string to, CancellationToken ct) =>
        await RepositoryGit.ChangedAsync(folder, from, to, ct).ConfigureAwait(false) ?? Everything;

    /// <summary>
    /// The paths each commit of main's own line changed within <paramref name="within"/>, a merge with all it brought. From the copy of main that
    /// is here: nothing is fetched. Null when it cannot be read.
    /// </summary>
    public async Task<IReadOnlyList<IReadOnlyList<string>>?> RecentCommitsAsync(string folder, TimeSpan within, CancellationToken ct, string? baseBranch = null)
    {
        if (RepoIdentityResolver.Locate(folder) is null) return null;
        if ((await new GitRefs().MainAsync(folder, ct, baseBranch).ConfigureAwait(false)).Sha is not { } head) return null;
        var since = (_time.GetUtcNow() - within).UtcDateTime.ToString("s") + "Z";
        // Each commit begins with \x01; its paths end with \0, the first after a line break.
        var log = await RepositoryGit.ReadAsync(folder, ["log", "--first-parent", "-m", "--name-only", "--no-renames", "--no-ext-diff", "-z", "--format=%x01",
            "--since=" + since, "--end-of-options", head, "--"], ct).ConfigureAwait(false);
        if (log.ExitCode != 0 || log.TimedOut || log.Truncated) return null;
        return [.. log.Stdout.Split('\x01', StringSplitOptions.RemoveEmptyEntries)
            .Select(c => c.Split('\0').Select(p => p.TrimStart('\n')).Where(p => p.Length > 0).ToArray())];
    }

    /// <summary>What was changed in an item's folder compared with where it left main. Null when it cannot be read.</summary>
    /// <param name="refs">What this look has read of main; null: it is read now.</param>
    public async Task<WorkDone?> WorkAsync(string folder, CancellationToken ct, string? baseBranch = null, GitRefs? refs = null)
    {
        if (!Directory.Exists(folder)) return null;
        var (head, open) = await UncommittedAsync(folder, ct).ConfigureAwait(false);
        if ((head ?? await ShaAsync(folder, "HEAD", ct).ConfigureAwait(false)) is not { } tip) return null;
        if ((await (refs ?? new()).MainAsync(folder, ct, baseBranch).ConfigureAwait(false)).Sha is not { } main) return null;
        if (await RepositoryGit.ForkAsync(folder, tip, main, ct).ConfigureAwait(false) is not { } fork) return null;
        // Against the commit it left main at, so what it took over from main since is not its own.
        var changed = fork == tip ? [] : await RepositoryGit.ChangedAsync(folder, fork, tip, ct).ConfigureAwait(false);
        if (changed is null || open is null) return new WorkDone(tip, Everything, Uncommitted: true, OffMain: fork != tip);
        return new WorkDone(tip, [.. changed.Concat(open).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], open.Count > 0, OffMain: fork != tip);
    }

    /// <summary>The commit a folder stands on and the files there that are not committed, new ones too, as they are now. No files: they could not be read, or are too many.</summary>
    private static async Task<(string? Head, IReadOnlyList<string>? Files)> UncommittedAsync(string folder, CancellationToken ct)
    {
        // Files a submodule does not know are its own matter, as for git diff.
        var r = await RepositoryGit.ReadAsync(folder, ["-c", "diff.ignoreSubmodules=untracked", "status", "--porcelain=v2", "--branch", "-z", "--no-renames", "--untracked-files=all"], ct).ConfigureAwait(false);
        if (r is not { ExitCode: 0, TimedOut: false, Truncated: false }) return (null, null);
        const string Oid = "# branch.oid ";
        string? head = null;
        List<string> files = [];
        foreach (var line in r.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith(Oid, StringComparison.Ordinal)) head = line[Oid.Length..];
            if (line[0] == '#') continue;
            // The path is the last of a fixed number of fields, and may hold blanks itself.
            var fields = line[0] switch { '?' => 2, '1' => 9, 'u' => 11, _ => 0 };
            if (fields == 0 || line.Split(' ', fields) is not { } parts || parts.Length != fields) return (null, null);
            files.Add(parts[^1]);
        }
        // Before the first commit there is none.
        return head is null or "(initial)" ? (null, null) : (head, files.Count > RepositoryGit.MaxPaths ? null : files);
    }

    /// <summary>
    /// What a branch changed since it left main, wherever it is checked out. Null when it is main itself, the default one too, or is neither here
    /// nor on the remote (any more); without a tip when that cannot be told now.
    /// </summary>
    /// <param name="refs">What this look has read of the branches; null: they are read now.</param>
    public async Task<WorkDone?> BranchAsync(string folder, string branch, CancellationToken ct, string? baseBranch = null, GitRefs? refs = null)
    {
        refs ??= new();
        var unknown = new WorkDone(null, Everything, false);
        var (reference, _, _) = await refs.MainAsync(folder, ct, baseBranch).ConfigureAwait(false);
        if (reference is null) return unknown;
        if (IsBranch(reference) || baseBranch is not null && IsBranch((await refs.MainAsync(folder, ct).ConfigureAwait(false)).Reference)) return null;
        var (tip, told) = await refs.TipAsync(folder, Heads + branch, ct).ConfigureAwait(false);
        if (told && tip is null) (tip, told) = await refs.TipAsync(folder, Origin + branch, ct).ConfigureAwait(false);
        return !told ? unknown : tip is null ? null : await ChangedByAsync(folder, tip, ct, baseBranch, refs).ConfigureAwait(false);

        bool IsBranch(string? main) => main == Heads + branch || main == Origin + branch;
    }

    /// <summary>What the work up to <paramref name="tip"/> changed since it left main; <see cref="Everything"/> when that cannot be read.</summary>
    public async Task<WorkDone> ChangedByAsync(string folder, string tip, CancellationToken ct, string? baseBranch = null, GitRefs? refs = null)
    {
        if ((await (refs ?? new()).MainAsync(folder, ct, baseBranch).ConfigureAwait(false)).Sha is not { } main) return new WorkDone(tip, Everything, false);
        var fork = await RepositoryGit.ForkAsync(folder, tip, main, ct).ConfigureAwait(false);
        return new WorkDone(tip, fork is null ? Everything : fork == tip ? [] : await ChangedAsync(folder, fork, tip, ct).ConfigureAwait(false), false, OffMain: fork is not null && fork != tip);
    }

    /// <summary>
    /// Whether the work up to <paramref name="tip"/> is on main: the commit itself is, or one of main's commits since has
    /// every file it changed exactly as it left them (a squash merge). So is work whose pull request was merged, into whatever branch. False
    /// also when it cannot be told.
    /// </summary>
    /// <param name="of">The branches it is the work of (<see cref="MergedBranches.HeadsOf"/>).</param>
    /// <param name="refs">What was read for this very decision; null: main is read now.</param>
    public async Task<bool> HasLandedAsync(string folder, string tip, CancellationToken ct, string? baseBranch = null, Func<string, bool>? of = null, GitRefs? refs = null)
    {
        var (_, _, main) = await (refs ?? new()).MainAsync(folder, ct, baseBranch).ConfigureAwait(false);
        if (await MergedHeadsAsync(folder, tip, of, ct).ConfigureAwait(false) is { Count: > 0 } merged
            && await CountAsync(folder, [tip], main is null ? merged : [main, .. merged], ct).ConfigureAwait(false) == 0) return true;
        if (main is null || await RepositoryGit.ForkAsync(folder, tip, main, ct).ConfigureAwait(false) is not { } fork) return false;
        if (fork == tip) return true;
        var paths = await RepositoryGit.ChangedAsync(folder, fork, tip, ct).ConfigureAwait(false);
        if (paths is null || paths.Count > MaxComparedPaths) return false;
        if (paths.Count == 0) return true;
        string[] only = ["--", .. paths.Select(p => ":(top,literal)" + p)];
        var log = await RepositoryGit.AboutCommitsAsync(folder, [fork, main], ["rev-list", "--first-parent", "--max-count=" + MaxCompared, "--reverse", $"{fork}..{main}", .. only], ct).ConfigureAwait(false);
        if (log.ExitCode != 0) return false;
        foreach (var commit in log.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(c => c.Trim()))
        {
            var same = await RepositoryGit.AboutCommitsAsync(folder, [tip, commit], ["diff", "--quiet", "--no-ext-diff", tip, commit, .. only], ct).ConfigureAwait(false);
            if (same.ExitCode == 0 && !same.TimedOut) return true;
        }
        return false;
    }

    /// <summary>
    /// How many commits up to any of <paramref name="tips"/>, made on <paramref name="branch"/> after <paramref name="since"/>, are neither merged
    /// nor on the branch they end on, and which that is, null for the default. No count when that cannot be told.
    /// </summary>
    public async Task<(int? Commits, string? Target)> NotHeldAsync(string folder, string branch, IReadOnlyList<string> tips, string since, CancellationToken ct, string? baseBranch = null)
    {
        var refs = new GitRefs();
        var (reference, _, main) = await refs.MainAsync(folder, ct, baseBranch).ConfigureAwait(false);
        List<string> held = [since];
        // One that can't be read is named all the same: git then counts nothing.
        if (reference is not (null or "HEAD")) held.Add(main ?? reference);
        var target = baseBranch;
        if (await refs.Of(folder).RepositoryAsync(folder, ct).ConfigureAwait(false) is { } repository && Merged.IntoOf(repository, branch) is { Told: true } request)
        {
            target = request.Into;
            // Read anew: what is left here of a branch that is gone from the remote holds nothing for sure.
            if (target != baseBranch && await ReadAsync(folder, null, ct, target).ConfigureAwait(false) is { Head: { } head, Branch: not null }) held.Add(head);
        }
        held.AddRange(await MergedHeadsAsync(folder, tips[^1], b => b == branch, ct).ConfigureAwait(false));
        return (await CountAsync(folder, tips, held, ct).ConfigureAwait(false), target);
    }

    private static async Task<int?> CountAsync(string folder, IReadOnlyList<string> tips, IReadOnlyList<string> held, CancellationToken ct)
    {
        var own = await RepositoryGit.AboutCommitsAsync(folder, [.. tips, .. held], ["rev-list", "--count", .. tips, "--not", .. held, "--"], ct).ConfigureAwait(false);
        return own is { ExitCode: 0, TimedOut: false } && int.TryParse(own.Stdout.Trim(), out var count) ? count : null;
    }

    /// <summary>The merged commits of these branches that the repository has; one it lacks (others pushed to the request too) is fetched, and left out when it can't be had.</summary>
    public async Task<IReadOnlyList<string>> MergedHeadsAsync(string folder, string tip, Func<string, bool>? of, CancellationToken ct)
    {
        if (Merged.IsEmpty) return [];
        var place = RepositoryGit.PlaceOf(folder);
        if (place is null || !_names.TryGetValue(place, out var repository))
        {
            if (await RepositoryGit.CommonAsync(folder, ct).ConfigureAwait(false) is not { } named) return [];
            repository = named;
            if (place is not null) _names[place] = named;
        }
        List<string> there = [];
        foreach (var head in Merged.HeadsOf(repository, tip, of))
            if (_had.TryGetValue((repository, head), out var at) && _time.GetElapsedTime(at) < HadFor) there.Add(head);
            else if (await ShaAsync(folder, head, ct).ConfigureAwait(false) is not null
                || await FetchAsync(folder, head, ct, commit: true).ConfigureAwait(false) == Fetch.Done && await ShaAsync(folder, head, ct).ConfigureAwait(false) is not null)
            {
                _had[(repository, head)] = _time.GetTimestamp();
                there.Add(head);
            }
        return there;
    }

    /// <summary>
    /// Whether a commit that has landed was made beside main: it came in by a merge, or as another commit (a squash). One of main's
    /// own line, which a folder also stands on that only took main over, was not. False when it cannot be told.
    /// </summary>
    public async Task<bool> WasOffMainAsync(string folder, string tip, CancellationToken ct, string? baseBranch = null)
    {
        if ((await new GitRefs().MainAsync(folder, ct, baseBranch).ConfigureAwait(false)).Sha is not { } main || await RepositoryGit.ForkAsync(folder, tip, main, ct).ConfigureAwait(false) is not { } fork) return false;
        if (fork != tip) return true;
        var since = await RepositoryGit.AboutCommitsAsync(folder, [tip, main], ["rev-list", "--first-parent", $"{tip}..{main}"], ct).ConfigureAwait(false);
        if (since.ExitCode != 0 || since.TimedOut || since.Truncated) return false;
        // The oldest of main's commits that does not hold it follows it directly, when it is one of main's own.
        return since.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries) is [.., var next]
            && await ShaAsync(folder, next.Trim() + "^1", ct).ConfigureAwait(false) is { } before && before != tip;
    }

    /// <summary>Whether the repository has a remote to ask; null: git did not say.</summary>
    private static async Task<bool?> HasOriginAsync(string folder, CancellationToken ct) =>
        await RepositoryGit.ReadAsync(folder, ["config", "--get", "remote.origin.url"], ct).ConfigureAwait(false) switch
        {
            { ExitCode: 0, TimedOut: false } => true,
            { ExitCode: 1, TimedOut: false } => false,
            _ => null,
        };

    /// <summary>Brings the copy of a branch of origin up to date, unless that was tried a moment ago.</summary>
    /// <param name="commit">It is not a branch but a commit, which is only brought here.</param>
    private async Task<Fetch> FetchAsync(string folder, string branch, CancellationToken ct, bool commit = false)
    {
        var state = _fetched.GetOrAdd((RepositoryGit.PlaceOf(folder) ?? folder, branch), _ => new Fetched());
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (state.At is { } at && _time.GetElapsedTime(at) < FetchEvery) return state.Result;
            var fetch = await RepositoryGit.ReadAsync(folder, ["fetch", "--quiet", "--no-tags", "--no-recurse-submodules", "--no-auto-maintenance", "--no-write-fetch-head",
                "origin", commit ? branch : $"+refs/heads/{branch}:refs/remotes/origin/{branch}"], ct, FetchTimeout).ConfigureAwait(false);
            var result = fetch is { ExitCode: 0, TimedOut: false } ? Fetch.Done
                : !commit && !fetch.TimedOut && await RepositoryGit.ReadAsync(folder, ["ls-remote", "--exit-code", "origin", "refs/heads/" + branch], ct, FetchTimeout).ConfigureAwait(false)
                    is { ExitCode: 2, TimedOut: false } ? Fetch.NoBranch : Fetch.Failed;
            (state.At, state.Result) = (_time.GetTimestamp(), result);
            // What git says can hold the remote's address, and that can hold a password.
            if (result != Fetch.Done) ServerLog.Log($"backlog: fetching {branch} for {folder} failed ({(fetch.TimedOut ? "no answer in time" : "exit " + fetch.ExitCode)})");
            return result;
        }
        finally { state.Gate.Release(); }
    }

    private static async Task<string?> ShaAsync(string folder, string reference, CancellationToken ct) =>
        (await RepositoryGit.CommitAsync(folder, reference, ct).ConfigureAwait(false)).Sha;
}
