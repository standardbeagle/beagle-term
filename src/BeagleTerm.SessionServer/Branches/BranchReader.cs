using System.Collections.Concurrent;
using System.Globalization;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>The branches other than main that work of a project ends on (<see cref="BacklogItem.BaseBranch"/>).</summary>
/// <param name="All">Each of them, by name.</param>
/// <param name="For">Which of them the work on one branch has to be on to be merged: its owner's, none when that is main. Null: nobody knows whose it is, and main or any of them will do.</param>
internal sealed record BaseBranches(IReadOnlyCollection<string> All, Func<string, IReadOnlyCollection<string>?> For)
{
    public static readonly BaseBranches None = new([], _ => []);

    /// <summary>The branch that the pull request of a branch goes into, by the branch's name; null for main. That one comes first, and what is on one of <see cref="For"/>'s is merged all the same.</summary>
    public IReadOnlyDictionary<string, string?> Requested { get; init; } = new Dictionary<string, string?>();

    public BaseBranches Without(IReadOnlyCollection<string> gone) => gone.Count == 0 ? this
        : new([.. All.Except(gone)], branch => For(branch) is { } its ? [.. its.Except(gone)] : null)
            { Requested = Requested.Where(r => r.Value is null || !gone.Contains(r.Value)).ToDictionary(StringComparer.Ordinal) };
}

