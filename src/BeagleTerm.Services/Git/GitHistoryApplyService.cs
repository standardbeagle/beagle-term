using System.Globalization;
using System.Security.Cryptography;

namespace BeagleTerm.PowerShell.Git;

/// <summary>Why nothing was applied. The view owns the words. A preview's own refusal is passed on as it is.</summary>
public static class HistoryApplyRefusal
{
    /// <summary>The branch, the new base or the draft is not what the user was looking at.</summary>
    public const string BranchMoved = "branch-moved";
    public const string BaseMoved = "base-moved";
    public const string DraftChanged = "draft-changed";
    public const string NothingToApply = "nothing-to-apply";
    /// <summary>A conflict has no answer yet.</summary>
    public const string OpenQuestion = "open-question";
    /// <summary>Files on disk would change, which is not switched on here, or git did not say where they are.</summary>
    public const string ChangesFiles = "changes-files";
    /// <summary>Files would change on a kind of disk this was not tested on: a Windows folder in WSL, a network disk.</summary>
    public const string UntestedDisk = "untested-disk";
    /// <summary>Files would change, and the worktree is on another disk or mount than its git folder.</summary>
    public const string TwoDisks = "two-disks";
    /// <summary>HEAD is on no branch, so there is none to move.</summary>
    public const string NoBranch = "no-branch";
    public const string OtherWorktree = "other-worktree";
    /// <summary>git has no name and address to put on the new commits.</summary>
    public const string NoIdentity = "no-identity";
    public const string SigningFailed = "signing-failed";
    /// <summary>A commit has text or a date that would not come out the same, so git itself has to rewrite it.</summary>
    public const string CannotKeep = "cannot-keep";
    /// <summary>git did not say whether it moved the branch, and the branch does not show it. The restore point stays.</summary>
    public const string OutcomeUnknown = "outcome-unknown";
    public const string HookRefused = "hook-refused";
    public const string NoRestorePoint = "no-restore-point";
    public const string NotOnThisHostYet = "not-on-this-host-yet";
    /// <summary>Another Apply runs in this repository, in any of its worktrees.</summary>
    public const string ApplyRunning = "apply-running";
    /// <summary>One died halfway and has to be finished first.</summary>
    public const string Unfinished = "unfinished-apply";
    /// <summary>git holds its index.lock.</summary>
    public const string GitBusy = "git-busy";
    /// <summary>A file on disk is not as the old history has it, or stands where a new one goes.</summary>
    public const string FileInTheWay = "file-in-the-way";
    public const string StagedInTheWay = "staged-in-the-way";
    /// <summary>Apply stopped for another reason, and meanwhile somebody had saved a file on top of the new one it had put there.</summary>
    public const string SavedMeanwhile = "saved-meanwhile";
    /// <summary>
    /// Somebody deleted our index.lock and checked out or reset to something else while files changed. Some of the new files
    /// can be among theirs; every old one is among the copies.
    /// </summary>
    public const string FilesLeft = "files-left";
    /// <summary>Somebody deleted our index.lock, or changed the index past it.</summary>
    public const string LockTaken = "lock-taken";
    /// <summary>
    /// Submodules, a sparse checkout, a change of .gitattributes, a name that is not UTF-8, a filter of the user's that failed,
    /// or a disk that cannot move a file without replacing another.
    /// </summary>
    public const string CannotDoFiles = "cannot-do-files";
}

/// <summary>The result on screen. Apply does this one or nothing.</summary>
public sealed record HistorySeen(string Head, string OntoHash, long Version);

/// <summary>
/// The branch went from <see cref="Before"/> to <see cref="After"/>, or <see cref="Refusal"/> says why it did not.
/// <see cref="RestorePoint"/> names the ref that keeps the old commits.
/// </summary>
public sealed record HistoryApplied
{
    public string? Refusal { get; init; }
    public string? Branch { get; init; }
    public string? Before { get; init; }
    public string? After { get; init; }
    public string? RestorePoint { get; init; }
    /// <summary>The file that stopped it.</summary>
    public string? File { get; init; }
    /// <summary>Somebody changed the index meanwhile. Theirs was left, so it is still based on the old history.</summary>
    public bool IndexLeft { get; init; }
    public int CommitsBefore { get; init; }
    public int CommitsAfter { get; init; }
}

