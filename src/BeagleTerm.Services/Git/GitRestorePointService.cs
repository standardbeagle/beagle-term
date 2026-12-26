using System.Globalization;

namespace BeagleTerm.PowerShell.Git;

/// <summary>One branch as it was before an Apply. <see cref="Name"/> is the ref that keeps its commits.</summary>
public sealed record HistoryRestorePoint
{
    public required string Name { get; init; }
    public required string Branch { get; init; }
    public required string Hash { get; init; }
    public required string Subject { get; init; }
    /// <summary>When the Apply was, or null when the ref's name does not say.</summary>
    public DateTimeOffset? Made { get; init; }
    /// <summary>
    /// Commits on none of this repository's branches and tags: git may clean them up once this is deleted. A remote's
    /// copy does not count, because the next push can take it away. Null: git did not say.
    /// </summary>
    public int? OnlyHere { get; init; }
    /// <summary>Its files are the ones of the commit HEAD is on, so going back changes none.</summary>
    public bool SameFiles { get; init; }
    /// <summary>For one HEAD's branch can go back to: how many commits would leave the branch. Null: git did not say.</summary>
    public int? Leaving { get; init; }
    /// <summary>git cannot read the commit: the repository is damaged.</summary>
    public bool Broken { get; init; }
    /// <summary>The folder with copies of files that its Apply or a recovery put away, or null.</summary>
    public string? Kept { get; init; }
    /// <summary>Files whose copy a program went on writing to, so its text is only there. At most <see cref="GitRestorePointService.MaxNamed"/>.</summary>
    public IReadOnlyList<string> WrittenSince { get; init; } = [];
}

/// <summary>Newest first. <see cref="Total"/> counts those beyond the ones listed too.</summary>
public sealed record HistoryRestorePoints
{
    public string? Refusal { get; init; }
    /// <summary>The branch HEAD is on, and its commit.</summary>
    public string? Branch { get; init; }
    public string? Head { get; init; }
    /// <summary>This host can put a branch back (<see cref="GitHistoryApplyService.GoBackAsync"/>).</summary>
    public bool CanGoBack { get; init; }
    /// <summary>Also to one whose files differ (<see cref="HistoryRestorePoint.SameFiles"/>).</summary>
    public bool CanChangeFiles { get; init; }
    /// <summary>Why it cannot change files (<see cref="HistoryApplyRefusal"/>), or null.</summary>
    public string? FilesRefusal { get; init; }
    /// <summary>A merge, rebase, cherry-pick or revert is under way, which going back would get in the way of.</summary>
    public bool InProgress { get; init; }
    public int Total { get; init; }
    public IReadOnlyList<HistoryRestorePoint> Points { get; init; } = [];
}

/// <summary>
/// The restore points <see cref="GitHistoryApplyService"/> leaves. They are read from the repository each time, so every
/// window and every other tool sees the same ones. Only the user deletes one.
/// </summary>
public sealed class GitRestorePointService(GitHistoryPreviewService preview) : GitServiceBase
{
    internal const int MaxListed = 100;
    internal const int MaxNamed = 20;

    public async Task<HistoryRestorePoints> ListAsync(string cwd, CancellationToken ct = default)
    {
        var head = await RunGitAsync(["rev-parse", "HEAD", "HEAD^{tree}"], cwd, ct).ConfigureAwait(false);
        var here = head.ExitCode == 0 ? head.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [];
        var branch = await preview.BranchHere(cwd, ct).ConfigureAwait(false);
        if (await ReadAll(cwd, ct).ConfigureAwait(false) is not { } all)
            return new HistoryRestorePoints { Refusal = HistoryPreviewRefusal.Failed };

        var common = await RunGitAsync(["rev-parse", "--path-format=absolute", "--git-common-dir"], cwd, ct).ConfigureAwait(false);
        var gitDir = common.ExitCode == 0 ? common.Stdout.TrimEnd('\n') : null;

        var points = new List<HistoryRestorePoint>();
        foreach (var (name, hash, commit) in all.Take(MaxListed))
        {
            var id = name[GitHistoryApplyService.RestoreRefs.Length..].Split('/')[0];
            var kept = gitDir is not null && GitHistoryFileMove.HasKept(gitDir, id);
            var read = commit ?? await ReadOne(cwd, hash, ct).ConfigureAwait(false);
            var point = new HistoryRestorePoint
            {
                Name = name, Branch = BranchOf(name)!, Hash = hash, Subject = read?.Subject ?? "", Broken = read is null,
                Made = GitHistoryApplyService.MadeAt(name[GitHistoryApplyService.RestoreRefs.Length..]),
                SameFiles = here.Length == 2 && here[1] == read?.Tree,
                OnlyHere = await OnlyHere(cwd, hash, ct).ConfigureAwait(false),
                Kept = kept ? GitHistoryFileMove.KeptIn(gitDir!, id) : null,
                WrittenSince = kept ? [.. GitHistoryFileMove.WrittenSince(gitDir!, id).Take(MaxNamed)] : [],
            };
            points.Add(!point.Broken && here.Length == 2 && point.Branch == branch
                ? point with { Leaving = await Count(cwd, ct, here[0], "^" + hash).ConfigureAwait(false) }
                : point);
        }
        return new HistoryRestorePoints
        {
            Branch = branch, Head = here.FirstOrDefault(), Total = all.Count, Points = points,
            InProgress = await preview.OperationInProgress(cwd, ct).ConfigureAwait(false),
        };
    }