/// <summary>
/// Reads from git which branches and worktrees of a repository hold work that is not on main, and that no pull request brought elsewhere: every local branch, every worktree
/// (one made by hand, or on no branch, too), and the remote's branches that were pushed from here. It changes nothing.
/// <para>
/// Pushed from here is what git itself wrote down when it did so (the reflog of the remote-tracking branch); a colleague's branch that was
/// only fetched is not ours to settle.
/// </para>
/// <para>A branch that only keeps pictures, such as those a pull request shows, is left out: it can never be merged, and is no work.</para>
/// </summary>
internal sealed class BranchReader(BacklogMain main, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    /// <summary>
    /// More than these are not read: the answer then says that it is not all (<see cref="Read.Cut"/>). One that main contains and that has no
    /// worktree needs no reading and does not count: an old repository has a thousand of them.
    /// </summary>
    internal const int MaxBranches = 1000;
    internal const string NoMain = "The repository has no main branch";
    private const int AtOnce = 4, MaxKept = 20_000;
    private const string Heads = "refs/heads/", Remotes = "refs/remotes/";

    /// <summary>Every branch but main, or why they could not be read.</summary>
    internal sealed record Read(IReadOnlyList<BranchFacts> Branches, string? Main, bool Cut = false, string? Error = null);

    /// <summary>A branch that work ends on: main, or one that an item or its project names (<paramref name="Name"/>).</summary>
    /// <param name="Outside">The branches with a commit that it does not have.</param>
    private sealed record End(string? Name, string Head, HashSet<string> Outside);

    /// <summary>Where the work of one branch may end.</summary>
    /// <param name="All">False: there is another that can't be read.</param>
    /// <param name="Name">What it is called where none of them is nearer than the others; null: main.</param>
    /// <param name="Asked">Its pull request says <paramref name="Name"/>: its commits are counted against that one, however near another is.</param>
    private sealed record Ending(IReadOnlyList<End> Ends, bool All, string? Name, bool Asked = false);

    /// <summary>What git last said of the files in a worktree, and what that worktree was at then.</summary>
    private sealed record Files(GitWorktree Tree, (DateTime WrittenAt, long Length) Index, int Count, DateTime? Changed, DateTime At);

    /// <summary>By the worktree's folder.</summary>
    private readonly ConcurrentDictionary<string, Files> _files = new(StringComparer.Ordinal);
    /// <summary>How many commits of a tip are not on a main, nor on what else was merged; for the same commits that never changes.</summary>
    private readonly ConcurrentDictionary<(string Tip, string Main), int> _counted = new();
    /// <summary>Whether the branch at a tip only keeps pictures; for one pair of commits that never changes either.</summary>
    private readonly ConcurrentDictionary<(string Tip, string Main), bool> _pictures = new();
    /// <summary>Whether a remote's branch was pushed from here, which stays so until it is at another commit.</summary>
    private readonly ConcurrentDictionary<(string Repository, string Name, string Tip), bool> _pushed = new();

    /// <summary>What a folder has checked out, by the name <see cref="ReadAsync"/> gives it: a branch, or a commit. Null: git did not say.</summary>
    public static async Task<string?> StandsOnAsync(string folder, CancellationToken ct)
    {
        var branch = await RepositoryGit.ReadAsync(folder, ["symbolic-ref", "--quiet", "--short", "HEAD"], ct).ConfigureAwait(false);
        if (branch is { ExitCode: 0, TimedOut: false } && branch.Stdout.Trim() is { Length: > 0 } name) return name;
        if (branch.TimedOut || branch.ExitCode != 1) return null;
        return (await RepositoryGit.CommitAsync(folder, "HEAD", ct).ConfigureAwait(false)).Sha is { } commit ? commit[..12] : null;
    }

    /// <summary>
    /// The branches that were made in a folder since then, by git's own record of it: the folder moved to one in the second it was made, or it is
    /// one of these, or of the folder's own, under another name. One that was there before and was only visited is none, nor is somebody's branch that was taken from
    /// the remote, nor what happened after <paramref name="until"/>: who works in the folder then is not the item's agent. Null: git did not say.
    /// </summary>
    public static async Task<IReadOnlySet<string>?> MadeInAsync(string folder, DateTime since, DateTime until, string? baseBranch, Func<string, bool> isOwn, CancellationToken ct)
    {
        const string Moved = "checkout: moving from ", Renamed = "Branch: renamed refs/heads/", To = " to ", ToBranch = " to refs/heads/";
        if (await BranchLedger.HistoryAsync(folder, "HEAD", ct).ConfigureAwait(false) is not { } history) return null;
        var visited = new Dictionary<string, HashSet<DateTime>>(StringComparer.Ordinal);
        var made = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (at, what) in history.Reverse().Where(h => h.At >= since.AddSeconds(-1) && h.At <= until))
        {
            if (what.StartsWith(Moved, StringComparison.Ordinal) && what.LastIndexOf(To, StringComparison.Ordinal) is > 0 and var to)
            {
                if (!visited.TryGetValue(what[(to + To.Length)..], out var when)) visited[what[(to + To.Length)..]] = when = [];
                when.Add(at);
            }
            else if (what.StartsWith(Renamed, StringComparison.Ordinal) && what.IndexOf(ToBranch, StringComparison.Ordinal) is > 0 and var now)
            {
                var (before, after) = (what[Renamed.Length..now], what[(now + ToBranch.Length)..]);
                if (isOwn(before) || made.Contains(before)) made.Add(after);
                else if (visited.TryGetValue(before, out var when)) visited[after] = when;
            }
        }
        foreach (var (branch, when) in visited.Where(v => !made.Contains(v.Key)))
            if (await BranchLedger.BeginningAsync(folder, branch, ct).ConfigureAwait(false) is { } began && when.Any(w => (w - began.At).Duration() <= TimeSpan.FromSeconds(1))
                && !await IsSomebodysAsync(folder, branch, began.From, since, baseBranch, b => isOwn(b) || made.Contains(b), ct).ConfigureAwait(false)) made.Add(branch);
        return made;
    }

    /// <summary>
    /// Whether a branch is one that others work on or start from: it was on a remote before its agent pushed it, or was begun from what was
    /// fetched or from another's branch there. Of main there, or the base, only a branch with a name of its own is begun anew.
    /// </summary>
    private static async Task<bool> IsSomebodysAsync(string folder, string branch, string from, DateTime since, string? baseBranch, Func<string, bool> isOwn, CancellationToken ct)
    {
        const string Remotes = "refs/remotes/";
        if (branch is "main" or "master" || branch == baseBranch || from.EndsWith("FETCH_HEAD", StringComparison.Ordinal)) return true;
        var copies = await RepositoryGit.ReadAsync(folder, ["for-each-ref", "--format=%(refname)", $"{Remotes}*/{branch}"], ct).ConfigureAwait(false);
        if (copies is not { ExitCode: 0, TimedOut: false, Truncated: false }) return true;
        foreach (var copy in copies.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (await BranchLedger.HistoryAsync(folder, copy, ct).ConfigureAwait(false) is not [.., { What: "update by push", At: var pushed }] || pushed < since.AddSeconds(-1)
                || !await BeganWithItsFirstEntryAsync(folder, copy, ct).ConfigureAwait(false)) return true;
        var full = from.StartsWith(Remotes, StringComparison.Ordinal);
        var name = full ? from[Remotes.Length..] : from;
        if (name.IndexOf('/') is not (> 0 and var slash)) return false;
        // "a/b" can be a branch here as well: git wrote down what was typed.
        if (!full && await RepositoryGit.CommitAsync(folder, Remotes + name, ct).ConfigureAwait(false) is var (tip, told))
        {
            if (!told) return true;
            if (tip is null) return false;
        }
        var there = name[(slash + 1)..];
        if (there == branch) return true;
        if (there is "main" or "master" or "HEAD" || there == baseBranch || isOwn(there)) return false;
        var head = await RepositoryGit.ReadAsync(folder, ["symbolic-ref", "--quiet", $"{Remotes}{name[..slash]}/HEAD"], ct).ConfigureAwait(false);
        return head.ExitCode != 0 || head.Stdout.Trim() != Remotes + name;
    }

    /// <summary>
    /// Whether a name did not exist before the first line of git's record of it. A clone writes none for the branches it brings, so a push to
    /// one of those is the first line too, and only the commit it stood at before tells. That is in the file alone; without one: no.
    /// </summary>
    private static async Task<bool> BeganWithItsFirstEntryAsync(string folder, string name, CancellationToken ct)
    {
        var where = await RepositoryGit.ReadAsync(folder, ["rev-parse", "--git-path", "logs/" + name], ct).ConfigureAwait(false);
        if (where is not { ExitCode: 0, TimedOut: false, Truncated: false } || where.Stdout.TrimEnd('\r', '\n') is not { Length: > 0 } path) return false;
        try
        {
            var before = new byte[40];
            await using var file = new FileStream(Path.Combine(folder, path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await file.ReadExactlyAsync(before, ct).ConfigureAwait(false);
            return before.All(b => b == (byte)'0');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>What was committed in a folder before it moved on, by git's own record of what stood there (the reflog).</summary>
    /// <param name="Left">The last commit before each move, and the branch it was made on, or the commit when it was on none; null: not known.</param>
    /// <param name="Any">False: git keeps no such record here.</param>
    internal sealed record Trail(IReadOnlyList<(string Tip, string? On)> Left, bool Any);

    /// <summary>
    /// The commits a folder has moved away from since then. What stands there now is <see cref="StandsOnAsync"/>'s, and what was only looked
    /// at, pulled or taken over by a fast-forward is none of them. Null: git did not say.
    /// </summary>
    public static async Task<Trail?> TrailAsync(string folder, DateTime since, CancellationToken ct)
    {
        var log = await RepositoryGit.ReadAsync(folder, ["log", "--walk-reflogs", "--date=unix", "--format=%H%x00%gd%x00%gs", "HEAD", "--"], ct).ConfigureAwait(false);
        if (!Whole(log)) return null;
        const string Moved = "checkout: moving from ";
        var from = new DateTimeOffset(since).ToUnixTimeSeconds();
        var left = new List<(string, string?)>();
        // Newest first: what is older than a move was done where it moved from.
        string? on = null;
        var hasMoved = false;
        var lines = Lines(log.Stdout);
        foreach (var line in lines)
        {
            if (line.Split('\0', 3) is not [var tip, var at, var what] || at.IndexOf('{') is not (>= 0 and var open)
                || !long.TryParse(at.AsSpan(open + 1).TrimEnd('}'), NumberStyles.None, CultureInfo.InvariantCulture, out var second)) return null;
            if (second < from) break;
            if (what.StartsWith(Moved, StringComparison.Ordinal) && what.IndexOf(" to ", Moved.Length, StringComparison.Ordinal) is > 0 and var end)
                (on, hasMoved) = (what[Moved.Length..end], true);
            // A branch may have been made of what a reset took away. It says nothing of where a rebase came from.
            else if (what.StartsWith("reset", StringComparison.Ordinal)) hasMoved = true;
            else if (what.StartsWith("rebase (start)", StringComparison.Ordinal)) (on, hasMoved) = (null, true);
            else if (hasMoved && what.Length > 0 && !what.StartsWith("pull", StringComparison.Ordinal) && !what.EndsWith(": Fast-forward", StringComparison.Ordinal))
            {
                left.Add((tip, on));
                hasMoved = false;
            }
        }
        return new(left, lines.Count > 0);
    }

    /// <param name="only">Those to read, by name; null: all of them.</param>
    /// <param name="bases">Other branches than main that work ends on: they are no leftovers, and neither is work that is on the one it ends on.</param>
    /// <param name="filesOf">The branches whose worktrees are asked for files that are not committed; of the others that is not told. Null: all.</param>
    /// <param name="mayKeep">Whether what was last said of a worktree's files will do (<see cref="BranchFacts.FilesAt"/> says when that was), where neither
    /// its commit nor its index moved since. Null: each is asked now, and nothing is kept.</param>
    public async Task<Read> ReadAsync(string folder, CancellationToken ct, Func<string, bool>? only = null, BaseBranches? bases = null,
        Func<BranchFacts, bool>? filesOf = null, Func<BranchFacts, bool>? mayKeep = null)
    {
        bases ??= BaseBranches.None;
        var names = new GitRefs();
        var reading = names.Of(folder);
        var (reference, _, head) = await names.MainAsync(folder, ct).ConfigureAwait(false);
        if (reference is null || reference == "HEAD") return new([], null, Error: NoMain);
        if (head is null || await reading.RefsAsync(folder, ct).ConfigureAwait(false) is not { } refs || await reading.WorktreesAsync(folder, ct).ConfigureAwait(false) is not { } trees)
            return new([], null, Error: "The repository's branches can't be read");

        if (await reading.OutsideAsync(folder, head, ct).ConfigureAwait(false) is not { } notOnMain) return new([], null, Error: "The repository's branches can't be read");
        List<End> ends = [new(null, head, notOnMain)];
        var unread = new HashSet<string>(StringComparer.Ordinal);
        var mainName = reference.StartsWith(Heads, StringComparison.Ordinal) ? reference[Heads.Length..] : reference[(Remotes + "origin/").Length..];
        foreach (var name in bases.All.Union(bases.Requested.Values.OfType<string>().Where(n => n != mainName)))
        {
            // Whoever names them left out those that are not there (BranchLedger): what ends on this one can't be told, and the rest can.
            if (await names.MainAsync(folder, ct, name).ConfigureAwait(false) is not { Sha: { } tip }
                || await reading.OutsideAsync(folder, tip, ct).ConfigureAwait(false) is not { } outside) unread.Add(name);
            else ends.Add(new(name, tip, outside));
        }
        Ending EndingOf(string branch)
        {
            var own = OwnEndingOf(branch);
            if (IsEnd(branch) || !bases.Requested.TryGetValue(branch, out var into)) return own;
            if (into == mainName) into = null;
            return own with { Ends = [.. ends.Where(e => e.Name == into).Union(own.Ends)], Name = into, Asked = true };
        }
        Ending OwnEndingOf(string branch) => bases.For(branch) switch
        {
            null => new([.. ends.Where(e => e.Name is null || bases.All.Contains(e.Name))], !bases.All.Any(unread.Contains), null),
            { Count: 0 } => new([ends[0]], true, null),
            var its => new([.. ends.Where(e => e.Name is { } name && its.Contains(name))], !its.Any(unread.Contains), its.First()),
        };

        // One that holds an item's work is that first, though another item starts from it.
        bool IsEnd(string name) => name == mainName || bases.All.Contains(name) && bases.For(name)?.Contains(name) != false;
        var found = new List<(string Name, GitRef At, bool Local, string? Remote, GitWorktree? Tree)>();
        var pushed = new Dictionary<string, (string Remote, GitRef At)>(StringComparer.Ordinal);
        foreach (var r in refs.Values.Where(r => r.Name.StartsWith(Remotes, StringComparison.Ordinal)))
        {
            var slash = r.Name.IndexOf('/', Remotes.Length);
            if (slash < 0 || r.Name[(slash + 1)..] is var name && (IsEnd(name) || name == "HEAD")) continue;
            if (await PushedFromHereAsync(folder, r, ct).ConfigureAwait(false)) pushed.TryAdd(r.Name[(slash + 1)..], (r.Name[Remotes.Length..slash], r));
        }
        foreach (var r in refs.Values.Where(r => r.Name.StartsWith(Heads, StringComparison.Ordinal)))
        {
            var name = r.Name[Heads.Length..];
            var tree = trees.FirstOrDefault(t => t.Branch == name);
            // Main itself holds work too, once something was committed or left on it here.
            found.Add((name, r, true, pushed.Remove(name, out var there) ? there.Remote : null, tree));
            // What was pushed and is not in the branch here any more is work of its own.
            if (there.At is { } remote && remote.Tip != r.Tip && !await RepositoryGit.HoldsAsync(folder, r.Tip, remote.Tip, ct).ConfigureAwait(false))
                found.Add((there.Remote + "/" + name, remote, false, there.Remote, null));
        }
        found.AddRange(pushed.Select(p => (p.Key, p.Value.At, false, (string?)p.Value.Remote, (GitWorktree?)null)));
        foreach (var t in trees.Where(t => t.Branch is null))
            if (await AtAsync(folder, t.Tip, ct).ConfigureAwait(false) is { } at) found.Add((t.Tip[..Math.Min(12, t.Tip.Length)], at, false, null, t));

        if (only is not null) found.RemoveAll(f => !only(f.Name));

        static string NameThere(string name, bool local, string? remote) => !local && remote is not null && name.StartsWith(remote + "/", StringComparison.Ordinal) ? name[(remote.Length + 1)..] : name;
        var endings = found.Select(f => NameThere(f.Name, f.Local, f.Remote)).Distinct(StringComparer.Ordinal).ToDictionary(n => n, EndingOf, StringComparer.Ordinal);
        Ending Of((string Name, GitRef At, bool Local, string? Remote, GitWorktree? Tree) f) => endings[NameThere(f.Name, f.Local, f.Remote)];
        bool Contained((string Name, GitRef At, bool Local, string? Remote, GitWorktree? Tree) f) => f.At.Name.Length > 0 && Of(f).Ends.Any(e => !e.Outside.Contains(f.At.Name));
        var plain = found.Where(f => f.Tree is null && Contained(f)).Select(f => new BranchFacts(f.Name, f.At.Tip, f.Local, f.Remote, null, 0, 0, f.At.At, f.At.By));
        var open = found.Where(f => f.Tree is not null || !Contained(f)).ToList();
        using var room = new SemaphoreSlim(AtOnce);
        var read = await Task.WhenAll(open.Take(MaxBranches).Select(async f =>
        {
            await room.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var (commits, target) = Contained(f) ? (0, Of(f).Name) : await NotOnAnyAsync(folder, f.At.Tip, f.Tree is { Branch: null } ? null : b => b == NameThere(f.Name, f.Local, f.Remote), Of(f), names, ct).ConfigureAwait(false);
                var facts = new BranchFacts(f.Name, f.At.Tip, f.Local, f.Remote, f.Tree?.Path, commits, 0, f.At.At, f.At.By) { Detached = f.Tree is { Branch: null }, Target = target };
                if (f.Tree is { } t) facts = filesOf?.Invoke(facts) == false ? facts with { Uncommitted = null } : await WithFilesAsync(facts, t, mayKeep, ct).ConfigureAwait(false);
                // Commits on no branch stay listed whatever they hold: nothing else names them.
                if (commits > 0 && facts.Uncommitted == 0 && f.Tree is not { Branch: null } && await KeepsPicturesAsync(folder, f.At.Tip, head, ct).ConfigureAwait(false)) return null;
                return facts;
            }
            finally { room.Release(); }
        })).ConfigureAwait(false);
        // Main where nothing was left on it is no branch to list.
        return new([.. read.OfType<BranchFacts>().Concat(plain).Where(b => !IsEnd(b.Name) || b is not { Commits: 0, Uncommitted: 0 })], head, open.Count > MaxBranches);
    }

    /// <summary>The commits whose work is on none of the branches it may end on, counted from the nearest, and which that is; null when that cannot be told.</summary>
    /// <param name="of">The branch it is; null: none.</param>
    private async Task<(int? Commits, string? Target)> NotOnAnyAsync(string folder, string tip, Func<string, bool>? of, Ending ending, GitRefs refs, CancellationToken ct)
    {
        var merged = await main.MergedHeadsAsync(folder, tip, of, ct).ConfigureAwait(false);
        if (merged.Contains(tip)) return (0, ending.Name);
        int? asked = null;
        (int? Commits, string? Target) least = (ending.All ? int.MaxValue : null, ending.Name);
        foreach (var end in ending.Ends)
        {
            var count = await NotOnAsync(folder, tip, end, merged, of, refs, ct).ConfigureAwait(false);
            if (count == 0) return (0, ending.Asked ? ending.Name : end.Name);
            if (end.Name == ending.Name) asked = count;
            if (count is null || least.Commits is null) least = (null, ending.Name);
            else if (count < least.Commits) least = (count, end.Name);
        }
        return ending.Asked ? (asked, ending.Name) : least;
    }

    /// <summary>The commits up to <paramref name="tip"/> whose work is not on <paramref name="end"/>, and not among the <paramref name="merged"/>; null when that cannot be told.</summary>
    private async Task<int?> NotOnAsync(string folder, string tip, End end, IReadOnlyList<string> merged, Func<string, bool>? of, GitRefs refs, CancellationToken ct)
    {
        var (name, head, _) = end;
        var held = string.Join(' ', merged.Prepend(head));
        if (_counted.TryGetValue((tip, held), out var known)) return known;
        var own = await RepositoryGit.ReadAsync(folder, ["log", "--no-merges", "--format=%an%x00%at%x00%ct%x00%s", tip, "--not", head, .. merged, "--"], ct).ConfigureAwait(false);
        var all = await RepositoryGit.ReadAsync(folder, ["rev-list", "--count", tip, "--not", head, .. merged, "--"], ct).ConfigureAwait(false);
        if (!Whole(own) || !Whole(all) || !int.TryParse(all.Stdout.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count)) return null;
        if (count > 0 && await main.HasLandedAsync(folder, tip, ct, name, of, refs).ConfigureAwait(false)) count = 0;
        // A merge of its own may hold a resolution no other commit has, so only a line without merges is compared by its commits.
        else if (count > 0 && Lines(own.Stdout) is var commits && commits.Count == count
            && await RepositoryGit.ForkAsync(folder, tip, head, ct).ConfigureAwait(false) is { } fork)
        {
            var there = await RepositoryGit.ReadAsync(folder, ["log", "--no-merges", "--format=%an%x00%at%x00%ct%x00%s", $"{fork}..{head}", "--"], ct).ConfigureAwait(false);
            if (!Whole(there)) return null;
            count = commits.Count - Landed(commits, Lines(there.Stdout));
        }
        if (_counted.Count > MaxKept) _counted.Clear();
        return _counted[(tip, held)] = count;
    }

    /// <summary>
    /// Whether the branch at <paramref name="tip"/> shares no commit with main and every file any of its commits touched is a picture or a
    /// video. False also when that cannot be told: then the branch stays listed.
    /// </summary>
    private async Task<bool> KeepsPicturesAsync(string folder, string tip, string head, CancellationToken ct)
    {
        if (_pictures.TryGetValue((tip, head), out var known)) return known;
        if (await RepositoryGit.UnrelatedAsync(folder, tip, head, ct).ConfigureAwait(false) is not { } unrelated) return false;
        var pictures = false;
        if (unrelated)
        {
            // The first commit and merges too, which git may not show by itself.
            if (await RepositoryGit.PathsAsync(folder, ["log", "--root", "-m", "--no-renames", "--format=", "--name-only", "-z", tip, "--"], ct).ConfigureAwait(false) is not { } files) return false;
            pictures = files.Count > 0 && files.All(f => MimeTypeResolver.GetMimeType(f) is var type
                && (type.StartsWith("image/", StringComparison.Ordinal) || type.StartsWith("video/", StringComparison.Ordinal)));
        }
        if (_pictures.Count > MaxKept) _pictures.Clear();
        return _pictures[(tip, head)] = pictures;
    }

    /// <summary>
    /// How many commits were taken over to main as another commit (a rebase, a cherry-pick): the same author, moment and title, and made
    /// there no earlier than here. One that was changed here after it was taken over is newer, and counts as work.
    /// </summary>
    internal static int Landed(IReadOnlyList<string> own, IReadOnlyList<string> onMain)
    {
        var there = new Dictionary<(string, string, string), long>();
        foreach (var c in onMain.Select(Parts).OfType<(string By, string At, long Made, string Title)>())
            there[(c.By, c.At, c.Title)] = Math.Max(c.Made, there.GetValueOrDefault((c.By, c.At, c.Title), long.MinValue));
        return own.Select(Parts).Count(c => c is { } o && there.TryGetValue((o.By, o.At, o.Title), out var made) && made >= o.Made);

        static (string By, string At, long Made, string Title)? Parts(string line) =>
            line.Split('\0', 4) is [var by, var at, var made, var title] && long.TryParse(made, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? (by, at, n, title) : null;
    }

    /// <summary>The branch with the files that are not committed in its worktree: as they are now, or as last read where that will do.</summary>
    private async Task<BranchFacts> WithFilesAsync(BranchFacts facts, GitWorktree tree, Func<BranchFacts, bool>? mayKeep, CancellationToken ct)
    {
        // Before git is asked: what is staged from here on is another index.
        var index = mayKeep is null ? null : IndexOf(tree.Path);
        if (index is not null && _files.TryGetValue(tree.Path, out var known) && known.Tree == tree && known.Index == index && With(known.Count, known.Changed, known.At) is var kept && mayKeep!(kept)) return kept;
        var at = _time.GetUtcNow().UtcDateTime;
        var (count, changed) = await UncommittedAsync(tree.Path, ct).ConfigureAwait(false);
        if (_files.Count > MaxKept) _files.Clear();
        if (index is { } then && count is { } files) _files[tree.Path] = new(tree, then, files, changed, at);
        else if (mayKeep is not null) _files.TryRemove(tree.Path, out _);
        return With(count, changed, at);

        BranchFacts With(int? count, DateTime? changed, DateTime at) =>
            facts with { Uncommitted = count, ChangedAt = changed > facts.ChangedAt ? changed.Value : facts.ChangedAt, FilesAt = at };
    }

    /// <summary>When a worktree's index was last written, and its size; null: it has none, or that can't be read.</summary>
    private static (DateTime WrittenAt, long Length)? IndexOf(string folder)
    {
        try
        {
            return RepoIdentityResolver.Locate(folder) is { GitDir: { } own } && new FileInfo(Path.Combine(own, "index")) is { Exists: true } index ? (index.LastWriteTimeUtc, index.Length) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>The files not committed in a worktree now and when the last of them changed; no count when that cannot be told.</summary>
    internal static async Task<(int? Files, DateTime? Changed)> UncommittedAsync(string path, CancellationToken ct)
    {
        // A folder that was deleted by hand has no files left to lose; its branch still has the commits.
        if (!Directory.Exists(path)) return (0, null);
        var r = await RepositoryGit.ReadAsync(path, ["status", "--porcelain", "-z", "--no-renames", "--untracked-files=all"], ct).ConfigureAwait(false);
        if (!Whole(r)) return (null, null);
        var files = r.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(f => f.Length > 3).Select(f => f[3..]).ToList();
        DateTime? last = null;
        foreach (var f in files.Take(RepositoryGit.MaxPaths))
        {
            try
            {
                if (new FileInfo(Path.Combine(path, f)) is { Exists: true } info && !(info.LastWriteTimeUtc <= last)) last = info.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return (files.Count, last);
    }

    /// <summary>The names of the branches that are here or were fetched, without their remote; null: git did not say.</summary>
    public static async Task<IReadOnlySet<string>?> NamesAsync(string folder, CancellationToken ct) =>
        (await new GitRefs().Of(folder).RefsAsync(folder, ct).ConfigureAwait(false))?.Keys
            .Select(n => n.StartsWith(Heads, StringComparison.Ordinal) ? n[Heads.Length..] : n[(n.IndexOf('/', Remotes.Length) + 1)..]).ToHashSet(StringComparer.Ordinal);

    private static async Task<GitRef?> AtAsync(string folder, string commit, CancellationToken ct)
    {
        var r = await RepositoryGit.AboutCommitsAsync(folder, [commit], ["log", "-1", "--format=%ct%x00%an", commit, "--"], ct).ConfigureAwait(false);
        return Whole(r) && r.Stdout.Trim().Split('\0') is [var at, var by] ? new GitRef("", commit, Time(at), by) : null;
    }

    /// <summary>Whether git noted a push from this repository to the branch.</summary>
    private async Task<bool> PushedFromHereAsync(string folder, GitRef at, CancellationToken ct)
    {
        var asked = (RepositoryGit.PlaceOf(folder) ?? folder, at.Name, at.Tip);
        if (_pushed.TryGetValue(asked, out var known)) return known;
        var r = await RepositoryGit.ReadAsync(folder, ["log", "--walk-reflogs", "--format=%gs", at.Name, "--"], ct).ConfigureAwait(false);
        var pushed = r.ExitCode == 0 && Lines(r.Stdout).Contains("update by push");
        if (_pushed.Count > MaxKept) _pushed.Clear();
        return Whole(r) ? _pushed[asked] = pushed : pushed;
    }

    private static bool Whole(BeagleTerm.Utilities.ProcessRunner.BoundedResult r) => r is { ExitCode: 0, TimedOut: false, Truncated: false };
    private static List<string> Lines(string s) => [.. s.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r'))];
    private static DateTime Time(string unix) =>
        long.TryParse(unix, NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime : DateTime.MinValue;
}
