using BeagleTerm.Lifetimes;
using BeagleTerm.SessionServer.Branches;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Lifetimes;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>A git worktree a backlog item runs in: made from <see cref="Checkout"/>, the repository's main folder, at <see cref="BaseSha"/>, on <see cref="Branch"/>.</summary>
internal sealed record BacklogWorktree(string Path, string Branch, string BaseSha, string Checkout)
{
    /// <summary>The branch its work starts from and ends on, as its item said when it was made; null: the repository's default.</summary>
    public string? BaseBranch { get; init; }
}

/// <summary>
/// One move of an item to another host (<c>plan:rehost</c>), and how the item was held before the first of them began.
/// <paramref name="PlanRevision"/>: the plan its "Start now" was for. <paramref name="Edited"/>: the task was changed since this
/// move read it, so the copy it made is of the old one. <paramref name="At"/>: when this move held it, for <see cref="Lasts"/>.
/// </summary>
internal sealed record BacklogMove(string By, DateTime? HeldAt, bool HeldByUser, DateTime? StartAskedAt, int PlanRevision = 0, bool Edited = false, DateTime? At = null)
{
    /// <summary>
    /// So long after it held the item a move may take it out here. Each host goes by its own clock: the copy is made after the hold, so
    /// once <see cref="BacklogArrival.Stays"/> is over on its host, no removal can still come through on this one.
    /// </summary>
    public static readonly TimeSpan Lasts = TimeSpan.FromSeconds(60);
}

/// <summary>The move that brought the item from another host, and when. Until <see cref="Stays"/> is over only that move takes it out again.</summary>
internal sealed record BacklogArrival(string By, DateTime At)
{
    public static readonly TimeSpan Stays = BacklogMove.Lasts + TimeSpan.FromSeconds(15);
}

/// <summary>A worktree of an earlier start, with the state it was left in (<see cref="BacklogItem.WorktreeState"/>).</summary>
internal sealed record BacklogKeptWorktree(BacklogWorktree Worktree, string State);

/// <summary>Why a worktree can't be made again. <paramref name="Said"/> is for any client; what git printed is for the log alone.</summary>
internal sealed class BacklogRemakeRefusedException(string said, string? printed = null) : Exception(printed is null ? said : $"{said}: {printed}")
{
    internal string Said { get; } = said;
}

/// <summary>Where the worktree would be could not be put on record, so it was not made.</summary>
internal sealed class BacklogWorktreeNotRecordedException() : Exception("the worktree could not be put on record");

/// <summary>
/// Where concurrent items of one project work (docs/design/backlog/DESIGN.md §5.1). The first running item of a
/// project runs in the project's own checkout; an item that starts while another item still holds that checkout gets a
/// fresh worktree, so two agents never edit one working tree.
/// </summary>
internal interface IBacklogWorktrees
{
    /// <summary>
    /// A new worktree of the repository <paramref name="checkout"/> is in, for the item. Null: not a git repository.
    /// <paramref name="record"/> is told which one before anything is made, so that a daemon killed meanwhile leaves none that
    /// nobody knows; when it answers false, nothing is made (<see cref="BacklogWorktreeNotRecordedException"/>).
    /// <paramref name="at"/> is the commit it is a copy of; null: the <c>HEAD</c> of <paramref name="checkout"/>.
    /// </summary>
    Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null);

    /// <summary>
    /// A worktree that was removed, made again in the same folder, from the newest main that is known here. Its branch has the old name, or
    /// that with a number when somebody has made one of that name since. <paramref name="record"/> as for <see cref="CreateAsync"/>.
    /// </summary>
    Task<BacklogWorktree> RemakeAsync(BacklogWorktree removed, string itemId, CancellationToken ct, Func<BacklogWorktree, bool> record) =>
        throw new NotSupportedException("these worktrees can't be made again");

    /// <summary>
    /// After the item ends: removes the worktree and its branch when nothing in it would be lost, else keeps it.
    /// Returns the worktree's state: <c>removed</c>, or <c>kept: …</c> naming why.
    /// </summary>
    Task<string> CleanupAsync(BacklogWorktree worktree, CancellationToken ct);
}

