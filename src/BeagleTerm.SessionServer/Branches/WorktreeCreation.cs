namespace BeagleTerm.SessionServer.Branches;

/// <summary>A branch, a worktree or both, about to be made in the repository <paramref name="Folder"/> is in.</summary>
internal sealed record WorktreeCreation(string Folder, string Branch)
{
    /// <summary>The folder of the worktree; null: only the branch is made.</summary>
    public string? Path { get; init; }

    /// <summary>What the new branch starts from; null: the <c>HEAD</c> of <see cref="Folder"/>.</summary>
    public string? From { get; init; }

    /// <summary>The branch is there already, and the worktree is made for it.</summary>
    public bool BranchExists { get; init; }

    /// <summary>Git may still have the folder on its list, though it is gone.</summary>
    public bool MayBeListed { get; init; }

    private IReadOnlyList<string> Arguments()
    {
        string[] from = From is null ? [] : [From];
        if (Path is null) return ["branch", Branch, .. from];
        string[] force = MayBeListed ? ["--force"] : [];
        return BranchExists
            ? ["worktree", "add", .. force, "--", Path, Branch]
            : ["worktree", "add", .. force, "-b", Branch, "--", Path, .. from];
    }

    /// <summary>
    /// Makes it. Every worktree and branch the daemon creates is made here, so what has to be known of one before git runs has this one
    /// place. <paramref name="git"/> is the caller's own way to run git (<see cref="RepositoryGit"/>, or the user's with their hooks).
    /// </summary>
    public Task<T> MakeAsync<T>(Func<string, IReadOnlyList<string>, CancellationToken, Task<T>> git, CancellationToken ct) => git(Folder, Arguments(), ct);
}
