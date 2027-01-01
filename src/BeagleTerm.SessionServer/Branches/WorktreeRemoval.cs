using BeagleTerm.Lifetimes;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>What a removal goes through, in this order. It ends at the first that stays.</summary>
internal enum RemovalStep { Worktree, Branch, Pushed }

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
    /// <param name="ct">Ends only what waits for the remote: git stopped halfway through a folder leaves one that looks full of changes.</param>
    public async Task<RemovalLeft?> RemoveAsync(LifetimeStore? records, CancellationToken ct)
    {
        if (Path is not null && !Directory.Exists(Path)) await GitAsync(["worktree", "prune"]).ConfigureAwait(false);
        else if (Path is not null)
        {
            // Never forced: git refuses when a file in it was changed or added since. What the repository ignores goes with the folder.
            var gone = await GitAsync(["worktree", "remove", "--", Path]).ConfigureAwait(false);
            if (gone.ExitCode != 0) return new(RemovalStep.Worktree, gone.Stderr);
            records?.Forget(Thing.Worktree(Path));
        }
        if (Branch is not null && Tip is not null && await GitAsync(["update-ref", "-d", "refs/heads/" + Branch, Tip]).ConfigureAwait(false) is { ExitCode: not 0 } kept)
            return new(RemovalStep.Branch, kept.Stderr);
        return Pushed is null || await RemoveAsync(Pushed, ct).ConfigureAwait(false) ? null : new(RemovalStep.Pushed);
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