/// <summary>
/// The real one, over the host's <c>git</c>.
///
/// <list type="bullet">
/// <item><b>Where.</b> In one folder beside the repository's main one, also when the checkout is a linked worktree, which may be
/// removed any day: <c>&lt;parent&gt;/.worktrees/&lt;repo&gt;-bl-&lt;id&gt;</c>, on a new branch
/// <c>bl/&lt;id&gt;</c> from the checkout's <c>HEAD</c>; with <c>-2</c>, <c>-3</c>, … after both when a folder or a branch of an
/// earlier start still has the name. Not inside the repository, so its own tooling never sees it; not
/// loose beside it either, so the folder a person keeps their projects in lists projects only.</item>
/// <item><b>Cleanup</b> (the user's rule: keep work, never keep clutter): a worktree with uncommitted changes
/// (<c>status --porcelain</c>, untracked files included) or commits that neither its base nor main has is KEPT and says why. Otherwise it is removed with <c>git worktree remove</c> and its branch
/// deleted. All of it through the repository, which the worktree itself names. A check that fails keeps it: "could not tell" is never "nothing to lose".</item>
/// </list>
/// A chat's thread (<c>ProcessRpcHandler.ChatThreads</c>) uses the same rules under the prefix <c>thread</c>.
/// Repository config that could run something on these calls (hooks, fsmonitor) is switched off on the command line.
/// </summary>
internal sealed class GitBacklogWorktrees(string prefix = GitBacklogWorktrees.ItemPrefix) : IBacklogWorktrees
{
    /// <summary>Says which commits are merged.</summary>
    public BacklogMain Main { get; init; } = new();

    /// <summary>Where it is put down whose each is, and read what still needs one; null: nowhere, as in a test without a server.</summary>
    public LifetimeKeeper? Lifetimes { get; init; }

    /// <summary>Whose the worktrees made here are; null: the item's each is made for.</summary>
    public LifetimeOwner? Owner { get; init; }

    /// <summary>What removes merged work (<see cref="BranchLedger.TidyAsync"/>): a worktree that holds some is left to it. Null: nothing does.</summary>
    public MergedCleanup? Merged { get; init; }

    /// <summary>A copy to plan in ends with the planning, the others when their work is on main.</summary>
    private LifetimeEnd End => prefix == PlanPrefix ? LifetimeEnd.WithOwner : LifetimeEnd.Merged;

    /// <summary>What the copies of a chat's threads are named with.</summary>
    internal const string ThreadPrefix = "thread";
    /// <summary>What those of backlog items are named with.</summary>
    internal const string ItemPrefix = "bl";

    /// <summary>What the copies that plans are written in are named with.</summary>
    internal const string PlanPrefix = "plan";

    /// <summary>Names tried for one item: far more starts than anyone leaves work behind in.</summary>
    private const int MaxNames = 100;

    /// <summary>The folder all of them are in, beside the checkout.</summary>
    internal const string FolderName = ".worktrees";

    /// <summary>The folder for the worktrees of <paramref name="root"/>. A root that is in such a folder itself shares it.</summary>
    internal static string FolderFor(string root)
    {
        var parent = System.IO.Path.GetDirectoryName(root) ?? root;
        return System.IO.Path.GetFileName(parent) == FolderName ? parent : System.IO.Path.Combine(parent, FolderName);
    }

    /// <summary>How the paths of all worktrees made of <paramref name="root"/> here begin, also of those removed since.</summary>
    internal static string[] NamesFor(string root)
    {
        var stem = System.IO.Path.Combine(FolderFor(root), System.IO.Path.GetFileName(root));
        return [$"{stem}-{ThreadPrefix}-", $"{stem}-{ItemPrefix}-"];
    }

