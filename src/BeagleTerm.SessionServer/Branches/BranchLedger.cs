using System.Collections.Concurrent;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>The branches of one project on this host, as they were at <paramref name="At"/>.</summary>
/// <param name="Problem">Why some of them, or all, could not be read. Nobody may take what is missing for merged.</param>
/// <param name="Dropped">Branches that were given up on record and are still there: their folder was in use, or the remote out of reach.</param>
/// <param name="Unread">A repository of it could not be read at all, so there can be branches that are not in the list.</param>
internal sealed record ProjectBranches(string Project, DateTime At, IReadOnlyList<BranchWork> Branches, string? Problem, IReadOnlyList<string> Dropped, bool Unread = false)
{
    public IEnumerable<BranchWork> Leftovers => Branches.Where(b => b.Standing == BranchStanding.Leftover);
    public IEnumerable<BranchWork> NotOnMain => Branches.Where(b => b.Standing != BranchStanding.Merged);
}

/// <summary>Who is in a branch's folder now, and who was seen on the branch last.</summary>
/// <param name="AtWork">The terminals whose agent works there at this moment.</param>
/// <param name="InUse">Somebody has the folder open, at work or not: it is not taken from under them.</param>
/// <param name="LastAt">When somebody was last at it, those who only came to settle it left out.</param>
internal sealed record BranchWorkers(IReadOnlyList<string> AtWork, bool InUse, string? Agent, DateTime? LastAt = null)
{
    public static readonly BranchWorkers None = new([], false, null);
}

/// <summary>
/// The one owner of the question "which work of this project is not on main?" (statewalk model <c>branch-lifecycle</c>). It reads every
/// branch and worktree of the project's repositories on this host (<see cref="BranchReader"/>), what GitHub was last heard to say of their
/// requests, and who is at work, and judges each by <see cref="BranchRule"/>. Every client and the backlog ask here.
/// <para>
/// It also holds the only two ways a branch goes: <see cref="TidyAsync"/> once its work is on main, and <see cref="DropAsync"/>, which is
/// on record with a copy of its commits.
/// </para>
/// </summary>
internal sealed class BranchLedger(BacklogMain main, BranchDrops drops, TimeProvider? time = null)
{
    internal const int MaxReason = 500;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly BranchReader _reader = new(main);
    private readonly ConcurrentDictionary<string, ProjectBranches> _last = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    /// <summary>Folders of the project's repositories on this host.</summary>
    public Func<string, IReadOnlyList<string>> FoldersOf { get; init; } = _ => [];
    /// <summary>What GitHub says of the project; null: it could not be asked.</summary>
    public Func<string, CancellationToken, Task<GitHubWork?>> RequestsOf { get; init; } = (_, _) => Task.FromResult<GitHubWork?>(null);
    public Func<string, BranchFacts, BranchWorkers> WorkersOf { get; init; } = (_, _) => BranchWorkers.None;
    /// <summary>How long nobody has touched a branch before its work counts as left behind.</summary>
    public TimeSpan Quiet { get; set; } = BranchRule.DefaultQuiet;
    public BranchDrops Drops => drops;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>The last look; null: there was none in this daemon's life.</summary>
    public ProjectBranches? Last(string project) => _last.GetValueOrDefault(project);

