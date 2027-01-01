using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>A pull request GitHub said was merged.</summary>
/// <param name="Repository">The repository's git folder on this host.</param>
/// <param name="Head">The branch's commit that was merged: all up to it is finished, whatever became of it there (a squash, a rebase).</param>
/// <param name="Into">The branch it was merged into; null: the repository's default.</param>
internal sealed record MergedBranch(string Repository, string Branch, string Head, string? Into, int Number, DateTime At);

/// <summary>
/// What was heard of the pull requests of this host's branches: which commit of a branch was merged, and which branch its request goes into.
/// The merges are in a file, since GitHub's list holds the last 50 only, and an older one would make its branch unfinished again. Nothing
/// is taken for merged that GitHub did not say was.
/// </summary>
internal sealed class MergedBranches(string? path, TimeProvider? time = null)
{
    /// <summary>How long a merge is kept once its branch is not here any more: an item's work may still be looked for.</summary>
    internal static readonly TimeSpan Kept = TimeSpan.FromDays(90);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private List<MergedBranch>? _merged;
    /// <summary>Where the open requests go, as last heard.</summary>
    private readonly Dictionary<(string Repository, string Branch), string?> _open = [];
    private bool _unsaved;

    /// <summary>
    /// Takes over what GitHub says of a repository; nothing where it said nothing. A branch with an open request is not finished, whatever
    /// was merged of it before: that merge is forgotten. Where not all open requests are listed, a branch may have one, so no merge is taken over.
    /// </summary>
    /// <param name="here">The branches the repository has on this host.</param>
    public void Hear(string repository, GitHubWork? work, IReadOnlySet<string> here)
    {
        if (work is not { State: GitHubWorkStates.Ok }) return;
        string? Into(string name) => name == work.DefaultBranch ? null : name;
        var open = work.PullRequests.Where(p => !p.FromFork).ToList();
        var before = _time.GetUtcNow().UtcDateTime - Kept;
        lock (_lock)
        {
            foreach (var gone in _open.Keys.Where(k => k.Repository == repository).ToList()) _open.Remove(gone);
            foreach (var p in open)
                if (p.Base is { } name && BacklogBranchName.IsBase(name)) _open.TryAdd((repository, p.Branch), Into(name));

            var known = _merged ??= Read();
            // The name of a commit goes on git's command line.
            var all = work.PullRequestsTotal <= work.PullRequests.Count;
            var heard = from m in work.Merged
                where all && !m.FromFork && m.HeadCommit is { Length: 40 or 64 } head && head.All(char.IsAsciiHexDigitLower) && m.Base is { } name && BacklogBranchName.IsBase(name)
                select new MergedBranch(repository, m.Branch, m.HeadCommit!, Into(m.Base!), m.Number, DateTimeOffset.FromUnixTimeMilliseconds(m.MergedAt).UtcDateTime);
            var next = known.Where(m => m.Repository != repository)
                .Concat(known.Where(m => m.Repository == repository).UnionBy(heard, m => (m.Branch, m.Head))
                    .Where(m => (here.Contains(m.Branch) || m.At >= before) && !open.Any(p => p.Branch == m.Branch))).ToList();
            if (!_unsaved && next.Count == known.Count && next.ToHashSet().SetEquals(known)) return;
            _merged = next;
            _unsaved = !Save(next);
        }
    }

    /// <summary>When the newest merge known of a repository was made; null: none is known.</summary>
    public DateTime? LastIn(string repository)
    {
        // Git writes "/" on Windows too.
        repository = Path.GetFullPath(repository);
        lock (_lock) return (_merged ??= Read()).Where(m => Path.GetFullPath(m.Repository) == repository).Max(m => (DateTime?)m.At);
    }

    public bool IsEmpty { get { lock (_lock) return (_merged ??= Read()).Count == 0; } }

    /// <summary>The commits that were merged of the branches <paramref name="of"/> names; null: of work on no known branch, where only the very commit that was merged counts.</summary>
    public IReadOnlyList<string> HeadsOf(string repository, string tip, Func<string, bool>? of)
    {
        lock (_lock)
            return [.. (_merged ??= Read()).Where(m => m.Repository == repository && (of is null ? m.Head == tip : of(m.Branch))).Select(m => m.Head).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The branch a branch's pull request goes into, or was merged into last; null: the default. Not <c>Told</c>: no request of it is known.</summary>
    public (bool Told, string? Into) IntoOf(string repository, string branch)
    {
        lock (_lock)
        {
            if (_open.TryGetValue((repository, branch), out var into)) return (true, into);
            return (_merged ??= Read()).Where(m => m.Repository == repository && m.Branch == branch).MaxBy(m => m.At) is { } last ? (true, last.Into) : (false, null);
        }
    }

    private List<MergedBranch> Read()
    {
        try
        {
            if (path is not null && File.Exists(path))
                return [.. (JsonSerializer.Deserialize<MergedBranch?[]>(File.ReadAllText(path)) ?? []).OfType<MergedBranch>().Where(m => m is { Repository: not null, Branch: not null, Head: not null })];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ServerLog.Log($"branches: the merges on record could not be read ({ex.GetType().Name}); only those GitHub still lists count");
        }
        return [];
    }

    private bool Save(List<MergedBranch> merged)
    {
        if (path is null) return true;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            OwnerOnlyFile.WriteAllText(path + ".new", JsonSerializer.Serialize(merged));
            File.Move(path + ".new", path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"branches: the merges could not be put on record ({ex.GetType().Name}); the next look tries again");
            return false;
        }
    }
}