    /// <summary>The worktree made of <paramref name="root"/> that <paramref name="path"/> is in, going by its name; null when it is in none.</summary>
    internal static string? WorktreeHolding(string root, string path)
    {
        if (!NamesFor(root).Any(name => path.StartsWith(name, ClaudeSessionDirectory.PathComparison))) return null;
        var end = path.IndexOfAny([System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar], FolderFor(root).Length + 1);
        return end < 0 ? path : path[..end];
    }

    internal static bool IsThreadBranch(string? branch) => branch?.StartsWith(ThreadPrefix + "/", StringComparison.Ordinal) == true;

    public async Task<BacklogWorktree?> CreateAsync(string checkout, string itemId, CancellationToken ct, Func<BacklogWorktree, bool>? record = null, string? at = null)
    {
        var top = await RepositoryGit.RunAsync(checkout, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false);
        if (top.ExitCode != 0)
        {
            // Only for a folder outside git is there no copy to make. One that git refuses (broken, someone else's) is a failure: another
            // agent is at work in it, and starting beside that one could overwrite its edits.
            if (RepoIdentityResolver.Locate(checkout) is null) return null;
            throw new InvalidOperationException("git cannot read the repository: " + FirstLine(top.Stderr));
        }
        var tree = top.Stdout.Trim();
        var head = await RepositoryGit.RunAsync(tree, ["rev-parse", "--verify", (at ?? "HEAD") + "^{commit}"], ct).ConfigureAwait(false);
        if (head.ExitCode != 0) throw new InvalidOperationException(at is null ? "the repository has no commit to branch from" : "the commit its plan was checked against is not in the repository");
        var baseSha = head.Stdout.Trim();
        var root = await MainFolderAsync(tree, ct).ConfigureAwait(false);
        var shortId = BacklogBranchName.ShortId(itemId);
        var trimmed = root.TrimEnd('/', '\\');
        var stem = System.IO.Path.Combine(FolderFor(trimmed), System.IO.Path.GetFileName(trimmed) + "-" + prefix + "-" + shortId);
        BacklogWorktree? planned = null;
        for (var n = 1; planned is null; n++)
        {
            if (n > MaxNames) throw new InvalidOperationException($"{MaxNames} worktrees of this item exist already");
            var (path, branch) = n == 1 ? (stem, prefix + "/" + shortId) : ($"{stem}-{n}", $"{prefix}/{shortId}-{n}");
            if (Directory.Exists(path) || File.Exists(path)) continue;
            var taken = await RepositoryGit.RunAsync(root, ["show-ref", "--verify", "--quiet", "refs/heads/" + branch], ct).ConfigureAwait(false);
            if (taken.ExitCode != 0) planned = new BacklogWorktree(path, branch, baseSha, root);
        }
        if (record is not null && !record(planned)) throw new BacklogWorktreeNotRecordedException();
        var add = await MakeAsync(new(root, planned.Branch, Owner ?? LifetimeOwner.Item(itemId), End) { Path = planned.Path, From = baseSha }, ct).ConfigureAwait(false);
        if (add.ExitCode != 0) throw new InvalidOperationException("git worktree add failed: " + FirstLine(add.Stderr));
        return planned;
    }