    public async Task<ProjectBranches> LookAsync(string project, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(project, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { return _last[project] = await ReadAsync(project, ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private async Task<ProjectBranches> ReadAsync(string project, CancellationToken ct)
    {
        var branches = new List<BranchWork>();
        var dropped = new List<string>();
        string? problem = null;
        var requests = await RequestsOf(project, ct).ConfigureAwait(false);
        var (repositories, closed) = await RepositoriesAsync(project, ct).ConfigureAwait(false);
        var unread = closed is not null;
        if (closed is not null) problem = $"Git can't read the repository in {closed}";
        foreach (var (folder, repository) in repositories)
        {
            // Compared with main as it is there now; where that can't be had, with the last one known, and it says so.
            if ((await main.ReadAsync(folder, null, ct).ConfigureAwait(false)).Error is { } stale) problem = stale;
            var read = await _reader.ReadAsync(folder, ct).ConfigureAwait(false);
            if (read.Error is { } error)
            {
                problem = error;
                // Without a main there is none that work could be missing from.
                unread |= error != BranchReader.NoMain;
            }
            else if (read.Cut) problem = $"The repository has more than {BranchReader.MaxBranches} branches; not all were read";
            foreach (var facts in read.Branches)
            {
                if (IsDropped(repository, facts))
                {
                    dropped.Add(facts.Name);
                    continue;
                }
                var (request, told) = RequestOf(requests, facts);
                var workers = WorkersOf(project, facts);
                // An agent can be at it for a day without a commit: it is quiet from when that agent left.
                var touched = workers.LastAt is { } at && at > facts.ChangedAt ? facts with { ChangedAt = at } : facts;
                branches.Add(new(facts, request, told, workers.Agent, BranchRule.Weigh(touched, request, workers.AtWork.Count > 0, Now, Quiet)));
            }
        }
        return new(project, Now, [.. branches.OrderByDescending(b => b.Standing).ThenBy(b => b.Facts.ChangedAt)], problem, dropped, unread);
    }

    /// <summary>Given up at this very commit, with nothing added since: what came after is work of its own.</summary>
    private bool IsDropped(string repository, BranchFacts facts) =>
        facts.Uncommitted == 0 && drops.IsDropped(repository, NameThere(facts), facts.Tip);

    /// <summary>
    /// Which of the named branches of one repository hold work that is not on main and was not dropped; for whoever would forget the last
    /// thing that names them. <c>Problem</c>: that could not be told.
    /// </summary>
    public async Task<(IReadOnlyList<BranchFacts> Left, string? Problem)> LeftAsync(string folder, IReadOnlySet<string> names, CancellationToken ct)
    {
        if (names.Count == 0 || !IsRepository(folder)) return ([], null);
        if (await CommonAsync(folder, ct).ConfigureAwait(false) is not { } common) return ([], "git can't read the repository");
        var read = await _reader.ReadAsync(folder, ct, names.Contains).ConfigureAwait(false);
        // Without a main there is none that the work could be missing from.
        if (read.Error is { } error) return ([], error == BranchReader.NoMain ? null : error);
        return ([.. read.Branches.Where(b => b is not { Commits: 0, Uncommitted: 0 } && !IsDropped(common, b))], null);
    }

    /// <summary>
    /// Each repository once, however many of its working trees the project lists: a folder of it, and its git folder. <c>Closed</c>: a folder
    /// that is a repository and that git did not open.
    /// </summary>
    private async Task<(List<(string Folder, string Repository)> Repositories, string? Closed)> RepositoriesAsync(string project, CancellationToken ct)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        string? closed = null;
        foreach (var folder in FoldersOf(project).Where(IsRepository))
        {
            if (await CommonAsync(folder, ct).ConfigureAwait(false) is { } common) found.TryAdd(common, folder);
            else closed = folder;
        }
        return ([.. found.Select(f => (f.Value, f.Key))], closed);
    }

    private static bool IsRepository(string folder) => Path.Exists(Path.Combine(folder, ".git"));

    /// <summary>The git folder that all worktrees of a repository share; null outside git.</summary>
    private static async Task<string?> CommonAsync(string folder, CancellationToken ct) =>
        await RepositoryGit.ReadAsync(folder, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct).ConfigureAwait(false)
            is { ExitCode: 0, TimedOut: false } r ? r.Stdout.Trim() : null;

    /// <summary>Its name on the remote: one that differs from the branch here is listed as <c>origin/name</c>.</summary>
    private static string NameThere(BranchFacts facts) =>
        !facts.Local && facts.Remote is { } r && facts.Name.StartsWith(r + "/", StringComparison.Ordinal) ? facts.Name[(r.Length + 1)..] : facts.Name;

    private static (BranchRequest? Request, bool Told) RequestOf(GitHubWork? work, BranchFacts facts)
    {
        if (work is null || work.State != GitHubWorkStates.Ok) return (null, work?.State == GitHubWorkStates.NotGitHub);
        var name = NameThere(facts);
        if (work.PullRequests.FirstOrDefault(p => !p.FromFork && p.Branch == name) is { } open)
            return (new(open.Number, "open", open.Url, DateTimeOffset.FromUnixTimeMilliseconds(open.UpdatedAt).UtcDateTime), true);
        if (work.Merged.FirstOrDefault(p => p.Branch == name) is { } merged) return (new(merged.Number, "merged", null, null), true);
        return (null, !work.Partial && work.PullRequestsTotal <= work.PullRequests.Count);
    }

    // ---- the two ways a branch goes -----------------------------------------------------------------------------------

    /// <summary>
    /// Removes what needs nobody any more: a branch whose work is on main, of those that go by themselves (<paramref name="ours"/>), and one
    /// that was dropped while its folder was in use or its remote out of reach. With it go its worktree and its copy on the remote where it
    /// was pushed from here. Each only as it was judged: git refuses the removal of one that moved on since. Returns how many went.
    /// </summary>
    public async Task<int> TidyAsync(string project, Func<BranchFacts, bool> ours, CancellationToken ct)
    {
        var gone = 0;
        foreach (var (folder, repository) in (await RepositoriesAsync(project, ct).ConfigureAwait(false)).Repositories)
            foreach (var facts in (await _reader.ReadAsync(folder, ct).ConfigureAwait(false)).Branches)
            {
                if (!(facts is { Local: true, Commits: 0, Uncommitted: 0 } && ours(facts)) && !IsDropped(repository, facts)) continue;
                if (WorkersOf(project, facts).InUse) continue;
                if (await RemoveAsync(folder, facts, force: false, ct).ConfigureAwait(false) is { } left) ServerLog.Log($"branches: {facts.Name} stays: {left}");
                else gone++;
            }
        return gone;
    }

    internal enum DropOutcome { Done, Later, NotFound, Changed, AtWork, OwnFolder, NotSaved }

    /// <summary>
    /// Gives a branch up, for a reason somebody states. Its commits, and one with the files nobody committed, are put in a bundle, that is
    /// checked, and the drop goes on record; only then is anything removed. A failure on the way leaves all of it where it was.
    /// <c>Later</c>: it is dropped, and what could not go now (<see cref="TidyAsync"/>) goes with a later look.
    /// </summary>
    /// <param name="tip">The commit whoever drops it has seen: work added since is not dropped unseen.</param>
    /// <param name="caller">The terminal that asks: an agent may give up its own branch, but not one another works on.</param>
    public async Task<(DropOutcome Outcome, BranchDrop? Drop)> DropAsync(string project, string branch, string tip, string reason, string by, string? caller, CancellationToken ct)
    {
        foreach (var (folder, repository) in (await RepositoriesAsync(project, ct).ConfigureAwait(false)).Repositories)
        {
            var read = await _reader.ReadAsync(folder, ct).ConfigureAwait(false);
            if (read.Branches.FirstOrDefault(b => b.Name == branch) is not { } facts) continue;
            if (facts.Tip != tip) return (DropOutcome.Changed, null);
            var workers = WorkersOf(project, facts);
            if (workers.AtWork.Any(p => p != caller)) return (DropOutcome.AtWork, null);
            // The project's own folder can't go, and main can't either.
            if (facts.Worktree is { } own && !await IsLinkedAsync(own, ct).ConfigureAwait(false)) return (DropOutcome.OwnFolder, null);
            if (facts is { Uncommitted: not 0, Worktree: { } tree })
            {
                var add = await RepositoryGit.RunAsync(tree, ["add", "--all"], ct).ConfigureAwait(false);
                var saved = add.ExitCode != 0 ? add : await RepositoryGit.RunAsync(tree, ["-c", "user.name=BeagleTerm", "-c", "user.email=beagleterm@localhost", "-c", "commit.gpgsign=false",
                    "commit", "--quiet", "--no-verify", "--allow-empty", "-m", "Files nobody had committed when the branch was dropped"], ct).ConfigureAwait(false);
                if (saved.ExitCode != 0 || (await RepositoryGit.CommitAsync(tree, "HEAD", ct).ConfigureAwait(false)).Sha is not { } with) return (DropOutcome.NotSaved, null);
                facts = facts with { Tip = with, Commits = null };
            }
            var name = NameThere(facts);
            var id = BranchDrops.IdOf(repository, name, facts.Tip);
            string? bundle = null;
            if (facts.Commits != 0)
            {
                bundle = drops.BundleFor(id);
                if (!await BundleAsync(folder, facts, read.Main!, bundle, ct).ConfigureAwait(false)) return (DropOutcome.NotSaved, null);
            }
            var drop = new BranchDrop(id, project, repository, name, facts.Tip, reason, by, Now, bundle is null ? null : Path.GetFileName(bundle));
            try { drops.Write(drop); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"branches: dropping {name} could not be put on record ({ex.GetType().Name}); nothing was removed");
                return (DropOutcome.NotSaved, null);
            }
            ServerLog.Log($"branches: {name} at {facts.Tip[..12]} was dropped by {by}");
            if (workers.InUse) return (DropOutcome.Later, drop);
            if (await RemoveAsync(folder, facts, force: true, ct).ConfigureAwait(false) is not { } left) return (DropOutcome.Done, drop);
            ServerLog.Log($"branches: {name} was dropped, and goes later: {left}");
            return (DropOutcome.Later, drop);
        }
        return (DropOutcome.NotFound, null);
    }

    /// <summary>The branch's commits that main does not have, in one file, and whether git can read them back from it.</summary>
    private async Task<bool> BundleAsync(string folder, BranchFacts facts, string mainNow, string path, CancellationToken ct)
    {
        try { drops.MakeFolder(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        // A bundle holds names, so a commit without a branch goes in as its worktree's HEAD.
        var (at, name) = facts.Detached ? (facts.Worktree!, "HEAD") : (folder, facts.Local ? "refs/heads/" + facts.Name : $"refs/remotes/{facts.Remote}/{NameThere(facts)}");
        var made = await RepositoryGit.RunAsync(at, ["bundle", "create", "--quiet", path, name, "--not", mainNow], ct).ConfigureAwait(false);
        if (made.ExitCode != 0 || made.TimedOut) return false;
        var whole = await RepositoryGit.RunAsync(at, ["bundle", "verify", "--quiet", path], ct).ConfigureAwait(false);
        var heads = await RepositoryGit.RunAsync(at, ["bundle", "list-heads", path], ct).ConfigureAwait(false);
        return whole is { ExitCode: 0, TimedOut: false } && heads.ExitCode == 0 && heads.Stdout.StartsWith(facts.Tip + " ", StringComparison.Ordinal);
    }

    /// <summary>Its worktree, the branch and its copy on the remote, in this order; what is left, in words, when one of them stayed.</summary>
    private static async Task<string?> RemoveAsync(string folder, BranchFacts facts, bool force, CancellationToken ct)
    {
        if (facts.Worktree is { } tree && Directory.Exists(tree))
        {
            if (!await IsLinkedAsync(tree, ct).ConfigureAwait(false)) return "it is checked out in the project's own folder";
            var gone = await RepositoryGit.RunAsync(folder, force ? ["worktree", "remove", "--force", "--", tree] : ["worktree", "remove", "--", tree], ct).ConfigureAwait(false);
            if (gone.ExitCode != 0) return "its worktree could not be removed";
        }
        else if (facts.Worktree is not null) await RepositoryGit.RunAsync(folder, ["worktree", "prune"], ct).ConfigureAwait(false);
        if (facts.Local && (await RepositoryGit.RunAsync(folder, ["update-ref", "-d", "refs/heads/" + facts.Name, facts.Tip], ct).ConfigureAwait(false)).ExitCode != 0)
            return "the branch moved on and was kept";
        if (facts.Remote is not { } remote) return null;
        var there = await RepositoryGit.CommitAsync(folder, $"refs/remotes/{remote}/{NameThere(facts)}", ct).ConfigureAwait(false);
        if (there.Sha is not { } seen) return null;
        // Something else was pushed there since: that is work of its own, and stays listed.
        if (seen != facts.Tip && !await HoldsAsync(folder, facts.Tip, seen, ct).ConfigureAwait(false)) return null;
        var pushed = await RepositoryGit.RunAsync(folder, ["push", "--quiet", "--no-verify", $"--force-with-lease=refs/heads/{NameThere(facts)}:{seen}", remote, ":refs/heads/" + NameThere(facts)], ct).ConfigureAwait(false);
        return pushed.ExitCode == 0 ? null : "its copy on the remote could not be removed";
    }

    private static async Task<bool> HoldsAsync(string folder, string tip, string commit, CancellationToken ct) =>
        await RepositoryGit.ReadAsync(folder, ["merge-base", "--is-ancestor", commit, tip], ct).ConfigureAwait(false) is { ExitCode: 0, TimedOut: false };

    /// <summary>A worktree that was added to a repository, not the folder the repository itself is in.</summary>
    private static async Task<bool> IsLinkedAsync(string folder, CancellationToken ct)
    {
        var r = await RepositoryGit.ReadAsync(folder, ["rev-parse", "--path-format=absolute", "--git-dir", "--git-common-dir"], ct).ConfigureAwait(false);
        return r.ExitCode == 0 && r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries) is [var own, var common] && own.Trim() != common.Trim();
    }
}