/// <summary>
/// Makes a rebase draft real when its final files are the ones the branch has now: the branch moves, and no file and
/// no index entry is touched, so nothing the user has not committed is in the way.
/// <para>
/// Everything slow happens first and moves nothing. The last step is one ref transaction: the branch is still where the
/// user saw it, the restore point still names it and our own ref still names the new commits, or nothing moves.
/// Its steps and what can come between them: tests/Statewalk/models/history-apply-race.kdl.
/// </para>
/// </summary>
public sealed class GitHistoryApplyService : GitServiceBase
{
    internal const string RestoreRefs = "refs/beagle/restore/";
    /// <summary>Names the new commits until the branch does, so <c>git gc</c> cannot remove them.</summary>
    internal const string ApplyingRefs = "refs/beagle/applying/";
    /// <summary>A ref of an Apply this old was left by one that died.</summary>
    internal static readonly TimeSpan LeftBehindAfter = TimeSpan.FromDays(1);
    private const string IdTime = "yyyyMMdd'T'HHmmssfff'Z'";
    /// <summary><c>git hook run --to-stdin</c>.</summary>
    private static readonly Version HookInputGit = new(2, 40);

    private readonly GitHistoryPreviewService _preview;
    private readonly GitHistoryFileMove _files;
    private readonly TimeProvider _time;