    public async Task<BacklogWorktree> RemakeAsync(BacklogWorktree removed, string itemId, CancellationToken ct, Func<BacklogWorktree, bool> record)
    {
        var root = removed.Checkout;
        if (!Directory.Exists(root)) throw new BacklogRemakeRefusedException("its repository is gone");
        // Its removal may have been cut off, with everything there still.
        if (await RepositoryGit.CommonAsync(root, ct).ConfigureAwait(false) is { } its && await new WorktreeRemoval(its) { Path = removed.Path }.SettleAsync().ConfigureAwait(false) is not null)
            throw new BacklogRemakeRefusedException("an earlier removal of it could not be ended");
        if (Directory.Exists(removed.Path))
            return record(removed) ? removed : throw new BacklogWorktreeNotRecordedException();
        if ((await new GitRefs().MainAsync(root, ct, removed.BaseBranch).ConfigureAwait(false)).Sha is not { } baseSha)
            throw new BacklogRemakeRefusedException(removed.BaseBranch is { } named ? $"the repository has no branch {named}" : "the repository has no commit to branch from");
        string? branch = null;
        for (var n = 1; branch is null; n++)
        {
            if (n > MaxNames) throw new BacklogRemakeRefusedException($"{MaxNames} branches of this item exist already");
            var name = n == 1 ? removed.Branch : $"{removed.Branch}-{n}";
            var (tip, told) = await RepositoryGit.CommitAsync(root, "refs/heads/" + name, ct).ConfigureAwait(false);
            if (!told) throw new BacklogRemakeRefusedException("git can't tell which branches there are");
            if (tip is null) branch = name;
        }
        var planned = removed with { Branch = branch, BaseSha = baseSha };
        if (!record(planned)) throw new BacklogWorktreeNotRecordedException();
        // Listed still, when somebody deleted the folder without git.
        var add = await MakeAsync(new(root, branch, Owner ?? LifetimeOwner.Item(itemId), End) { Path = planned.Path, From = baseSha, MayBeListed = true }, ct).ConfigureAwait(false);
        if (add.ExitCode != 0) throw new BacklogRemakeRefusedException("git refused to add it", FirstLine(add.Stderr));
        return planned;
    }

    private async Task<ProcessRunner.BoundedResult> MakeAsync(WorktreeCreation creation, CancellationToken ct)
    {
        try { return await creation.MakeAsync(Lifetimes?.Store, ct).ConfigureAwait(false); }
        catch (LifetimeNotRecordedException) { throw new BacklogWorktreeNotRecordedException(); }
    }

