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
    /// <summary>Commits on no branch or tag, here or on a remote: git may clean them up once this is deleted. Null: git did not say.</summary>
    public int? OnlyHere { get; init; }
    /// <summary>Its files are the ones of the commit HEAD is on, so going back changes none.</summary>
    public bool SameFiles { get; init; }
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

    public async Task<HistoryRestorePoints> ListAsync(string cwd, CancellationToken ct = default)
    {
        var head = await RunGitAsync(["rev-parse", "HEAD", "HEAD^{tree}"], cwd, ct).ConfigureAwait(false);
        var here = head.ExitCode == 0 ? head.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [];
        // The time is the first part of the name, so sorting by name sorts by time.
        var refs = await RunGitAsync(["for-each-ref", "--sort=-refname",
            $"--format=%(refname){FieldSep}%(objectname){FieldSep}%(tree){FieldSep}%(contents:subject)", GitHistoryApplyService.RestoreRefs],
            cwd, ct).ConfigureAwait(false);
        // Never an empty list for one that could not be read.
        if (refs.ExitCode != 0) return new HistoryRestorePoints { Refusal = HistoryPreviewRefusal.Failed };

        var all = refs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r').Split(FieldSep, 4))
            .Where(l => l.Length == 4 && BranchOf(l[0]) is not null).ToList();
        var points = new List<HistoryRestorePoint>();
        foreach (var line in all.Take(MaxListed))
        {
            points.Add(new HistoryRestorePoint
            {
                Name = line[0], Branch = BranchOf(line[0])!, Hash = line[1], Subject = line[3],
                Made = GitHistoryApplyService.MadeAt(line[0][GitHistoryApplyService.RestoreRefs.Length..]),
                SameFiles = here.Length == 2 && here[1] == line[2],
                OnlyHere = await OnlyHere(cwd, line[1], ct).ConfigureAwait(false),
            });
        }
        return new HistoryRestorePoints
        {
            Branch = await preview.BranchHere(cwd, ct).ConfigureAwait(false),
            Head = here.FirstOrDefault(), Total = all.Count, Points = points,
        };
    }

    /// <summary>
    /// Deletes the restore point if it still names <paramref name="hash"/>, the commit the user saw. An Apply that is
    /// about to rely on it checks in its own transaction that it is there (<c>history-apply-race.kdl</c>).
    /// </summary>
    public async Task<bool> DeleteAsync(string cwd, string name, string hash, CancellationToken ct = default) =>
        BranchOf(name) is not null
        && (await RunGitAsync(["check-ref-format", name], cwd, ct).ConfigureAwait(false)).ExitCode == 0
        && (await RunGitAsync(["update-ref", "--no-deref", "-d", name, hash], cwd, ct).ConfigureAwait(false)).ExitCode == 0;

    private async Task<int?> OnlyHere(string cwd, string hash, CancellationToken ct)
    {
        var count = await RunGitAsync(["rev-list", "--count", hash, "--not", "--branches", "--tags", "--remotes"], cwd, ct).ConfigureAwait(false);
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
