namespace BeagleTerm.SessionServer.Branches;

/// <summary>
/// The references of repositories as one look sees them: read once for each repository, however many of its worktrees and branches are asked about.
/// They move at any time, so each look makes its own, and so does whoever decides that work has landed. Not for several threads at once.
/// </summary>
internal sealed class GitRefs
{
    private const string Heads = "refs/heads/", Origin = "refs/remotes/origin/";

    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _tips = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _defaults = new(StringComparer.Ordinal);

    /// <summary>
    /// The branch work ends up on: <c>origin</c>'s own default, else its main or master; without a remote the local one, else what is checked out.
    /// With a <paramref name="baseBranch"/> it is that one, on <c>origin</c> or else here, and no other when there is none of that name.
    /// A reference without a commit: it is that one, and it can't be read.
    /// </summary>
    public async Task<(string? Reference, bool Remote, string? Sha)> MainAsync(string folder, CancellationToken ct, string? baseBranch = null)
    {
        if (baseBranch is null && await DefaultAsync(folder, ct).ConfigureAwait(false) is var (named, told))
        {
            if (!told) return default;
            if (named is not null) return (named, true, (await TipAsync(folder, named, ct).ConfigureAwait(false)).Sha);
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
        var repository = RepositoryGit.PlaceOf(folder);
        if (repository is null || !_tips.TryGetValue(repository, out var tips))
        {
            var r = await RepositoryGit.ReadAsync(folder, ["for-each-ref", "--format=%(refname)%00%(objectname)", Heads, Origin], ct).ConfigureAwait(false);
            if (r is not { ExitCode: 0, TimedOut: false, Truncated: false }) return (null, false);
            tips = r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split('\0')).Where(p => p.Length == 2)
                .ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
            if (repository is not null) _tips[repository] = tips;
        }
        return (tips.GetValueOrDefault(reference), true);
    }

    /// <summary>What <c>origin</c> calls its default; a branch that is not there all the same is told by its missing commit.</summary>
    private async Task<(string? Reference, bool Told)> DefaultAsync(string folder, CancellationToken ct)
    {
        var repository = RepositoryGit.PlaceOf(folder);
        if (repository is not null && _defaults.TryGetValue(repository, out var known)) return (known, true);
        var named = await RepositoryGit.ReadAsync(folder, ["symbolic-ref", "--quiet", Origin + "HEAD"], ct).ConfigureAwait(false);
        if (named.TimedOut) return (null, false);
        if (named.ExitCode != 0 || named.Stdout.Trim() is not { } target || !target.StartsWith(Origin, StringComparison.Ordinal)) return (null, true);
        if (repository is not null) _defaults[repository] = target;
        return (target, true);
    }
}