    /// <summary>
    /// The main folder of the repository <paramref name="tree"/> is a working tree of. <paramref name="tree"/> itself where there is none
    /// (a bare repository), and for a submodule, whose git folder is in that of the repository around it.
    /// </summary>
    private static async Task<string> MainFolderAsync(string tree, CancellationToken ct)
    {
        var common = await RepositoryGit.CommonAsync(tree, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("git cannot tell which repository the folder is of");
        if (System.IO.Path.GetFileName(common) != ".git" || System.IO.Path.GetDirectoryName(common) is not { } holder) return tree;
        var main = await RepositoryGit.RunAsync(holder, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false);
        return main.ExitCode == 0 ? main.Stdout.Trim() : tree;
    }

    /// <summary>Git gave no answer, which says nothing of the worktree: it is asked again (<see cref="BacklogService"/>).</summary>
    internal const string BranchUnread = "kept: its branch could not be read";

    /// <summary>What a state begins with while something on record needs the worktree (<see cref="LifetimeKeeper"/>), or nobody can tell.</summary>
    private const string NeededNow = "kept: for now, because ";

    /// <summary>It stays for a reason that passes, and is asked again.</summary>
    internal static bool IsKeptForNow(string? state) => state == BranchUnread || state?.StartsWith(NeededNow, StringComparison.Ordinal) == true;

    public async Task<string> CleanupAsync(BacklogWorktree wt, CancellationToken ct)
    {
        var its = Directory.Exists(wt.Path) ? null : await RepositoryGit.CommonAsync(wt.Checkout, ct).ConfigureAwait(false);
        // Cut off while it was being removed: put back, it is looked at like any other.
        if (its is not null && await new WorktreeRemoval(its) { Path = wt.Path }.SettleAsync().ConfigureAwait(false) is not null) return "kept: an earlier removal of it could not be ended";
        if (!Directory.Exists(wt.Path))
        {
            // Its branch may have been made without it (a daemon killed in between); git deletes it only where it was begun.
            if (its is not null)
                await new WorktreeRemoval(its) { Branch = wt.Branch, Tip = wt.BaseSha }.RemoveAsync(Lifetimes?.Store, ct).ConfigureAwait(false);
            Lifetimes?.Store.Forget(Thing.Worktree(wt.Path));
            return "removed";
        }
        if (Lifetimes?.WhyKept(Thing.Worktree(wt.Path)) is { } needed) return NeededNow + needed;
        // Not through the checkout on record: that can be a linked worktree somebody has removed since.
        if (await RepositoryGit.CommonAsync(wt.Path, ct).ConfigureAwait(false) is not { } repository) return "kept: its repository could not be read";
        // Its agent can have gone on to another branch in it: the branch it was made for is looked at too, and goes only as it was then.
        var (tip, told) = await RepositoryGit.CommitAsync(wt.Path, "refs/heads/" + wt.Branch, ct).ConfigureAwait(false);
        if (!told) return BranchUnread;
        if (await WhatItHoldsAsync(wt, tip, ct).ConfigureAwait(false) is { } holds) return "kept: " + holds;
        if (Merged is not null)
        {
            if (await HoldsMergedAsync(wt, tip, ct).ConfigureAwait(false)) return Merged.Mode == HostDuties.HostDutyMode.Auto ? WithNextRun : "kept: its work is merged, and the clean-up after a merge is not on";
            if (await Merged.WhyFolderStaysAsync(wt.Path, ct).ConfigureAwait(false) is var (_, why)) return "kept: " + why;
        }
        var left = await new WorktreeRemoval(repository) { Path = wt.Path, Branch = wt.Branch, Tip = tip, WhyKept = Merged is null ? null : async at => (await Merged.WhyFolderStaysAsync(at, CancellationToken.None).ConfigureAwait(false))?.Why }.RemoveAsync(Lifetimes?.Store, ct).ConfigureAwait(false);
        // A branch that moved on since stays: it is work of its own.
        if (left is { Step: RemovalStep.Worktree }) return "kept: git worktree remove failed (" + FirstLine(left.Printed) + ")";
        return "removed";
    }

    /// <summary>Its work is merged: it goes within minutes, on record, with its branch and the copy on the remote.</summary>
    internal const string WithNextRun = "kept: its work is merged, and it goes with the next clean-up";

    /// <summary>Whether there is work on a branch in it: one nothing was done in goes at once, and without a record.</summary>
    private static async Task<bool> HoldsMergedAsync(BacklogWorktree wt, string? tip, CancellationToken ct)
    {
        if (tip is not null && tip != wt.BaseSha) return true;
        var on = await RepositoryGit.ReadAsync(wt.Path, ["symbolic-ref", "--quiet", "HEAD"], ct).ConfigureAwait(false);
        return on.ExitCode == 0 && (await RepositoryGit.CommitAsync(wt.Path, "HEAD", ct).ConfigureAwait(false)).Sha != wt.BaseSha;
    }

    /// <summary>What would be lost with the worktree and its branch, or null: nothing. A check that failed is a reason too.</summary>
    private async Task<string?> WhatItHoldsAsync(BacklogWorktree wt, string? tip, CancellationToken ct)
    {
        var status = await RepositoryGit.RunAsync(wt.Path, ["status", "--porcelain", "--untracked-files=all"], ct).ConfigureAwait(false);
        if (status.ExitCode != 0 || status.TimedOut) return "its state could not be read";
        if (status.Stdout.Trim().Length > 0) return "uncommitted changes";
        // Pushed is not merged: until its work is on main it stays, and goes with its branch then (BranchLedger).
        var (left, target) = await Main.NotHeldAsync(wt.Path, wt.Branch, tip is null ? ["HEAD"] : ["HEAD", tip], wt.BaseSha, ct, wt.BaseBranch).ConfigureAwait(false);
        if (left is not { } count) return "its commits could not be read";
        return count > 0 ? $"{count} commit{(count == 1 ? "" : "s")} not on {target ?? "main"}" : null;
    }

    private static string FirstLine(string s)
    {
        var line = s.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return line.Length <= 160 ? line : line[..160];
    }
}
