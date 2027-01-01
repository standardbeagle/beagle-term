using BeagleTerm.Lifetimes;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>
/// A branch, a worktree or both, about to be made in the repository <paramref name="Folder"/> is in: whose it is and what ends it is on
/// record before git runs (<see cref="LifetimeStore"/>).
/// </summary>
internal sealed record WorktreeCreation(string Folder, string Branch, LifetimeOwner Owner, LifetimeEnd End)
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

    /// <summary>Makes it without the repository's hooks.</summary>
    /// <inheritdoc cref="MakeAsync{T}"/>
    public Task<ProcessRunner.BoundedResult> MakeAsync(LifetimeStore? records, CancellationToken ct) => MakeAsync(records, RepositoryGit.RunAsync, r => r.ExitCode == 0, ct);

    /// <summary>
    /// Makes it. Every worktree and branch the daemon creates is made here. A server that ends in between leaves a record without its
    /// thing, which is swept, and never a thing without its record.
    /// </summary>
    /// <param name="records">Null: nothing is recorded, as in a test without a server.</param>
    /// <param name="git">The caller's own way to run git (<see cref="RepositoryGit"/>, or the user's with their hooks).</param>
    /// <exception cref="LifetimeNotRecordedException">Nothing was made.</exception>
    /// <exception cref="InvalidOperationException">Git can't tell which repository the folder is of, or whether the branch is there; nothing was made.</exception>
    public async Task<T> MakeAsync<T>(LifetimeStore? records, Func<string, IReadOnlyList<string>, CancellationToken, Task<T>> git, Func<T, bool> made, CancellationToken ct)
    {
        if (records is null) return await git(Folder, Arguments(), ct).ConfigureAwait(false);
        var repository = await RepositoryGit.CommonAsync(Folder, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("git cannot tell which repository the folder is of");
        var branch = Thing.Branch(repository, Branch);
        var tree = Path is null ? null : Thing.Worktree(Path);
        // What is there already is somebody else's, and git is about to refuse it.
        var newBranch = !BranchExists && !(await BranchIsThereAsync(repository, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("git cannot tell which branches there are"));
        var newTree = tree is not null && IsFree(Path!);
        // Git would make it too. Made first, since a sweep takes a folder whose parent is missing for one on a disk that is not mounted.
        if (newTree && System.IO.Path.GetDirectoryName(tree!.Name) is { } parent)
        {
            try { Directory.CreateDirectory(parent); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // git says why
        }
        if (newBranch || (BranchExists && records.Get(branch) is null)) records.Write(branch, Owner, End);
        if (newTree) records.Write(tree!, Owner, End, needs: [], with: [branch]);
        var result = await git(Folder, Arguments(), ct).ConfigureAwait(false);
        if (made(result)) return result;
        // Git can have made the branch and failed at the folder, or left half a folder: what is there keeps its record.
        if (newTree && IsFree(Path!)) records.Forget(tree!);
        if (newBranch && await BranchIsThereAsync(repository, CancellationToken.None).ConfigureAwait(false) == false) records.Forget(branch);
        return result;
    }

    /// <summary>Null: git gave no answer.</summary>
    private async Task<bool?> BranchIsThereAsync(string repository, CancellationToken ct) =>
        await RepositoryGit.CommitAsync(repository, "refs/heads/" + Branch, ct).ConfigureAwait(false) is var (tip, told) && told ? tip is not null : null;

    private static bool IsFree(string path) => !File.Exists(path) && (!Directory.Exists(path) || !Directory.EnumerateFileSystemEntries(path).Any());
}
