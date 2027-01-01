using BeagleTerm.Lifetimes;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>What a removal goes through, in this order. It ends at the first that stays. <c>Files</c>: git has forgotten the worktree, and some of its files are still to be deleted.</summary>
internal enum RemovalStep { Worktree, Branch, Pushed, Files }

/// <summary>What stayed, and what git printed about it.</summary>
internal sealed record RemovalLeft(RemovalStep Step, string Printed = "");

/// <summary>A branch's copy on a remote it was pushed to. <paramref name="Folder"/>: a working tree of the repository, since a remote's address can be relative to it.</summary>
internal sealed record PushedCopy(string Folder, string Remote, string Name)
{
    /// <summary>The commit it was last seen at; null: there is none.</summary>
    public async Task<string?> SeenAsync(CancellationToken ct) =>
        (await RepositoryGit.CommitAsync(Folder, $"refs/remotes/{Remote}/{Name}", ct).ConfigureAwait(false)).Sha;
}

/// <summary>
/// A worktree, its branch and the branch's copy on the remote, about to go; the counterpart of <see cref="WorktreeCreation"/>. Whoever asks
/// has judged that nothing in them is wanted. Each goes only as it was judged: git refuses a worktree that was changed since, and a branch
/// that moved on.
/// <para>
/// The folder is set aside under another name first. There it is looked at once more, and only then deleted, so a removal that is cut off
/// leaves either all of the folder, which is put back, or one that is known to hold nothing wanted, which is deleted (<see cref="SettleAsync"/>).
/// </para>
/// </summary>
/// <param name="Repository">The git folder all worktrees of the repository share.</param>
internal sealed record WorktreeRemoval(string Repository)
{
    /// <summary>The folder of the worktree; null: there is none. Of one that is gone git forgets that it was there.</summary>
    public string? Path { get; init; }

    /// <summary>The branch here; null: only what else is named goes.</summary>
    public string? Branch { get; init; }

    /// <summary>The commit the branch was judged at.</summary>
    public string? Tip { get; init; }

    public PushedCopy? Pushed { get; init; }

    /// <summary>Removes them, and the worktree's record. Null: nothing stayed.</summary>
    /// <param name="ct">Ends only what waits for the remote.</param>
    public async Task<RemovalLeft?> RemoveAsync(LifetimeStore? records, CancellationToken ct)
    {
        if (Path is not null)
        {
            if (await SettleAsync().ConfigureAwait(false) is { } unsettled) return unsettled;
            if (!Directory.Exists(Path)) await GitAsync(["worktree", "prune"]).ConfigureAwait(false);
            else if (await TakeAwayAsync(Path).ConfigureAwait(false) is { } kept) return new(RemovalStep.Worktree, kept);
            records?.Forget(Thing.Worktree(Path));
        }
        if (Branch is not null && Tip is not null && await GitAsync(["update-ref", "-d", "refs/heads/" + Branch, Tip]).ConfigureAwait(false) is { ExitCode: not 0 } moved)
            return new(RemovalStep.Branch, moved.Stderr);
        if (Pushed is not null && !await RemoveAsync(Pushed, ct).ConfigureAwait(false)) return new(RemovalStep.Pushed);
        // Last, since it can take long and nothing waits for it.
        return Path is null || TempFolder.Delete(Path + Aside) ? null : new(RemovalStep.Files);
    }

    /// <summary>What a folder's name ends with while it is being removed.</summary>
    internal const string Aside = ".beagleterm-going";

    /// <summary>
    /// Ends what an earlier removal of the folder was cut off in: one that was not decided yet is put back where it was, and of one that
    /// was the rest is deleted. Null: nothing of it is left to do.
    /// </summary>
    public async Task<RemovalLeft?> SettleAsync()
    {
        if (Path is null || !Directory.Exists(Path + Aside)) return null;
        if (!IsWhole(Path + Aside)) return TempFolder.Delete(Path + Aside) ? null : new(RemovalStep.Files);
        if (!Directory.Exists(Path) && PutBack(Path))
        {
            ServerLog.Log($"branches: {Path} was put back: its removal had been cut off");
            await GitAsync(["worktree", "repair", Path]).ConfigureAwait(false);
            return null;
        }
        return new(RemovalStep.Worktree, "what an earlier removal set aside can't be put back");
    }

