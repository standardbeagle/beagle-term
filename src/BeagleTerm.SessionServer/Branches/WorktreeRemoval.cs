using BeagleTerm.Lifetimes;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>What a removal goes through, in this order. It ends at the first that stays, but the files go in any case once git has forgotten the worktree. <c>Pushed</c>: the remote did not answer. <c>Files</c>: git has forgotten the worktree, and some of its files are still to be deleted.</summary>
/// <para><c>Copy</c>: all that could go is gone, and the remote keeps its copy: somebody pushed to it, or it is protected.</para>
internal enum RemovalStep { Worktree, Branch, Pushed, Files, Copy }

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

    /// <summary>Why the folder has to stay after all, asked once it is set aside; null from it: nothing keeps it.</summary>
    public Func<string, Task<string?>>? WhyKept { get; init; }

    /// <summary>Removes them, and their records. Null: nothing stayed.</summary>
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
        if (Branch is not null && Tip is not null)
        {
            // update-ref would take it from under a folder somebody has switched to it since.
            if (await IsCheckedOutAsync(Path).ConfigureAwait(false)) return new(RemovalStep.Branch, "it is checked out");
            if (await GitAsync(["update-ref", "-d", "refs/heads/" + Branch, Tip]).ConfigureAwait(false) is { ExitCode: not 0 } moved) return new(RemovalStep.Branch, moved.Stderr);
            // The next branch of that name is another one.
            records?.Forget(Thing.Branch(Repository, Branch));
        }
        bool? copyGone = Pushed is null ? true : await RemoveAsync(Pushed, ct).ConfigureAwait(false);
        // Last, since it can take long and nothing waits for it; nor does it wait for the remote.
        var deleted = Path is null || TempFolder.Delete(Path + Aside);
        return copyGone is null ? new(RemovalStep.Pushed) : !deleted ? new(RemovalStep.Files) : copyGone is false ? new(RemovalStep.Copy) : null;
    }

    /// <summary>Whether the branch is checked out in a folder other than this one; also when git does not say.</summary>
    public async Task<bool> IsCheckedOutAsync(string? but)
    {
        var listed = await GitAsync(["worktree", "list", "--porcelain"]).ConfigureAwait(false);
        if (listed is not { ExitCode: 0, TimedOut: false, Truncated: false }) return true;
        string? folder = null;
        foreach (var line in listed.Stdout.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal)) folder = line["worktree ".Length..];
            else if (line == "branch refs/heads/" + Branch && !IsSame(folder, but)) return true;
        }
        return false;
    }

    internal static bool IsSame(string? folder, string? other) => folder is not null && other is not null
        && string.Equals(System.IO.Path.GetFullPath(folder), System.IO.Path.GetFullPath(other), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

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
        if (WhyKept is not null && await WhyKept(aside).ConfigureAwait(false) is { } kept) return PutBack(path) ? kept : "it was changed, and is now at " + aside;
        try { File.Delete(System.IO.Path.Combine(aside, ".git")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return PutBack(path) ? "a program uses its folder" : "it is now at " + aside; }
        // From here on it goes. Git forgets one that is missing just as well when asked for all of them.
        if ((await GitAsync(["worktree", "remove", "--", path]).ConfigureAwait(false)).ExitCode != 0) await GitAsync(["worktree", "prune"]).ConfigureAwait(false);
        return null;
    }

    /// <summary>False: the remote keeps it, and asked again it would say the same. Null: it did not answer.</summary>
    private async Task<bool?> RemoveAsync(PushedCopy copy, CancellationToken ct)
    {
        // It was the worktree that has just gone: asked there, git would seem to know of no copy.
        if (!Directory.Exists(copy.Folder)) copy = copy with { Folder = Repository };
        if (await copy.SeenAsync(ct).ConfigureAwait(false) is not { } seen) return true;
        // Something else was pushed there since: that is work of its own, and stays listed.
        if (seen != Tip && (Tip is null || !await RepositoryGit.HoldsAsync(copy.Folder, Tip, seen, ct).ConfigureAwait(false))) return false;
        var there = "refs/heads/" + copy.Name;
        var pushed = await RepositoryGit.RunUnattendedAsync(copy.Folder, ["push", "--quiet", "--no-verify", $"--force-with-lease={there}:{seen}", copy.Remote, ":" + there], ct).ConfigureAwait(false);
        if (pushed.ExitCode == 0) return true;
        if (pushed.TimedOut) return null;
        // GitHub removes a merged branch by itself, and only main is fetched here: then what we remember of it is all there is.
        var asked = await RepositoryGit.RunUnattendedAsync(copy.Folder, ["ls-remote", "--exit-code", copy.Remote, there], ct).ConfigureAwait(false);
        if (asked is { ExitCode: 2, TimedOut: false })
            return (await RepositoryGit.RunAsync(copy.Folder, ["update-ref", "-d", $"refs/remotes/{copy.Remote}/{copy.Name}", seen], ct).ConfigureAwait(false)).ExitCode == 0 ? true : null;
        if (asked is not { ExitCode: 0, TimedOut: false }) return null;
        ServerLog.Log($"branches: the copy of {copy.Name} on {copy.Remote} stays: {(asked.Stdout.StartsWith(seen, StringComparison.Ordinal) ? "the remote does not let it go" : "somebody pushed to it")}");
        return false;
    }

    // Named, not found: where only named bare repositories are allowed (safe.bareRepository), git does not take the folder for one.
    private Task<BeagleTerm.Utilities.ProcessRunner.BoundedResult> GitAsync(IReadOnlyList<string> args) =>
        RepositoryGit.RunAsync(Repository, ["--git-dir=" + Repository, .. args], CancellationToken.None);
}