    /// <summary>
    /// Deletes the restore point if it still names <paramref name="hash"/>, and no more commits hang on it than the
    /// user was told (<paramref name="onlyHere"/>, null when they were told it is not known). An Apply that is about to
    /// rely on it checks in its own transaction that it is there (<c>history-apply-race.kdl</c>).
    /// </summary>
    public async Task<bool> DeleteAsync(string cwd, string name, string hash, int? onlyHere, CancellationToken ct = default)
    {
        // For git a hash of zeros means "whatever it names".
        if (BranchOf(name) is null || hash.Trim('0').Length == 0
            || (await RunGitAsync(["check-ref-format", name], cwd, ct).ConfigureAwait(false)).ExitCode != 0) return false;
        if (onlyHere is { } told && (await OnlyHere(cwd, hash, ct).ConfigureAwait(false) is not { } now || now > told)) return false;
        return (await RunGitAsync(["update-ref", "--no-deref", "-d", name, hash], cwd, ct).ConfigureAwait(false)).ExitCode == 0;
    }

    /// <summary>
    /// Deletes the copies of files that were kept with a restore point, once that is gone (<see cref="DeleteAsync"/>). They can
    /// hold text that is nowhere else, so only for a user who was told.
    /// </summary>
    /// <returns>The folder, when something is still in it.</returns>
    public async Task<string?> DeleteCopiesAsync(string cwd, string name)
    {
        var common = await RunGitAsync(["rev-parse", "--path-format=absolute", "--git-common-dir"], cwd, CancellationToken.None).ConfigureAwait(false);
        var id = name[GitHistoryApplyService.RestoreRefs.Length..].Split('/')[0];
        if (common.ExitCode != 0 || !GitHistoryFileMove.HasKept(common.Stdout.TrimEnd('\n'), id)) return null;
        var kept = GitHistoryFileMove.KeptIn(common.Stdout.TrimEnd('\n'), id);
        try
        {
            Directory.Delete(kept, recursive: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Directory.Exists(kept) ? kept : null;
        }
    }

    /// <summary>
    /// Every restore point, newest first: the time is the first part of the name. The commit is null when it has to be
    /// read on its own, because git answers for none as soon as one is missing. Null when the refs cannot be read.
    /// </summary>
    private async Task<List<(string Name, string Hash, (string Tree, string Subject)? Commit)>?> ReadAll(string cwd, CancellationToken ct)
    {
        const string names = $"%(refname){FieldSep}%(objectname)";
        foreach (var format in new[] { $"{names}{FieldSep}%(tree){FieldSep}%(contents:subject)", names })
        {
            var refs = await RunGitAsync(["for-each-ref", "--sort=-refname", "--format=" + format, GitHistoryApplyService.RestoreRefs],
                cwd, ct).ConfigureAwait(false);
            if (refs.ExitCode != 0) continue;
            return [.. refs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split(FieldSep, 4))
                .Where(l => l.Length >= 2 && BranchOf(l[0]) is not null)
                .Select(l => (l[0], l[1], l.Length == 4 ? ((string, string)?)(l[2], l[3]) : null))];
        }
        return null;
    }

    private async Task<(string Tree, string Subject)?> ReadOne(string cwd, string hash, CancellationToken ct)
    {
        var log = await RunGitAsync(["log", "-1", "--no-show-signature", $"--format=%T{FieldSep}%s", hash, "--"], cwd, ct).ConfigureAwait(false);
        return log.ExitCode == 0 && log.Stdout.TrimEnd().Split(FieldSep, 2) is [var tree, var subject] ? (tree, subject) : null;
    }

    private Task<int?> OnlyHere(string cwd, string hash, CancellationToken ct) => Count(cwd, ct, hash, "--not", "--branches", "--tags");

    private async Task<int?> Count(string cwd, CancellationToken ct, params string[] commits)
    {
        var count = await RunGitAsync(["rev-list", "--count", .. commits], cwd, ct).ConfigureAwait(false);
        return count.ExitCode == 0 && int.TryParse(count.Stdout.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>The branch of <c>refs/beagle/restore/&lt;id&gt;/heads/&lt;branch&gt;</c>, or null for any other name.</summary>
    internal static string? BranchOf(string name)
    {
        const string heads = "heads/";
        if (!name.StartsWith(GitHistoryApplyService.RestoreRefs, StringComparison.Ordinal)) return null;
        return name[GitHistoryApplyService.RestoreRefs.Length..].Split('/', 2) is [{ Length: > 0 }, var rest]
            && rest.StartsWith(heads, StringComparison.Ordinal) && rest.Length > heads.Length ? rest[heads.Length..] : null;
    }
}