    public GitHistoryApplyService(GitHistoryPreviewService preview, TimeProvider? time = null, GitHistoryFileMove? files = null)
    {
        _preview = preview;
        _files = files ?? new GitHistoryFileMove(preview);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Off where its tests have not passed yet.</summary>
    internal bool WorksHere { get; init; } = OperatingSystem.IsLinux();

    /// <summary>
    /// Whether Apply and going back may change files (<see cref="GitHistoryFileMove"/>). Off where its tests have not passed yet.
    /// </summary>
    internal bool ChangesFilesHere { get; init; } = OperatingSystem.IsLinux();

    /// <summary>Why files cannot be changed here (<see cref="HistoryApplyRefusal"/>), or null when they can.</summary>
    public async Task<string?> FilesRefusalAsync(string cwd, CancellationToken ct = default) =>
        WorksHere && ChangesFilesHere ? await _files.FilesRefusalAsync(cwd, ct).ConfigureAwait(false) : HistoryApplyRefusal.ChangesFiles;

    /// <summary>Test seam: called after each step with the name the model gives it and the new tip.</summary>
    internal Func<string, string, Task>? After { get; init; }

    /// <param name="ct">Stops the work before the first ref is written; after that Apply runs to its end.</param>
    public async Task<HistoryApplied> ApplyAsync(
        string cwd, string? onto, HistorySeen seen, Func<string?, HistoryDraft>? draftOf = null, CancellationToken ct = default)
    {
        if (!WorksHere) return Refused(HistoryApplyRefusal.NotOnThisHostYet);
        if (await _files.InTheWayAsync(cwd, ct).ConfigureAwait(false) is { } inTheWay) return Refused(inTheWay);
        HistoryApplied? applied = null;
        string? noFiles = null;
        var preview = await _preview.PreviewAsync(cwd, onto, draftOf, async (p, result) =>
        {
            if (p.FileCount > 0) noFiles = await FilesRefusalAsync(cwd, ct).ConfigureAwait(false);
            if (Changed(p, seen) is null && noFiles is null)
                applied = await ApplyResult(cwd, p, result, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return applied ?? Refused(
            Changed(preview, seen) ?? preview.Refusal
            ?? (preview.Rows.Any(r => r.Outcome == HistoryRowOutcome.Conflict) ? HistoryApplyRefusal.OpenQuestion
                : noFiles ?? HistoryApplyRefusal.NothingToApply)) with { Branch = preview.Branch };
    }

    /// <summary>
    /// Finishes or takes back an Apply that died halfway, and says what became of it. Null when there was none. Asked before
    /// each preview and status, so what is on screen is worked out from what is really there.
    /// </summary>
    public async Task<HistoryRecoveryNote?> RecoverAsync(string cwd, CancellationToken ct = default)
    {
        if (!WorksHere) return null;
        var r = await _files.RecoverAsync(cwd, ct).ConfigureAwait(false);
        var outcome = r.Outcome switch
        {
            HistoryRecovery.Nothing or HistoryRecovery.Running => null,
            HistoryRecovery.Busy => "busy",
            HistoryRecovery.WentBack => "went-back",
            HistoryRecovery.Finished => "finished",
            HistoryRecovery.FinishedIndexLeft => "finished-index-left",
            HistoryRecovery.RefsRefused => "refs-refused",
            HistoryRecovery.WorktreeBroken => "worktree-broken",
            HistoryRecovery.Unreadable => "unreadable",
            HistoryRecovery.UntestedDisk => "untested-disk",
            _ => "asks",
        };
        return outcome is null ? null : new(outcome, r.Detail, r.Kept, r.Branch, r.Saved);
    }

    private static string? Changed(HistoryPreview now, HistorySeen seen) =>
        now.Head is not null && now.Head != seen.Head ? HistoryApplyRefusal.BranchMoved
        : now.OntoHash is not null && now.OntoHash != seen.OntoHash ? HistoryApplyRefusal.BaseMoved
        : now.Draft is not null && now.Draft.Version != seen.Version ? HistoryApplyRefusal.DraftChanged
        : null;

    private async Task<HistoryApplied> ApplyResult(string cwd, HistoryPreview p, HistoryResult result, CancellationToken ct)
    {
        if (p.Branch is null) return Refused(HistoryApplyRefusal.NoBranch);
        HistoryApplied No(string reason) => Refused(reason) with { Branch = p.Branch };
        var branch = "refs/heads/" + p.Branch;
        if (await TopOf(cwd, ct).ConfigureAwait(false) is not { } top) return No(HistoryPreviewRefusal.Failed);
        if (await OpenElsewhere(cwd, branch, ct).ConfigureAwait(false)) return No(HistoryApplyRefusal.OtherWorktree);
        // What commit-tree checks, asked first, so the reason is known.
        if ((await RunGitAsync(["var", "GIT_COMMITTER_IDENT"], cwd, ct).ConfigureAwait(false)).ExitCode != 0)
            return No(HistoryApplyRefusal.NoIdentity);
        if (!await Hook(cwd, ct, "pre-rebase", p.OntoHash!).ConfigureAwait(false)) return No(HistoryApplyRefusal.HookRefused);

        var (tip, rewritten, failure) = await MakeCommits(cwd, result, ct).ConfigureAwait(false);
        if (failure is not null) return No(failure);
        if (tip == p.Head) return No(HistoryApplyRefusal.NothingToApply);
        var changesFiles = !await SameFiles(cwd, p.Head!, tip, result.Objects, ct).ConfigureAwait(false);
        if (changesFiles != p.FileCount > 0) return No(HistoryPreviewRefusal.Failed);

        await RemoveLeftBehind(cwd, ct).ConfigureAwait(false);
        if (!await Store(cwd, p, tip, result.Objects, ct).ConfigureAwait(false)) return No(HistoryPreviewRefusal.Failed);
        await Reached("stored", tip).ConfigureAwait(false);

        var moved = await Move(top, p.Branch, p.Head!, tip, p.OntoHash!, changesFiles).ConfigureAwait(false);
        if (moved.Refusal is not null) return moved;
        await PostRewrite(top, rewritten).ConfigureAwait(false);
        return moved with
        {
            CommitsBefore = p.CommitCount,
            CommitsAfter = p.Rows.Count(r => r.Outcome == HistoryRowOutcome.Same) + result.Commits.Count,
        };
    }

    /// <summary>
    /// Puts the branch back on the commits <paramref name="restorePoint"/> names, by the same guarded move, so going
    /// back has a restore point of its own. <paramref name="head"/> is where the user saw the branch.
    /// </summary>
    public async Task<HistoryApplied> GoBackAsync(string cwd, string restorePoint, string head, CancellationToken ct = default)
    {
        if (!WorksHere) return Refused(HistoryApplyRefusal.NotOnThisHostYet);
        if (await _files.InTheWayAsync(cwd, ct).ConfigureAwait(false) is { } inTheWay) return Refused(inTheWay);
        if (await _preview.BranchHere(cwd, ct).ConfigureAwait(false) is not { } name) return Refused(HistoryApplyRefusal.NoBranch);
        HistoryApplied No(string reason) => Refused(reason) with { Branch = name };
        if (GitRestorePointService.BranchOf(restorePoint) != name || await RefAt(cwd, restorePoint, ct).ConfigureAwait(false) is not { } to)
            return No(HistoryApplyRefusal.NoRestorePoint);
        if (await RefAt(cwd, "refs/heads/" + name, ct).ConfigureAwait(false) != head) return No(HistoryApplyRefusal.BranchMoved);
        if (to == head) return No(HistoryApplyRefusal.NothingToApply);
        if (await _preview.OperationInProgress(cwd, ct).ConfigureAwait(false)) return No(HistoryPreviewRefusal.InProgress);
        if (await OpenElsewhere(cwd, "refs/heads/" + name, ct).ConfigureAwait(false)) return No(HistoryApplyRefusal.OtherWorktree);
        var changesFiles = !await SameFiles(cwd, head, to, objects: null, ct).ConfigureAwait(false);
        if (changesFiles && await FilesRefusalAsync(cwd, ct).ConfigureAwait(false) is { } noFiles) return No(noFiles);
        if (await TopOf(cwd, ct).ConfigureAwait(false) is not { } top) return No(HistoryPreviewRefusal.Failed);
        await RemoveLeftBehind(cwd, ct).ConfigureAwait(false);
        return await Move(top, name, head, to, changesFiles: changesFiles).ConfigureAwait(false);
    }

    /// <summary>
    /// The branch from <paramref name="from"/> to <paramref name="to"/>, whose commits are in the repository, with a
    /// restore point for the old ones. It is not stopped halfway, so a lost connection leaves no ref of ours behind.
    /// </summary>
    /// <param name="known">A commit that was there all along, so what it is made of need not be looked at.</param>
    private async Task<HistoryApplied> Move(string cwd, string name, string from, string to, string? known = null, bool changesFiles = false)
    {
        var ct = CancellationToken.None;
        var id = _time.GetUtcNow().ToString(IdTime, CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        var branch = "refs/heads/" + name;
        var applying = ApplyingRefs + id;
        var restore = RestoreRef(id, branch);

        async Task<HistoryApplied> Undo(string reason)
        {
            // Together, because a move takes the first one away: when that is gone the restore point is not ours to remove.
            if (!await Refs(cwd, ct, $"delete {applying} {to}", $"delete {restore} {from}").ConfigureAwait(false))
                await Refs(cwd, ct, $"delete {applying} {to}").ConfigureAwait(false);
            return Refused(reason) with { Branch = name };
        }

        if (!await Refs(cwd, ct, $"create {applying} {to}").ConfigureAwait(false)
            || !await AllThere(cwd, to, [from, known ?? from], ct).ConfigureAwait(false))
            return await Undo(HistoryPreviewRefusal.Failed).ConfigureAwait(false);
        await Reached("held", to).ConfigureAwait(false);

        var done = new HistoryApplied { Branch = name, Before = from, After = to, RestorePoint = restore };
        if (changesFiles)
        {
            var result = await _files.MoveAsync(cwd, id, branch, from, to,
                save: top => Refs(top, ct, $"create {restore} {from}"),
                move: top => RefsAs(MoveMessage(id), top, ct,
                    $"verify {restore} {from}", $"delete {applying} {to}", $"update {branch} {to} {from}")).ConfigureAwait(false);
            if (result.Refusal is not { } reason) return done with { IndexLeft = result.IndexLeft };
            if (!result.CopiesKept && !result.PlanLeft) return await Undo(reason).ConfigureAwait(false) with { File = result.File };
            if (!result.PlanLeft) await Refs(cwd, ct, $"delete {applying} {to}").ConfigureAwait(false);
            return Refused(reason) with { Branch = name, File = result.File, RestorePoint = restore };
        }

        if (!await Refs(cwd, ct, $"create {restore} {from}").ConfigureAwait(false))
            return await Undo(HistoryPreviewRefusal.Failed).ConfigureAwait(false);
        await Reached("saved", to).ConfigureAwait(false);

        if (await _preview.OperationInProgress(cwd, ct).ConfigureAwait(false))
            return await Undo(HistoryPreviewRefusal.InProgress).ConfigureAwait(false);
        var moved = await Refs(cwd, ct,
            $"verify {restore} {from}", $"delete {applying} {to}", $"update {branch} {to} {from}").ConfigureAwait(false);
        if (moved) return done;

        // git can be killed after it moved the branch, and another terminal can have committed since: the branch says it.
        var now = await RefAt(cwd, branch, ct).ConfigureAwait(false);
        if (now == from) return await Undo(HistoryPreviewRefusal.Failed).ConfigureAwait(false);
        var hasOld = now is not null && await Contains(cwd, now, from, ct).ConfigureAwait(false);
        var hasNew = now is not null && await Contains(cwd, now, to, ct).ConfigureAwait(false);
        // One of the two can contain the other, when only commits without a change were left out.
        if (hasNew && (!hasOld || await Contains(cwd, to, from, ct).ConfigureAwait(false)))
        {
            await Refs(cwd, ct, $"delete {applying} {to}").ConfigureAwait(false);
            return done;
        }
        if (hasOld) return await Undo(HistoryApplyRefusal.BranchMoved).ConfigureAwait(false);
        await Refs(cwd, ct, $"delete {applying} {to}").ConfigureAwait(false);
        return Refused(HistoryApplyRefusal.OutcomeUnknown) with { Branch = name, RestorePoint = restore };
    }

    internal static string RestoreRef(string id, string branch) => $"{RestoreRefs}{id}/{branch["refs/".Length..]}";

    /// <summary>In the branch's log, so a later BeagleTerm can tell this move from somebody's to the same commit.</summary>
    internal static string MoveMessage(string id) => "beagleterm: apply " + id;

    private async Task<bool> Contains(string cwd, string tip, string commit, CancellationToken ct) =>
        (await RunGitAsync(["merge-base", "--is-ancestor", commit, tip], cwd, ct).ConfigureAwait(false)).ExitCode == 0;

    /// <summary>When the Apply was whose refs carry <paramref name="id"/>, or null when it is not one of ours.</summary>
    internal static DateTimeOffset? MadeAt(string id) =>
        DateTimeOffset.TryParseExact(id.Split('-')[0], IdTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var made) ? made : null;

    /// <summary>Writes the commits into the private folder: the user's name and signature, each author's own name and date.</summary>
    private async Task<(string Tip, List<(string Old, string New)> Rewritten, string? Failure)> MakeCommits(
        string cwd, HistoryResult result, CancellationToken ct)
    {
        var tip = result.Parent;
        var rewritten = new List<(string, string)>();
        var sign = (await RunGitAsync(["config", "--type=bool", "--get", "commit.gpgsign"], cwd, ct).ConfigureAwait(false)).Stdout.Trim() == "true";
        // What git could not turn into UTF-8. Written back, it would be lost for good.
        if (result.Commits.Any(c => (c.Author + c.Email + c.Message).Contains('\uFFFD')))
            return (tip, rewritten, HistoryApplyRefusal.CannotKeep);
        foreach (var commit in result.Commits)
        {
            var message = commit.Message + "\n";
            if (commit.Reworded)
            {
                if (await CommitMessageHook(cwd, message, result.Objects, ct).ConfigureAwait(false) is not { } allowed)
                    return (tip, rewritten, HistoryApplyRefusal.HookRefused);
                message = allowed;
            }
            var made = await RunGitAsync(
                // The message is UTF-8 here, whatever this repository says its commits are in.
                ["-c", "i18n.commitEncoding=UTF-8", "commit-tree", sign ? "--gpg-sign" : "--no-gpg-sign", "-p", tip, "-F", "-", commit.Tree],
                cwd, message, new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["GIT_OBJECT_DIRECTORY"] = result.Objects,
                    ["GIT_AUTHOR_NAME"] = commit.Author, ["GIT_AUTHOR_EMAIL"] = commit.Email, ["GIT_AUTHOR_DATE"] = "@" + commit.Date,
                }, ct).ConfigureAwait(false);
            if (made.ExitCode != 0 || made.Stdout.Trim() is not { Length: > 0 } hash)
                return (tip, rewritten, sign ? HistoryApplyRefusal.SigningFailed : HistoryPreviewRefusal.Failed);
            tip = hash;
            rewritten.AddRange(commit.From.Select(old => (old, tip)));
        }
        return (tip, rewritten, await AuthorsKept(cwd, result, tip, ct).ConfigureAwait(false) ? null : HistoryApplyRefusal.CannotKeep);
    }

    /// <summary>git accepts some names and dates only after changing them, without a word.</summary>
    private async Task<bool> AuthorsKept(string cwd, HistoryResult result, string tip, CancellationToken ct)
    {
        var log = await RunGitAsync(["log", "--reverse", "-z", "--no-show-signature", "--encoding=UTF-8", "--date=raw",
                $"--format=%an{FieldSep}%ae{FieldSep}%ad", $"{result.Parent}..{tip}"], cwd,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_OBJECT_DIRECTORY"] = result.Objects }, ct).ConfigureAwait(false);
        return log.ExitCode == 0 && log.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim('\n'))
            .SequenceEqual(result.Commits.Select(c => string.Join(FieldSep, c.Author, c.Email, c.Date)), StringComparer.Ordinal);
    }

    /// <summary>Where to work from: the other history may not have the folder we were asked from.</summary>
    private async Task<string?> TopOf(string cwd, CancellationToken ct) =>
        (await RunGitAsync(["rev-parse", "--show-toplevel"], cwd, ct).ConfigureAwait(false)).Stdout.TrimEnd('\n') is { Length: > 0 } top ? top : null;

    private async Task<bool> SameFiles(string cwd, string head, string tip, string? objects, CancellationToken ct)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (objects is not null) environment["GIT_OBJECT_DIRECTORY"] = objects;
        var trees = await RunGitAsync(["rev-parse", head + "^{tree}", tip + "^{tree}"], cwd, environment, ct).ConfigureAwait(false);
        return trees.ExitCode == 0 && trees.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries) is [var before, var after] && before == after;
    }

    /// <summary>Copies the new commits and what they are made of into the repository, as one pack that git writes and renames.</summary>
    private async Task<bool> Store(string cwd, HistoryPreview p, string tip, string objects, CancellationToken ct)
    {
        var target = await RunGitAsync(["rev-parse", "--path-format=absolute", "--git-path", "objects/pack/pack"], cwd, ct).ConfigureAwait(false);
        if (target.ExitCode != 0) return false;
        // Quoted, or git would split the folder at the character that separates paths.
        var also = "\"" + objects.Replace('\\', '/').Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        var packed = await RunGitAsync(["pack-objects", "--revs", "--quiet", target.Stdout.Trim()], cwd,
            $"{tip}\n^{p.Head}\n^{p.OntoHash}\n",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = also }, ct).ConfigureAwait(false);
        return packed.ExitCode == 0;
    }

    /// <summary>Reads every new object's name, so one that <c>git gc</c> took before our ref held it is noticed.</summary>
    private async Task<bool> AllThere(string cwd, string tip, string[] known, CancellationToken ct) =>
        (await RunGitAsync(["rev-list", "--objects", "--quiet", tip, .. known.Select(k => "^" + k)], cwd, ct).ConfigureAwait(false)).ExitCode == 0;

    private async Task<bool> OpenElsewhere(string cwd, string branch, CancellationToken ct)
    {
        var list = await RunGitAsync(["worktree", "list", "--porcelain"], cwd, ct).ConfigureAwait(false);
        return list.Stdout.Split('\n').Count(l => l.TrimEnd('\r') == "branch " + branch) > 1;
    }

    /// <summary>
    /// The refs of an Apply that died. The restore point goes only with the other one, and only while the branch is
    /// where it was: git killed halfway can have moved the branch and left both.
    /// </summary>
    internal async Task RemoveLeftBehind(string cwd, CancellationToken ct)
    {
        var refs = await RunGitAsync(["for-each-ref", "--format=%(objectname) %(refname)", ApplyingRefs, RestoreRefs], cwd, ct).ConfigureAwait(false);
        var all = refs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ', 2)).Where(l => l.Length == 2).ToList();
        if (all.Count == 0) return;
        var common = (await RunGitAsync(["rev-parse", "--path-format=absolute", "--git-common-dir"], cwd, ct).ConfigureAwait(false)).Stdout.Trim();
        var unfinished = GitHistoryFileMove.Unfinished(common);
        foreach (var left in all.Where(r => r[1].StartsWith(ApplyingRefs, StringComparison.Ordinal)))
        {
            var id = left[1][ApplyingRefs.Length..];
            if (MadeAt(id) is not { } made || _time.GetUtcNow() - made < LeftBehindAfter || id == unfinished) continue;
            var delete = $"delete {left[1]} {left[0]}";
            var saved = $"{RestoreRefs}{id}/";
            string[] both = [.. all.Where(r => r[1].StartsWith(saved, StringComparison.Ordinal))
                .SelectMany(r => new[] { $"verify refs/{r[1][saved.Length..]} {r[0]}", $"delete {r[1]} {r[0]}" })];
            if (GitHistoryFileMove.HasKept(common, id)) both = [];
            if (!await Refs(cwd, ct, [delete, .. both]).ConfigureAwait(false)) await Refs(cwd, ct, delete).ConfigureAwait(false);
        }
    }

    /// <summary>All of <paramref name="changes"/> or none. A line may hold only ref names and hashes, which have no spaces.</summary>
    private Task<bool> Refs(string cwd, CancellationToken ct, params string[] changes) => RefsAs("beagleterm: apply", cwd, ct, changes);

    private async Task<bool> RefsAs(string message, string cwd, CancellationToken ct, params string[] changes) =>
        (await RunGitAsync(["update-ref", "-m", message, "--stdin"], cwd,
            string.Concat(changes.Prepend("start").Append("commit").Select(c => c + "\n")), ct).ConfigureAwait(false)).ExitCode == 0;

    private async Task<string?> RefAt(string cwd, string name, CancellationToken ct) =>
        await RunGitAsync(["rev-parse", "--verify", "--quiet", name], cwd, ct).ConfigureAwait(false) is { ExitCode: 0 } r ? r.Stdout.Trim() : null;

    private async Task<bool> Hook(string cwd, CancellationToken ct, string name, params string[] args) =>
        (await RunGitAsync(["hook", "run", "--ignore-missing", name, "--", .. args], cwd, ct).ConfigureAwait(false)).ExitCode == 0;

    /// <summary>The message as the user's <c>commit-msg</c> hook leaves it, or null when the hook refuses it.</summary>
    private async Task<string?> CommitMessageHook(string cwd, string message, string folder, CancellationToken ct)
    {
        var file = Path.Combine(folder, "BEAGLE_COMMIT_MSG");
        await File.WriteAllTextAsync(file, message, ct).ConfigureAwait(false);
        if (!await Hook(cwd, ct, "commit-msg", file).ConfigureAwait(false)) return null;
        return await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// As after <c>git rebase</c>: the user's notes go along (<c>notes.rewriteRef</c>) and the hook hears of it. The branch
    /// has moved, so nothing that goes wrong here may look as if Apply had failed.
    /// </summary>
    private async Task PostRewrite(string cwd, List<(string Old, string New)> rewritten)
    {
        var ct = CancellationToken.None;
        var pairs = string.Concat(rewritten.Select(r => $"{r.Old} {r.New}\n"));
        try
        {
            await RunGitAsync(["notes", "copy", "--for-rewrite=rebase", "--stdin"], cwd, pairs, ct).ConfigureAwait(false);
            var version = await RunGitAsync(["--version"], cwd, ct).ConfigureAwait(false);
            if (GitHistoryPreviewService.ParseVersion(version.Stdout) is not { } git || git < HookInputGit) return;
            var file = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(file, pairs, ct).ConfigureAwait(false);
                await RunGitAsync(["hook", "run", "--ignore-missing", "--to-stdin=" + file, "post-rewrite", "--", "rebase"], cwd, ct).ConfigureAwait(false);
            }
            finally
            {
                File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private Task Reached(string step, string tip) => After?.Invoke(step, tip) ?? Task.CompletedTask;

    private static HistoryApplied Refused(string reason) => new() { Refusal = reason };
}
