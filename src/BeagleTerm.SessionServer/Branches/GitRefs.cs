using System.Collections.Concurrent;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>
/// The references of repositories as one look sees them: all of a look's questions are answered from the <see cref="RefsReading"/> that held
/// when it first asked about a repository, however many of its worktrees and branches it asks about. They move at any time, so each look makes
/// its own, and so does whoever decides that work has landed: that costs no git while nothing moved.
/// </summary>
internal sealed class GitRefs
{
    private const string Heads = "refs/heads/", Origin = "refs/remotes/origin/";

    private readonly ConcurrentDictionary<string, RefsReading> _readings = new(StringComparer.Ordinal);

    /// <summary>What is known of the references of a folder's repository.</summary>
    public RefsReading Of(string folder) => RepositoryGit.PlaceOf(folder) is { } repository ? _readings.GetOrAdd(repository, RefsReading.Now) : new();

    /// <summary>
    /// The branch work ends up on: <c>origin</c>'s own default, else its main or master; without a remote the local one, else what is checked out.
    /// With a <paramref name="baseBranch"/> it is that one, on <c>origin</c> or else here, and no other when there is none of that name.
    /// A reference without a commit: it is that one, and it can't be read.
    /// </summary>
    public async Task<(string? Reference, bool Remote, string? Sha)> MainAsync(string folder, CancellationToken ct, string? baseBranch = null)
    {
        if (baseBranch is null)
        {
            if (await Of(folder).DefaultAsync(folder, ct).ConfigureAwait(false) is not { } named) return default;
            // A default that is not there all the same is told by its missing commit.
            if (named.Length > 0) return (named, true, (await TipAsync(folder, named, ct).ConfigureAwait(false)).Sha);
        }
        string[] candidates = baseBranch is null ? [Origin + "main", Origin + "master", Heads + "main", Heads + "master", "HEAD"] : [Origin + baseBranch, Heads + baseBranch];
        foreach (var candidate in candidates)
        {
            var (sha, answered) = await TipAsync(folder, candidate, ct).ConfigureAwait(false);
            // The next one would be another branch, and work could count as merged into it.
            if (!answered) return default;
            if (sha is not null) return (candidate, candidate.StartsWith(Origin, StringComparison.Ordinal), sha);
        }
        return default;
    }

    /// <summary>The commit a branch here or on <c>origin</c> is at (or <c>HEAD</c>), or null when there is none of that name; <c>Told</c> is false when git gave no answer to that.</summary>
    public async Task<(string? Sha, bool Told)> TipAsync(string folder, string reference, CancellationToken ct)
    {
        // Each worktree has its own.
        if (reference == "HEAD") return await RepositoryGit.CommitAsync(folder, reference, ct).ConfigureAwait(false);
        return await Of(folder).RefsAsync(folder, ct).ConfigureAwait(false) is { } refs ? (refs.GetValueOrDefault(reference)?.Tip, true) : (null, false);
    }
}