    /// <summary>The file that makes it a worktree is there, which goes first once the removal is decided.</summary>
    private static bool IsWhole(string folder) => File.Exists(System.IO.Path.Combine(folder, ".git"));

    private static bool PutBack(string path)
    {
        try { Directory.Move(path + Aside, path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Takes the worktree out of its place and has git forget it; what it held waits to be deleted beside it. Else why it stayed.</summary>
    private async Task<string?> TakeAwayAsync(string path)
    {
        var aside = path + Aside;
        // All that git itself refuses a removal for. What the repository ignores goes with the folder.
        var own = await RepositoryGit.RunAsync(path, ["rev-parse", "--absolute-git-dir"], CancellationToken.None).ConfigureAwait(false);
        if (own.ExitCode != 0 || !IsWhole(path)) return "git can't read it";
        var entry = own.Stdout.Trim();
        if (File.Exists(System.IO.Path.Combine(entry, "locked"))) return "it is locked";
        if (Directory.Exists(System.IO.Path.Combine(entry, "modules"))) return "it holds submodules";
        // On Windows this fails while a program has anything in it open, and then nothing has happened.
        try { Directory.Move(path, aside); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "a program uses its folder"; }
        // Looked at where nobody who knows its name writes any more.
        var status = await RepositoryGit.RunAsync(aside, ["status", "--porcelain", "--untracked-files=all"], CancellationToken.None).ConfigureAwait(false);
        if (status is not { ExitCode: 0, TimedOut: false } || status.Stdout.Trim().Length > 0)
            return PutBack(path) ? "it contains modified or untracked files" : "it was changed, and is now at " + aside;
        try { File.Delete(System.IO.Path.Combine(aside, ".git")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return PutBack(path) ? "a program uses its folder" : "it is now at " + aside; }
        // From here on it goes. Git forgets one that is missing just as well when asked for all of them.
        if ((await GitAsync(["worktree", "remove", "--", path]).ConfigureAwait(false)).ExitCode != 0) await GitAsync(["worktree", "prune"]).ConfigureAwait(false);
        return null;
    }

    /// <summary>False: the copy could not be removed.</summary>
    private async Task<bool> RemoveAsync(PushedCopy copy, CancellationToken ct)
    {
        // It was the worktree that has just gone: asked there, git would seem to know of no copy.
        if (!Directory.Exists(copy.Folder)) copy = copy with { Folder = Repository };
        if (await copy.SeenAsync(ct).ConfigureAwait(false) is not { } seen) return true;
        // Something else was pushed there since: that is work of its own, and stays listed.
        if (seen != Tip && (Tip is null || !await RepositoryGit.HoldsAsync(copy.Folder, Tip, seen, ct).ConfigureAwait(false))) return true;
        var there = "refs/heads/" + copy.Name;
        var pushed = await RepositoryGit.RunUnattendedAsync(copy.Folder, ["push", "--quiet", "--no-verify", $"--force-with-lease={there}:{seen}", copy.Remote, ":" + there], ct).ConfigureAwait(false);
        if (pushed.ExitCode == 0) return true;
        // GitHub removes a merged branch by itself, and only main is fetched here: then what we remember of it is all there is.
        var asked = await RepositoryGit.RunUnattendedAsync(copy.Folder, ["ls-remote", "--exit-code", copy.Remote, there], ct).ConfigureAwait(false);
        return asked is { ExitCode: 2, TimedOut: false }
            && (await RepositoryGit.RunAsync(copy.Folder, ["update-ref", "-d", $"refs/remotes/{copy.Remote}/{copy.Name}", seen], ct).ConfigureAwait(false)).ExitCode == 0;
    }

    // Named, not found: where only named bare repositories are allowed (safe.bareRepository), git does not take the folder for one.
    private Task<BeagleTerm.Utilities.ProcessRunner.BoundedResult> GitAsync(IReadOnlyList<string> args) =>
        RepositoryGit.RunAsync(Repository, ["--git-dir=" + Repository, .. args], CancellationToken.None);
}
