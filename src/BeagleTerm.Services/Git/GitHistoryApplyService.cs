using System.Text.Json.Serialization;
using System.Collections.Concurrent;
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
    /// <summary>A changed file that goes into a commit was saved or staged after the user looked at the result.</summary>
    public const string FilesChanged = "files-changed";
    /// <summary>
    /// Going back, or Apply when only a part goes in, would lose a version that is only staged, in no commit and not on disk. <see cref="HistoryApplied.Message"/> names the files.
    /// </summary>
    public const string StagedInPart = "staged-in-part";
    /// <summary>
    /// git has to write a file that goes into a commit, and a filter of the repository leaves something of it out, which is then
    /// nowhere. <see cref="HistoryApplied.Message"/> names them.
    /// </summary>
    public const string FilterChanges = "filter-changes";
    /// <summary>
    /// Only some changes of a file go into a commit, and git would have to write that file, where the rest is that is not committed.
    /// <see cref="HistoryApplied.Message"/> names them.
    /// </summary>
    public const string RestInTheWay = "rest-in-the-way";
    public const string NothingToApply = "nothing-to-apply";
    /// <summary>A conflict has no answer yet.</summary>
    public const string OpenQuestion = "open-question";
    /// <summary>git would not change the files, and changed nothing. <see cref="HistoryApplied.Message"/> has its reason.</summary>
    public const string GitRefused = "git-refused";
    /// <summary>git stopped while it changed files. The branch did not move; <see cref="HistoryUnfinished"/> stays until the user has put it right.</summary>
    public const string StoppedHalfway = "stopped-halfway";
    /// <summary>A submodule would go, and git deletes its folder with whatever is in it. <see cref="HistoryApplied.Message"/> names them.</summary>
    public const string SubmoduleGoes = "submodule-goes";
    /// <summary>git would bring back a file the user deleted and did not commit. <see cref="HistoryApplied.Message"/> names them.</summary>
    public const string BringsBack = "brings-back";
    /// <summary>Windows cannot have a path of the new version, and git would end in the middle of the files.</summary>
    public const string PathTooLong = "path-too-long";
    /// <summary>A file that changes has a name that differs only in case from another, and this disk keeps one of the two.</summary>
    public const string CaseClash = "case-clash";
    /// <summary><c>git checkout Feature</c> works on such a disk where the branch is <c>feature</c>: to git those are two.</summary>
    public const string BranchCase = "branch-case";
    /// <summary>HEAD is on no branch, so there is none to move.</summary>
    public const string NoBranch = "no-branch";
    public const string OtherWorktree = "other-worktree";
    /// <summary>A branch that was to move along is not where the user saw it, or cannot move. <see cref="HistoryApplied.Message"/> names them.</summary>
    public const string StackChanged = "stack-changed";
    /// <summary>git was killed while it moved the branches: those in <see cref="HistoryApplied.Message"/> moved, the user's own did not.</summary>
    public const string StackHalfway = "stack-halfway";
    /// <summary>git has no name and address to put on the new commits.</summary>
    public const string NoIdentity = "no-identity";
    public const string SigningFailed = "signing-failed";
    /// <summary>A commit has text or a date that would not come out the same, so git itself has to rewrite it.</summary>
    public const string CannotKeep = "cannot-keep";
    /// <summary>git did not say whether it moved the branch, and the branch does not show it. The restore point stays.</summary>
    public const string OutcomeUnknown = "outcome-unknown";
    public const string HookRefused = "hook-refused";
    public const string NoRestorePoint = "no-restore-point";
}

/// <summary>The result on screen. Apply does this one or nothing.</summary>
public sealed record HistorySeen(string Head, string OntoHash, long Version, string? Remembered = null, string? Uncommitted = null);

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
    /// <summary>The branches that moved along. Each has a restore point beside <see cref="RestorePoint"/>.</summary>
    public IReadOnlyList<HistoryStackMoved> Stack { get; init; } = [];
    /// <summary>Branches that were to move along and did not, although this one moved.</summary>
    public IReadOnlyList<string> NotMoved { get; init; } = [];
    /// <summary>git could not say afterwards whether it has written every file.</summary>
    public bool NotChecked { get; init; }
    /// <summary>What git said.</summary>
    public string? Message { get; init; }
    /// <summary>The commit that holds the changed files for the time of an Apply or a way back, when it could not be taken off the branch again.</summary>
    public string? StillOnTop { get; init; }
    /// <summary>The changed files are staged now, because git could not put its index back.</summary>
    public bool StillStaged { get; init; }
    /// <summary>Files that went into the commit somebody made at that moment, because they were staged just then.</summary>
    public IReadOnlyList<string> TakenAlong { get; init; } = [];
    /// <summary>The commit below the first of those up to <see cref="LeftOut"/>, when that is not <see cref="Before"/>.</summary>
    public string? LeftOutAfter { get; init; }
    /// <summary>The last of the commits somebody made in the instant before git moved the branch. They are on no branch now.</summary>
    public string? LeftOut { get; init; }
    /// <summary>Files that differ between the two versions and are not as the new one has them, although git moved the branch.</summary>
    public IReadOnlyList<string> NotWritten { get; init; } = [];
    /// <summary>Applied, but what the user wanted remembered or forgotten could not be saved.</summary>
    public bool AnswersNotSaved { get; init; }
    /// <summary>The answers that the result used, without their texts. Not for the window.</summary>
    [JsonIgnore]
    public IReadOnlyList<HistoryAnswer> Answered { get; init; } = [];
    public int CommitsBefore { get; init; }
    public int CommitsAfter { get; init; }
}

/// <summary>
/// An Apply or a way back that was cut off while git changed files: the branch is where it was, and
/// <see cref="Files"/> that differ between the two versions are not as the branch has them. Only told, never repaired:
/// what is on disk can be the user's own work.
/// </summary>
/// <param name="StashName">What the user is told to call the stash that puts everything aside.</param>
/// <param name="Stash">The commit of that stash, for as long as it is there.</param>
public sealed record HistoryUnfinished(
    string Branch, string RestorePoint, int FileCount, IReadOnlyList<string> Files, string StashName, string? Stash)
{
    /// <summary>
    /// Set when it was cut off between the branches of a stack: the ones that did not move when <see cref="BranchMoved"/>,
    /// else the ones that moved without this one.
    /// </summary>
    public IReadOnlyList<string> Stack { get; init; } = [];
    public bool BranchMoved { get; init; }
    /// <summary>
    /// The branch ends with the commit that holds the user's changed files for the time of an Apply or a way back:
    /// this one. <c>git reset --soft HEAD~1</c> takes it off: the files stay as they are, and everything staged stays staged.
    /// </summary>
    public string? OnTop { get; init; }
}

/// <summary>
/// Makes a rebase draft real. Everything slow happens first and moves nothing.
/// <para>
/// When the final files are the ones the branch has now, the last step is one ref transaction and touches no file and no
/// index entry: the branch is still where the user saw it, the restore point still names it and our own ref still names
/// the new commits, or nothing moves. What can come between the steps: tests/Statewalk/models/history-apply-race.kdl, and
/// for files that change: history-apply-files-race.kdl; for changed files that go into a commit: history-apply-uncommitted.kdl.
/// </para>
/// <para>
/// When files change, <c>git checkout</c> does the last step, and only git ever writes the user's files. It refuses when an
/// uncommitted change, or an untracked or ignored file, is in the way. It does not compare the branch with the commit the
/// user saw, so a commit made in that instant is looked for afterwards (<see cref="HistoryApplied.LeftOut"/>).
/// </para>
/// <para>
/// Changed files that go into a commit are first committed on top, which changes the branch and the index and no file. From
/// there everything is as above, and the restore point is that commit. A way back to it takes it off again, so the files are
/// uncommitted as before.
/// </para>
/// <para>
/// The other branches of a stack move in the same ref transaction. When git has to change files first, each moves right
/// after it, and one that somebody moved or opened in between stays (<see cref="HistoryApplied.NotMoved"/>).
/// </para>
/// </summary>
public sealed class GitHistoryApplyService : GitServiceBase
{
    internal const string RestoreRefs = "refs/beagle/restore/";
    /// <summary>Names the new commits until the branch does, so <c>git gc</c> cannot remove them.</summary>
    internal const string ApplyingRefs = "refs/beagle/applying/";
    /// <summary>
    /// <c>&lt;id&gt;/heads/&lt;branch&gt;</c> names where another branch of the stack goes, until it is there. So it is also known
    /// which of the restore points of one Apply is the one of the branch that the user was on.
    /// </summary>
    internal const string StackRefs = "refs/beagle/applying-stack/";
    /// <summary>What the reflog of a branch says of a move of ours.</summary>
    internal const string MoveNote = "beagleterm: apply";
    /// <summary>A ref of an Apply this old was left by one that died.</summary>
    internal static readonly TimeSpan LeftBehindAfter = TimeSpan.FromDays(1);
    private const int MaxMessage = 2000;
    private const int MaxNamed = 10;
    /// <summary>The ids of the moves this process is making now, and the commits with changed files it has put on a branch for one.</summary>
    private static readonly ConcurrentDictionary<string, bool> Running = new(StringComparer.Ordinal);
    private const string IdTime = "yyyyMMdd'T'HHmmssfff'Z'";
    /// <summary><c>git hook run --to-stdin</c>.</summary>
    private static readonly Version HookInputGit = new(2, 40);

    private readonly GitHistoryPreviewService _preview;
    private readonly TimeProvider _time;

    public GitHistoryApplyService(GitHistoryPreviewService preview, TimeProvider? time = null)
    {
        _preview = preview;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Test seam: called after each step with the name the model gives it and the new tip.</summary>
    internal Func<string, string, Task>? After { get; init; }

    /// <param name="ct">Stops the work before the first ref is written; after that Apply runs to its end.</param>
    /// <param name="stack">The other branches to move along: some of <see cref="HistoryPreview.Stack"/>. The rest stay.</param>
    /// <param name="result">The <see cref="HistoryResult.Name"/> of the only result to apply.</param>
    public async Task<HistoryApplied> ApplyAsync(
        string cwd, string? onto, HistorySeen seen, Func<string?, HistoryDraft>? draftOf = null, CancellationToken ct = default,
        HistoryRemembered? remembered = null, string? result = null, IReadOnlyList<HistoryStackMove>? stack = null)
    {
        cwd = await TopOf(cwd, ct).ConfigureAwait(false);
        HistoryApplied? applied = null;
        var preview = await _preview.PreviewAsync(cwd, onto, draftOf, async (p, now) =>
        {
            // The branch would end where it is: no hook and no question is worth that.
            if (Changed(p, seen) is not null || (now.Commits.Count == 0 && now.Parent == p.Head)) return;
            applied = result is not null && now.Name != result ? Refused(HistoryRequestRefusal.ResultChanged) with { Branch = p.Branch }
                : await ApplyResult(cwd, p, now, stack ?? [], ct).ConfigureAwait(false) with { Answered = [.. p.Rows.SelectMany(r => r.Answered)] };
        }, ct, remembered).ConfigureAwait(false);

        return applied ?? Refused(
            Changed(preview, seen) ?? preview.Refusal
            ?? (preview.Rows.Any(r => r.Outcome == HistoryRowOutcome.Conflict) ? HistoryApplyRefusal.OpenQuestion
                : HistoryApplyRefusal.NothingToApply)) with { Branch = preview.Branch };
    }

    private static string? Changed(HistoryPreview now, HistorySeen seen) =>
        now.Head is not null && now.Head != seen.Head ? HistoryApplyRefusal.BranchMoved
        : now.OntoHash is not null && now.OntoHash != seen.OntoHash ? HistoryApplyRefusal.BaseMoved
        : now.Draft is not null && now.Draft.Version != seen.Version ? HistoryApplyRefusal.DraftChanged
        // Another draft that was applied meanwhile can have changed what is remembered.
        : now.Refusal is null && now.Remembered != seen.Remembered ? HistoryApplyRefusal.DraftChanged
        : now.Refusal is null && now.Uncommitted != seen.Uncommitted ? HistoryApplyRefusal.FilesChanged
        : null;

    private async Task<HistoryApplied> ApplyResult(
        string cwd, HistoryPreview p, HistoryResult result, IReadOnlyList<HistoryStackMove> stack, CancellationToken ct)
    {
        if (p.Branch is null) return Refused(HistoryApplyRefusal.NoBranch);
        HistoryApplied No(string reason) => Refused(reason) with { Branch = p.Branch };
        var branch = "refs/heads/" + p.Branch;
        if (await OpenElsewhere(cwd, branch, ct).ConfigureAwait(false)) return No(HistoryApplyRefusal.OtherWorktree);
        string[] changed = [.. stack.Where(m => p.Stack?.Any(b => b.Name == m.Name && b.From == m.From && !b.Elsewhere) != true).Select(m => m.Name)];
        if (changed.Length > 0) return No(HistoryApplyRefusal.StackChanged) with { Message = Named(changed) };
        // What commit-tree checks, asked first, so the reason is known.
        if ((await RunGitAsync(["var", "GIT_COMMITTER_IDENT"], cwd, ct).ConfigureAwait(false)).ExitCode != 0)
            return No(HistoryApplyRefusal.NoIdentity);
        if (!await Hook(cwd, ct, "pre-rebase", p.OntoHash!).ConfigureAwait(false)) return No(HistoryApplyRefusal.HookRefused);

        var (tip, rewritten, failure) = await MakeCommits(cwd, result, ct).ConfigureAwait(false);
        if (failure is not null) return No(failure);
        if (tip == p.Head) return No(HistoryApplyRefusal.NothingToApply);
        string? onTop = null;
        if (result.Uncommitted is { } files && (onTop = await MakeOnTop(cwd, p, files, result.Objects, ct).ConfigureAwait(false)) is null)
            return No(HistoryPreviewRefusal.Failed);
        var changesFiles = !await SameFiles(cwd, onTop ?? p.Head!, tip, result.Objects, ct).ConfigureAwait(false);
        if (changesFiles != p.FileCount > 0) return No(HistoryPreviewRefusal.Failed);

        await RemoveLeftBehind(cwd, ct).ConfigureAwait(false);
        if (!await Store(cwd, p, tip, onTop, result.Objects, ct).ConfigureAwait(false)) return No(HistoryPreviewRefusal.Failed);
        await Reached("stored", tip).ConfigureAwait(false);

        var newOf = rewritten.ToDictionary(r => r.Old, r => r.New, StringComparer.Ordinal);
        var others = p.Stack!.Where(b => stack.Any(m => m.Name == b.Name))
            .Select(b => new HistoryStackMoved(b.Name, b.From, b.At is null ? result.Parent : newOf.GetValueOrDefault(b.At, b.At)))
            .Where(b => b.Before != b.After).ToList();
        var moved = onTop is null
            ? await Move(cwd, p.Branch, p.Head!, tip, changesFiles, others, p.OntoHash!).ConfigureAwait(false)
            : await WhileOnTop(onTop, () => MoveFrom(onTop, cwd, p, tip, changesFiles, others)).ConfigureAwait(false);
        if (moved.Refusal is not null) return moved;
        await PostRewrite(cwd, rewritten).ConfigureAwait(false);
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
    /// <param name="stack">The other branches to put back too: some of <see cref="HistoryRestorePoint.With"/>.</param>
    public async Task<HistoryApplied> GoBackAsync(
        string cwd, string restorePoint, string head, CancellationToken ct = default, IReadOnlyList<HistoryStackMove>? stack = null)
    {
        cwd = await TopOf(cwd, ct).ConfigureAwait(false);
        if (await _preview.BranchHere(cwd, ct).ConfigureAwait(false) is not { } name) return Refused(HistoryApplyRefusal.NoBranch);
        HistoryApplied No(string reason) => Refused(reason) with { Branch = name };
        if (GitRestorePointService.BranchOf(restorePoint) != name || await RefAt(cwd, restorePoint, ct).ConfigureAwait(false) is not { } to)
            return No(HistoryApplyRefusal.NoRestorePoint);
        if (await RefAt(cwd, "refs/heads/" + name, ct).ConfigureAwait(false) != head) return No(HistoryApplyRefusal.BranchMoved);
        if (to == head) return No(HistoryApplyRefusal.NothingToApply);
        if (await _preview.OperationInProgress(cwd, ct).ConfigureAwait(false)) return No(HistoryPreviewRefusal.InProgress);
        if (await OpenElsewhere(cwd, "refs/heads/" + name, ct).ConfigureAwait(false)) return No(HistoryApplyRefusal.OtherWorktree);
        var saved = restorePoint[..^name.Length];
        var (others, changed) = (new List<HistoryStackMoved>(), new List<string>());
        foreach (var move in stack ?? [])
        {
            // rev-parse takes more than names.
            if (move.Name != name && (await RunGitAsync(["check-ref-format", "refs/heads/" + move.Name], cwd, ct).ConfigureAwait(false)).ExitCode == 0
                && await RefAt(cwd, saved + move.Name, ct).ConfigureAwait(false) is { } back
                && await RefAt(cwd, "refs/heads/" + move.Name, ct).ConfigureAwait(false) == move.From
                && !await OpenElsewhere(cwd, "refs/heads/" + move.Name, ct).ConfigureAwait(false))
            {
                if (back != move.From) others.Add(new(move.Name, move.From, back));
            }
            else changed.Add(move.Name);
        }
        if (changed.Count > 0) return No(HistoryApplyRefusal.StackChanged) with { Message = Named(changed) };
        var changesFiles = !await SameFiles(cwd, head, to, objects: null, ct).ConfigureAwait(false);
        await RemoveLeftBehind(cwd, ct).ConfigureAwait(false);
        if (await UnderOnTop(cwd, to, ct).ConfigureAwait(false) is not { } under)
            return await Move(cwd, name, head, to, changesFiles, others).ConfigureAwait(false);
        if (await Between(cwd, under, to, ct).ConfigureAwait(false) is not { } changes
            || await _preview.Uncommitted(cwd, ct).ConfigureAwait(false) is not { } open) return No(HistoryPreviewRefusal.Failed);
        if (Half(open.Files, changes) is { Length: > 0 } half) return No(HistoryApplyRefusal.StagedInPart) with { Message = Named(half) };
        // Where the disk has no executable bit, one that was staged is nowhere else, so that file stays staged.
        var bitOnDisk = (await RunGitAsync(["config", "--type=bool", "core.fileMode"], cwd, ct).ConfigureAwait(false)).Stdout.Trim() != "false";
        bool OnlyStaged((string Old, string New, string Path) c) => !bitOnDisk && c.New.StartsWith("100", StringComparison.Ordinal)
            && c.New[..6] != (c.Old.StartsWith('0') ? "100644" : c.Old[..6]);
        return await WhileOnTop(to, async () =>
        {
            var moved = await Move(cwd, name, head, to, changesFiles, others).ConfigureAwait(false);
            if (moved.Refusal is not null) return moved;
            await Reached("back", to).ConfigureAwait(false);
            return await TakeOff(cwd, name, to, under, [.. changes.Select(c => new Entry(c.Path, c.New, OnlyStaged(c) ? c.New : null))]).ConfigureAwait(false) switch
            {
                null => moved with { StillOnTop = to },
                var back => moved with { After = under, StillStaged = !back.Value },
            };
        }).ConfigureAwait(false);
    }

    /// <summary>Those of these files that have a staged version that is nowhere else, or that git has no single version of.</summary>
    private static string[] Half(IEnumerable<HistoryOpenFile> open, IEnumerable<(string Old, string New, string Path)> changes) =>
        [.. open.Where(f => f.Problem is not null && changes.Any(c => c.Path == f.Path || Crosses(c.Path, f.Path))).Select(f => f.Path).Distinct()];

    private static async Task<HistoryApplied> WhileOnTop(string commit, Func<Task<HistoryApplied>> move)
    {
        Running[commit] = true;
        try { return await move().ConfigureAwait(false); }
        finally { Running.TryRemove(commit, out _); }
    }

    /// <summary>
    /// The ordinary move, with the user's changed files committed on top first. When it does not happen they are
    /// uncommitted again, as they were.
    /// </summary>
    private async Task<HistoryApplied> MoveFrom(
        string onTop, string cwd, HistoryPreview p, string tip, bool changesFiles, IReadOnlyList<HistoryStackMoved> others)
    {
        var ct = CancellationToken.None;
        HistoryApplied No(string reason) => Refused(reason) with { Branch = p.Branch };
        if (await Between(cwd, p.Head!, onTop, ct).ConfigureAwait(false) is not { } changes) return No(HistoryPreviewRefusal.Failed);
        // Of these the commit on top has only some changes, and the rest is on disk.
        var inPart = p.OpenFiles.Where(f => f.Parts is not null && !f.All && changes.Any(c => c.Path == f.Path)).ToDictionary(f => f.Path, f => f.Staged, StringComparer.Ordinal);
        if (changesFiles)
        {
            if (inPart.Count > 0)
            {
                if (await Differ(cwd, onTop, tip, ct).ConfigureAwait(false) is not { } differ) return No(HistoryPreviewRefusal.Failed);
                string[] inTheWay = [.. differ.Select(d => d.Path).Where(inPart.ContainsKey).Distinct()];
                if (inTheWay.Length > 0) return No(HistoryApplyRefusal.RestInTheWay) with { Message = Named(inTheWay) };
            }
            if (await FilteredOut(cwd, onTop, tip, changes, ct).ConfigureAwait(false) is not { } filtered) return No(HistoryPreviewRefusal.Failed);
            if (filtered.Count > 0) return No(HistoryApplyRefusal.FilterChanges) with { Message = Named(filtered) };
        }
        // A version staged since then is nowhere else. git compares nothing when it writes an entry, so look as late as possible.
        if (await _preview.Uncommitted(cwd, ct).ConfigureAwait(false) is not { } open) return No(HistoryPreviewRefusal.Failed);
        if (Half(open.Files, changes).Length > 0) return No(HistoryApplyRefusal.FilesChanged);
        if (await _preview.BranchHere(cwd, ct).ConfigureAwait(false) != p.Branch) return No(HistoryApplyRefusal.BranchMoved);
        if (await InIndex(cwd, p.Head!, ct).ConfigureAwait(false) is not { } staged) return No(HistoryPreviewRefusal.Failed);
        // All of a file can be staged while only a part goes in: that text is on disk too.
        if (changes.Any(c => staged.TryGetValue(c.Path, out var e) && e.Index != c.New && e.Index != inPart.GetValueOrDefault(c.Path)
            || PushesOut(staged, c.Path, c.New))) return No(HistoryApplyRefusal.FilesChanged);
        // For a file marked assume-unchanged or skip-worktree git status does not look at the disk, so the staged text may be nowhere else.
        foreach (var (path, full) in inPart)
        {
            if (full is null) continue;
            var mark = await RunGitAsync(["--literal-pathspecs", "ls-files", "-v", "-z", "--", path], cwd, ct).ConfigureAwait(false);
            if (mark.ExitCode != 0 || !mark.Stdout.StartsWith("H ", StringComparison.Ordinal)) return No(HistoryApplyRefusal.StagedInPart) with { Message = path };
        }
        List<Entry> entries = [.. changes.Select(c => new Entry(c.Path, c.New, staged.TryGetValue(c.Path, out var e) ? e.Index : null))];

        // The index first: cut off here, the files are staged and nothing else.
        var git = await SetIndex(cwd, changes.Select(c => (c.New, c.Path)), ct).ConfigureAwait(false);
        if (git.ExitCode != 0) return No(HistoryApplyRefusal.GitRefused) with { Message = Said(git) };
        await Reached("staged", onTop).ConfigureAwait(false);
        if (!await Refs(cwd, ct, $"update refs/heads/{p.Branch} {onTop} {p.Head}").ConfigureAwait(false))
        {
            var back = await PutBack(cwd, entries, ct).ConfigureAwait(false);
            var theirs = await Between(cwd, p.Head!, "HEAD", ct).ConfigureAwait(false) ?? [];
            return No(HistoryApplyRefusal.BranchMoved) with
            {
                StillStaged = !back,
                TakenAlong = [.. theirs.Where(t => entries.Any(e => e.Path == t.Path && e.Ours == t.New)).Select(t => t.Path).Take(MaxNamed)],
            };
        }
        await Reached("on-top", onTop).ConfigureAwait(false);
        var moved = await AllThere(cwd, onTop, [p.Head!], ct).ConfigureAwait(false)
            ? await Move(cwd, p.Branch!, onTop, tip, changesFiles, others, p.OntoHash!).ConfigureAwait(false)
            : No(HistoryPreviewRefusal.Failed);
        if (moved.Refusal is null) return moved with { Before = p.Head, LeftOutAfter = moved.LeftOut is null ? null : onTop };
        // With a restore point it is not known, or not true, that nothing has changed.
        if (moved.RestorePoint is not null) return moved with { StillOnTop = onTop };
        return await TakeOff(cwd, p.Branch!, onTop, p.Head!, entries).ConfigureAwait(false) switch
        {
            null => moved with { StillOnTop = onTop },
            var back => moved with { StillStaged = !back.Value },
        };
    }

    /// <summary>
    /// Takes the commit with the changed files off the branch: they are uncommitted again. No file is touched. The branch
    /// first, so cut off after it the files are staged and nothing else.
    /// </summary>
    /// <returns>Null when the commit is still there, else whether the index is as before too.</returns>
    private async Task<bool?> TakeOff(string cwd, string name, string onTop, string under, IReadOnlyList<Entry> entries)
    {
        var ct = CancellationToken.None;
        if (await _preview.BranchHere(cwd, ct).ConfigureAwait(false) != name
            || !await Refs(cwd, ct, $"update refs/heads/{name} {under} {onTop}").ConfigureAwait(false)) return null;
        await Reached("taken-off", onTop).ConfigureAwait(false);
        return await PutBack(cwd, entries, ct).ConfigureAwait(false);
    }

    /// <summary>A path we staged: what we wrote for it, and what was staged before; null when nothing was.</summary>
    private sealed record Entry(string Path, string Ours, string? Before);

    /// <summary>
    /// Unstages what we staged. What somebody staged since stays, and so does an entry that the branch has by now: they
    /// committed it, and the earlier one would undo that in their next commit. False when not everything could go back.
    /// </summary>
    private async Task<bool> PutBack(string cwd, IReadOnlyList<Entry> entries, CancellationToken ct)
    {
        if (await InIndex(cwd, "HEAD", ct).ConfigureAwait(false) is not { } now) return false;
        List<(string Entry, string Path)> back = [.. entries
            .Where(e => now.TryGetValue(e.Path, out var at) && at.Index == e.Ours && e.Before != e.Ours)
            .Select(e => (e.Before ?? now[e.Path].Commit, e.Path))];
        var room = back.RemoveAll(b => PushesOut(now, b.Path, b.Entry)) == 0;
        return (back.Count == 0 || (await SetIndex(cwd, back, ct).ConfigureAwait(false)).ExitCode == 0) && room;
    }

    /// <summary>git drops what is staged in a folder, without a word, when a file of that name is written to the index, and the reverse.</summary>
    private static bool PushesOut(Dictionary<string, (string Commit, string Index)> staged, string path, string entry) =>
        !entry.StartsWith('0') && staged.Any(s => !s.Value.Index.StartsWith('0') && Crosses(s.Key, path));

    private static bool Crosses(string one, string other) =>
        one.StartsWith(other + "/", StringComparison.Ordinal) || other.StartsWith(one + "/", StringComparison.Ordinal);

    /// <summary>
    /// What is staged: for each path that <paramref name="commit"/> has otherwise, the entry of both. A file that is only
    /// announced (<c>git add -N</c>) is not staged. Null when git cannot say.
    /// </summary>
    private async Task<Dictionary<string, (string Commit, string Index)>?> InIndex(string cwd, string commit, CancellationToken ct)
    {
        var diff = await RunGitAsync(["diff-index", "--cached", "-z", "--raw", "--no-abbrev", "--no-renames", "--ita-invisible-in-index", commit, "--"], cwd, ct).ConfigureAwait(false);
        return diff.ExitCode != 0 || diff.StdoutTruncated ? null
            : Entries(diff.Stdout).ToDictionary(d => d.Path, d => (d.Old, d.New), StringComparer.Ordinal);
    }

    /// <summary>
    /// The files among <paramref name="changes"/> that git has to write on the way to <paramref name="tip"/>, and that would not come back from
    /// <paramref name="onTop"/> as they are on disk: a filter left something out, and disk is the only place that has it. Line ends do not
    /// count. Null when git cannot say.
    /// </summary>
    private async Task<List<string>?> FilteredOut(
        string cwd, string onTop, string tip, List<(string Old, string New, string Path)> changes, CancellationToken ct)
    {
        if (await Differ(cwd, onTop, tip, ct).ConfigureAwait(false) is not { } differ) return null;
        var written = differ.Select(d => d.Path).ToHashSet(StringComparer.Ordinal);
        string[] files = [.. changes.Where(c => c.New.StartsWith("100", StringComparison.Ordinal) && written.Contains(c.Path)).Select(c => c.Path)];
        if (files.Length == 0) return [];
        var folder = Directory.CreateTempSubdirectory("beagle-history-");
        try
        {
            var own = new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_INDEX_FILE"] = Path.Combine(folder.FullName, "index") };
            var there = Path.Combine(folder.FullName, "files");
            if ((await RunGitAsync(["read-tree", onTop], cwd, own, ct).ConfigureAwait(false)).ExitCode != 0
                || (await RunGitAsync(["checkout-index", "-q", "-z", "--stdin", $"--prefix={there.Replace('\\', '/')}/"], cwd,
                    string.Concat(files.Select(f => f + "\0")), own, ct).ConfigureAwait(false)).ExitCode != 0) return null;
            return [.. files.Where(f => File.Exists(Path.Combine(cwd, f)) && !SameText(Path.Combine(cwd, f), Path.Combine(there, f)))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            try { folder.Delete(recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The same bytes, where a line can end in CR LF in one and in LF in the other.</summary>
    private static bool SameText(string one, string other)
    {
        using var a = new BufferedStream(File.OpenRead(one), 1 << 16);
        using var b = new BufferedStream(File.OpenRead(other), 1 << 16);
        // A CR that was read too far is kept: what follows it decides.
        static int Next(Stream s, ref int ahead)
        {
            var at = ahead >= -1 ? ahead : s.ReadByte();
            ahead = -2;
            if (at != '\r') return at;
            var after = s.ReadByte();
            if (after == '\n') return after;
            ahead = after;
            return at;
        }
        var (aheadA, aheadB) = (-2, -2);
        while (true)
        {
            var (x, y) = (Next(a, ref aheadA), Next(b, ref aheadB));
            if (x != y) return false;
            if (x < 0) return true;
        }
    }

    /// <summary>What <c>update-index --index-info</c> takes for each path that differs, for the one commit and the other.</summary>
    private async Task<List<(string Old, string New, string Path)>?> Between(string cwd, string from, string to, CancellationToken ct)
    {
        var diff = await RunGitAsync(["diff-tree", "-r", "-z", "--raw", "--no-abbrev", "--no-renames", from, to], cwd, ct).ConfigureAwait(false);
        if (diff.ExitCode != 0 || diff.StdoutTruncated) return null;
        return [.. Entries(diff.Stdout)];
    }

    /// <summary>git's raw list of differences: ":&lt;mode&gt; &lt;mode&gt; &lt;hash&gt; &lt;hash&gt; &lt;letter&gt;", and then the path.</summary>
    private static IEnumerable<(string Old, string New, string Path)> Entries(string raw) =>
        raw.Split('\0', StringSplitOptions.RemoveEmptyEntries).Chunk(2)
            .Select(d => (Is: d[0][1..].Split(' '), Path: d[1])).Select(d => ($"{d.Is[0]} {d.Is[2]}", $"{d.Is[1]} {d.Is[3]}", d.Path));

    private Task<GitCommandResult> SetIndex(string cwd, IEnumerable<(string Entry, string Path)> entries, CancellationToken ct) =>
        RunGitAsync(["update-index", "-z", "--add", "--index-info"], cwd, string.Concat(entries
            .Select(e => $"{(e.Entry.StartsWith('0') ? "0" + e.Entry[e.Entry.IndexOf(' ')..] : e.Entry)}\t{e.Path}\0")), ct);

    private async Task<string?> MakeOnTop(string cwd, HistoryPreview p, string files, string objects, CancellationToken ct)
    {
        var dropped = p.Rows.Where(r => r.Outcome == HistoryRowOutcome.Dropped).Select(r => r.Hash).ToHashSet(StringComparer.Ordinal);
        string[] names = [.. p.OpenFiles.Where(f => f.Into is not null && f.Problem is null && !dropped.Contains(f.Into)).Select(f => f.Path[(f.Path.LastIndexOf('/') + 1)..])];
        var title = names.Length == 1 ? "Not committed: " + new string([.. names[0].Where(c => !char.IsControl(c)).Take(50)])
            : string.Create(CultureInfo.InvariantCulture, $"Not committed: {names.Length} files");
        var made = await RunGitAsync(["-c", "i18n.commitEncoding=UTF-8", "commit-tree", "--no-gpg-sign", "-p", p.Head!, "-F", "-", files], cwd,
            title + "\n\nBeagleTerm keeps these changes here, so that going back brings them back uncommitted.\n\n" + OnTopMark + "\n",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_OBJECT_DIRECTORY"] = objects }, ct).ConfigureAwait(false);
        return made.ExitCode == 0 ? made.Stdout.Trim() : null;
    }

    /// <summary>The commit below when <paramref name="commit"/> is one that only holds changed files, else null.</summary>
    private async Task<string?> UnderOnTop(string cwd, string commit, CancellationToken ct)
    {
        var log = await RunGitAsync(["log", "-1", "--no-show-signature", "--format=%P%n%B", commit, "--"], cwd, ct).ConfigureAwait(false);
        return log.ExitCode == 0 && log.Stdout.TrimEnd().Split('\n') is [{ Length: >= 40 } under, .., OnTopMark] && !under.Contains(' ') ? under : null;
    }

    /// <summary>
    /// The branch from <paramref name="from"/> to <paramref name="to"/>, whose commits are in the repository, with a
    /// restore point for the old ones. It is not stopped halfway, so a lost connection leaves no ref of ours behind.
    /// </summary>
    /// <param name="known">A commit that was there all along, so what it is made of need not be looked at.</param>
    private async Task<HistoryApplied> Move(
        string cwd, string name, string from, string to, bool changesFiles, IReadOnlyList<HistoryStackMoved> others, string? known = null)
    {
        var id = _time.GetUtcNow().ToString(IdTime, CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        Running[id] = true;
        try
        {
            return await Move(cwd, id, name, from, to, changesFiles, others, known).ConfigureAwait(false);
        }
        finally
        {
            Running.TryRemove(id, out _);
        }
    }

    private async Task<HistoryApplied> Move(
        string cwd, string id, string name, string from, string to, bool changesFiles, IReadOnlyList<HistoryStackMoved> others, string? known)
    {
        var ct = CancellationToken.None;
        var branch = "refs/heads/" + name;
        var applying = ApplyingRefs + id;
        var restore = $"{RestoreRefs}{id}/heads/{name}";

        string Saved(HistoryStackMoved b) => $"{RestoreRefs}{id}/heads/{b.Name}";
        string Going(HistoryStackMoved b) => $"{StackRefs}{id}/heads/{b.Name}";
        // Where another branch may only go while its restore point is there, from where the user saw it.
        string[] Along(HistoryStackMoved b) => [$"verify {Saved(b)} {b.Before}", $"update refs/heads/{b.Name} {b.After} {b.Before}"];
        // Moving a branch that is open, here or in another worktree, would make its next commit there undo the new version.
        async Task<List<string>> NotFree()
        {
            if (others.Count == 0) return [];
            var there = await _preview.OtherBranches(cwd, name, ct).ConfigureAwait(false);
            return [.. others.Where(b => !there.Any(t => t.Name == b.Name && t.Hash == b.Before && !t.Elsewhere)).Select(b => b.Name)];
        }
        async Task Release()
        {
            await Refs(cwd, ct, $"delete {applying} {to}").ConfigureAwait(false);
            foreach (var b in others) await Refs(cwd, ct, $"delete {Going(b)} {b.After}").ConfigureAwait(false);
        }
        async Task<List<string>> Others(Func<HistoryStackMoved, string?, Task<bool>> which)
        {
            var found = new List<string>();
            foreach (var b in others)
                if (await which(b, await RefAt(cwd, "refs/heads/" + b.Name, ct).ConfigureAwait(false)).ConfigureAwait(false)) found.Add(b.Name);
            return found;
        }
        async Task<bool> Went(HistoryStackMoved b, string? now) => now is not null && await Moved(cwd, now, b.Before, b.After, ct).ConfigureAwait(false);

        async Task<HistoryApplied> Undo(string reason)
        {
            // Together, because a move takes the first one away: when that is gone the restore points are not ours to remove.
            if (!await Refs(cwd, ct, [$"delete {applying} {to}", $"delete {restore} {from}",
                    .. others.SelectMany(b => new[] { $"delete {Going(b)} {b.After}", $"delete {Saved(b)} {b.Before}" })]).ConfigureAwait(false))
                await Release().ConfigureAwait(false);
            return Refused(reason) with { Branch = name };
        }

        var ignoresCase = (await RunGitAsync(["config", "--type=bool", "core.ignorecase"], cwd, ct).ConfigureAwait(false)).Stdout.Trim() == "true";
        if (ignoresCase && (await _preview.OtherBranches(cwd, name, ct).ConfigureAwait(false)).Find(b => SameOnDisk(b.Name, name)) is { } twin)
            return Refused(HistoryApplyRefusal.BranchCase) with { Branch = name, Message = twin.Name };

        if (!await Refs(cwd, ct, $"create {applying} {to}").ConfigureAwait(false)
            || !await AllThere(cwd, to, [from, known ?? from], ct).ConfigureAwait(false))
            return await Undo(HistoryPreviewRefusal.Failed).ConfigureAwait(false);
        await Reached("held", to).ConfigureAwait(false);

        if (!await Refs(cwd, ct, [$"create {restore} {from}",
                .. others.SelectMany(b => new[] { $"create {Going(b)} {b.After}", $"create {Saved(b)} {b.Before}" })]).ConfigureAwait(false))
            return await Undo(HistoryPreviewRefusal.Failed).ConfigureAwait(false);
        await Reached("saved", to).ConfigureAwait(false);

        if (await _preview.OperationInProgress(cwd, ct).ConfigureAwait(false))
            return await Undo(HistoryPreviewRefusal.InProgress).ConfigureAwait(false);
        var done = new HistoryApplied { Branch = name, Before = from, After = to, RestorePoint = restore, Stack = others };
        if (changesFiles)
        {
            if (await Differ(cwd, from, to, ct).ConfigureAwait(false) is not { } differ
                || await Uncommitted(cwd, differ, ct).ConfigureAwait(false) is not { } mine)
                return await Undo(HistoryPreviewRefusal.Failed).ConfigureAwait(false);
            string[] gone = [.. differ.Where(d => d.Old == Submodule && d.New != Submodule).Select(d => d.Path)];
            if (gone.Length > 0)
                return await Undo(HistoryApplyRefusal.SubmoduleGoes).ConfigureAwait(false) with { Message = string.Join('\n', gone.Take(MaxNamed)) };
            // To git a deleted file is not in the way.
            string[] back = [.. mine.Where(m => m[1] == 'D').Select(m => m[3..]).Where(p => differ.Any(d => d.Path == p && d.New != Nothing))];
            if (back.Length > 0)
                return await Undo(HistoryApplyRefusal.BringsBack).ConfigureAwait(false) with { Message = string.Join('\n', back.Take(MaxNamed)) };
            if (OperatingSystem.IsWindows() && await TooLong(cwd, differ, ct).ConfigureAwait(false) is { Length: > 0 } tooLong)
                return await Undo(HistoryApplyRefusal.PathTooLong).ConfigureAwait(false) with { Message = string.Join('\n', tooLong.Take(MaxNamed)) };
            // A Mac also takes é in one character and in two for the same, on a disk that tells case apart too.
            if (ignoresCase || OperatingSystem.IsMacOS())
            {
                var disk = ignoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                Task<string[]?> In(string commit) => Names(cwd, ct, "ls-tree", "-r", "-z", "--name-only", "--full-tree", commit);
                if (await In(from).ConfigureAwait(false) is not { } old || await In(to).ConfigureAwait(false) is not { } @new
                    || await Names(cwd, ct, "ls-files", "-z").ConfigureAwait(false) is not { } index)
                    return await Undo(HistoryPreviewRefusal.Failed).ConfigureAwait(false);
                // git writes over a new file of the user that is staged under such a name: it is in no commit.
                string[] added = [.. index.Distinct().Except(old)];
                if (CaseClashes([.. old, .. added], differ.Where(d => d.Old != Nothing).Select(d => d.Path), disk)
                    .Union(CaseClashes([.. @new.Union(added)], differ.Where(d => d.New != Nothing).Select(d => d.Path), disk))
                    .Take(MaxNamed).ToList() is { Count: > 0 } clash)
                    return await Undo(HistoryApplyRefusal.CaseClash).ConfigureAwait(false) with { Message = string.Join('\n', clash) };
            }
            var (before, staged) = (OnDisk(cwd, differ), await Staged(cwd, from, ct).ConfigureAwait(false));
            if (staged is null) return await Undo(HistoryPreviewRefusal.Failed).ConfigureAwait(false);
            if (await NotFree().ConfigureAwait(false) is { Count: > 0 } taken)
                return await Undo(HistoryApplyRefusal.StackChanged).ConfigureAwait(false) with { Message = Named(taken) };
            // checkout -B takes HEAD to this branch from wherever it is, so look as late as possible.
            if (await _preview.BranchHere(cwd, ct).ConfigureAwait(false) != name || await RefAt(cwd, branch, ct).ConfigureAwait(false) != from)
                return await Undo(HistoryApplyRefusal.BranchMoved).ConfigureAwait(false);
            var git = await RunGitAsync(["checkout", "-q", "--no-overwrite-ignore", "--no-recurse-submodules", "-B", name, to, "--"], cwd, ct).ConfigureAwait(false);
            await Reached("changed", to).ConfigureAwait(false);
            // Where the branch is decides, not the exit code: that can be the one of the user's post-checkout hook.
            var at = await RefAt(cwd, branch, ct).ConfigureAwait(false);
            if (at is not null && !await Moved(cwd, at, from, to, ct).ConfigureAwait(false))
            {
                // git's status would not do: it says nothing of ignored files.
                return before.SequenceEqual(OnDisk(cwd, differ)) && staged == await Staged(cwd, from, ct).ConfigureAwait(false)
                    ? await Undo(at == from ? HistoryApplyRefusal.GitRefused : HistoryApplyRefusal.BranchMoved).ConfigureAwait(false) with { Message = Said(git) }
                    : Refused(HistoryApplyRefusal.StoppedHalfway) with { Branch = name, RestorePoint = restore, Message = Said(git) };
            }
            // git moves the branch and reports success even when it could not write a file.
            var unwritten = await Uncommitted(cwd, differ, ct).ConfigureAwait(false);
            done = done with { NotChecked = unwritten is null };
            string[] wrong = [.. (unwritten ?? []).Select(w => w[3..])
                .Union(differ.Where(d => d.New == Nothing && IsLeft(cwd, d, differ.Where(o => o.New != Nothing))).Select(d => d.Path))];
            if (wrong.Length > 0) done = done with { NotWritten = [.. wrong.Take(MaxNamed)], Message = Said(git) };
            done = done with { LeftOut = await LeftOut(cwd, branch, from, to, ct).ConfigureAwait(false) };
            // Each on its own, so that one that cannot move holds up no other.
            var opened = await NotFree().ConfigureAwait(false);
            foreach (var b in others.Where(b => !opened.Contains(b.Name))) await Refs(cwd, ct, Along(b)).ConfigureAwait(false);
        }
        else if (await NotFree().ConfigureAwait(false) is { Count: > 0 } taken)
            return await Undo(HistoryApplyRefusal.StackChanged).ConfigureAwait(false) with { Message = Named(taken) };
        else if (await Refs(cwd, ct, [$"verify {restore} {from}", $"delete {applying} {to}", $"update {branch} {to} {from}",
                     .. others.SelectMany(b => Along(b).Append($"delete {Going(b)} {b.After}"))]).ConfigureAwait(false))
            return done;

        // git can be killed after it moved the branch, and another terminal can have committed since: the branch says it.
        var now = await RefAt(cwd, branch, ct).ConfigureAwait(false);
        if (now is not null && await Moved(cwd, now, from, to, ct).ConfigureAwait(false))
        {
            var stayed = await Others(async (b, at) => !await Went(b, at).ConfigureAwait(false)).ConfigureAwait(false);
            await Release().ConfigureAwait(false);
            return done with { NotMoved = stayed, Stack = [.. others.Where(b => !stayed.Contains(b.Name))] };
        }
        // The refs stay, so that the note about it does (UnfinishedAsync).
        if (await Others(Went).ConfigureAwait(false) is { Count: > 0 } alone)
            return Refused(HistoryApplyRefusal.StackHalfway) with { Branch = name, RestorePoint = restore, Message = Named(alone) };
        if (now == from)
            return await Others((b, at) => Task.FromResult(at != b.Before)).ConfigureAwait(false) is { Count: > 0 } theirs
                ? await Undo(HistoryApplyRefusal.StackChanged).ConfigureAwait(false) with { Message = Named(theirs) }
                : await Undo(HistoryPreviewRefusal.Failed).ConfigureAwait(false);
        if (now is not null && await Contains(cwd, now, from, ct).ConfigureAwait(false)) return await Undo(HistoryApplyRefusal.BranchMoved).ConfigureAwait(false);
        await Release().ConfigureAwait(false);
        return Refused(HistoryApplyRefusal.OutcomeUnknown) with { Branch = name, RestorePoint = restore };
    }

    private static string Named(IEnumerable<string> branches) => string.Join('\n', branches.Take(MaxNamed));

    private const string Submodule = "160000";
    private const string Nothing = "000000";

    /// <summary>A path that differs between two versions, with git's mode for it in each.</summary>
    private sealed record Difference(string Path, string Old, string New);

    internal static string Said(GitCommandResult git) =>
        git.Stderr.Trim() is { Length: > MaxMessage } all ? all[..MaxMessage] + "…" : git.Stderr.Trim();

    private async Task<List<Difference>?> Differ(string cwd, string from, string to, CancellationToken ct)
    {
        var diff = await RunGitAsync(["diff-tree", "-r", "-z", "--raw", "--no-renames", from, to], cwd, ct).ConfigureAwait(false);
        if (diff.ExitCode != 0 || diff.StdoutTruncated) return null;
        return [.. diff.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Chunk(2)
            .Select(d => new Difference(d[1], d[0][1..7], d[0][8..14]))];
    }

    /// <summary>Those of these paths where a tracked file is not as the branch has it, each with git's two letters for it. Null when git cannot say.</summary>
    private async Task<List<string>?> Uncommitted(string cwd, List<Difference> differ, CancellationToken ct)
    {
        var status = await RunGitAsync(
            ["--no-optional-locks", "status", "--porcelain=v1", "-z", "--no-renames", "--untracked-files=no", "--ignore-submodules=dirty"], cwd, ct).ConfigureAwait(false);
        if (status.ExitCode != 0 || status.StdoutTruncated) return null;
        var paths = differ.Select(d => d.Path).ToHashSet(StringComparer.Ordinal);
        return [.. status.Stdout.Split('\0').Where(l => l.Length > 3 && paths.Contains(l[3..]))];
    }

    /// <summary>How the index differs from <paramref name="commit"/>, to compare. Null when git cannot say.</summary>
    private async Task<string?> Staged(string cwd, string commit, CancellationToken ct) =>
        await RunGitAsync(["diff-index", "--cached", "-z", "--no-renames", commit, "--"], cwd, ct).ConfigureAwait(false)
            is { ExitCode: 0, StdoutTruncated: false } index ? index.Stdout : null;

    /// <summary>What tells whether git has written any of these paths, one entry for each: null where there is no file.</summary>
    private static List<string?> OnDisk(string top, List<Difference> differ) => [.. differ.Select(d => FileAt(top, d.Path))];

    /// <summary>
    /// The paths that git for Windows does not write without <c>core.longpaths</c>. It takes 259 characters for a file, and
    /// Windows takes 247 for a new folder.
    /// </summary>
    private async Task<string[]> TooLong(string top, List<Difference> differ, CancellationToken ct)
    {
        string[] found = [.. differ.Where(d => d.New != Nothing).Select(d => d.Path).Where(p => Path.GetFullPath(Path.Combine(top, p)) is var full
            && (full.Length > 259 || Path.GetDirectoryName(full) is { Length: > 247 } folder && !Directory.Exists(folder)))];
        return found.Length == 0 || (await RunGitAsync(["config", "--type=bool", "core.longpaths"], top, ct).ConfigureAwait(false)).Stdout.Trim() == "true" ? [] : found;
    }

    /// <summary>
    /// Whether there is a file that this version does not have. Not when it is one of <paramref name="others"/>, which it
    /// does have: <c>Readme</c> finds <c>README</c> on most disks of Windows and macOS, and on theirs under WSL.
    /// </summary>
    private static bool IsLeft(string top, Difference file, IEnumerable<Difference> others) =>
        FileAt(top, file.Path) is { } there
        && !others.Any(o => SameOnDisk(o.Path, file.Path) && FileAt(top, o.Path) == there);

    /// <summary>One name to a disk that ignores case, as those of Windows and macOS do.</summary>
    private static bool SameOnDisk(string one, string other) => string.Equals(one.Normalize(), other.Normalize(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The names git lists, or null when it cannot list them all.</summary>
    private async Task<string[]?> Names(string top, CancellationToken ct, params string[] args)
    {
        var list = await RunGitAsync(args, top, ct).ConfigureAwait(false);
        return list.ExitCode != 0 || list.StdoutTruncated ? null : list.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Those of <paramref name="paths"/> that such a disk takes for another file or folder of <paramref name="all"/>. git
    /// would write the one over the other, or delete both, and call it done.
    /// </summary>
    private static List<string> CaseClashes(string[] all, IEnumerable<string> paths, StringComparer disk)
    {
        var files = new Dictionary<string, int>(disk);
        var folders = new HashSet<string>(disk);
        static IEnumerable<string> Above(string path)
        {
            for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1)) yield return path[..slash];
        }
        foreach (var path in all.Select(p => p.Normalize()))
        {
            files[path] = files.GetValueOrDefault(path) + 1;
            foreach (var folder in Above(path))
                if (!folders.Add(folder)) break;
        }
        return [.. paths.Where(p => p.Normalize() is var path && (files.GetValueOrDefault(path) > 1 || folders.Contains(path) || Above(path).Any(files.ContainsKey)))];
    }

    private static string? FileAt(string top, string path)
    {
        // Through a folder that is a link it is another file.
        for (var slash = path.IndexOf('/'); slash > 0; slash = path.IndexOf('/', slash + 1))
            if (new DirectoryInfo(Path.Combine(top, path[..slash])).LinkTarget is not null) return null;
        var file = new FileInfo(Path.Combine(top, path));
        return file.LinkTarget is { } target ? "-> " + target : file.Exists ? $"{file.Length} {file.LastWriteTimeUtc.Ticks}" : null;
    }

    /// <summary>What the branch was on just before it went to <paramref name="to"/>, when that was not <paramref name="from"/>.</summary>
    private async Task<string?> LeftOut(string cwd, string branch, string from, string to, CancellationToken ct)
    {
        var log = await RunGitAsync(["log", "-g", "-n", "20", "--format=%H", branch, "--"], cwd, ct).ConfigureAwait(false);
        var tips = log.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var at = Array.IndexOf(tips, to);
        // One that is part of what the user saw is not left out: somebody only moved the branch back.
        return at >= 0 && at + 1 < tips.Length && !await Contains(cwd, from, tips[at + 1], ct).ConfigureAwait(false) ? tips[at + 1] : null;
    }

    /// <summary>
    /// One that was cut off on the branch this folder is on, for as long as its files are not as the branch has them; after
    /// that the stash the user was told to make, for as long as it is there.
    /// </summary>
    /// <remarks>Once the files are in order the first part is over: the same files edited later are the user's own work.</remarks>
    public async Task<HistoryUnfinished?> UnfinishedAsync(string cwd, CancellationToken ct = default)
    {
        if (await _preview.BranchHere(cwd, ct).ConfigureAwait(false) is not { } name) return null;
        cwd = await TopOf(cwd, ct).ConfigureAwait(false);
        var stashes = await Stashes(cwd, ct).ConfigureAwait(false);
        var refs = await RunGitAsync(["for-each-ref", "--format=%(objectname) %(refname)", ApplyingRefs], cwd, ct).ConfigureAwait(false);
        foreach (var left in refs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            if (left.Split(' ', 2) is not [var to, var applying]) continue;
            var id = applying[ApplyingRefs.Length..];
            var restore = $"{RestoreRefs}{id}/heads/{name}";
            if (Running.ContainsKey(id)
                // It was about another branch, and this one was to move along.
                || await RefAt(cwd, $"{StackRefs}{id}/heads/{name}", ct).ConfigureAwait(false) is not null
                || await RefAt(cwd, restore, ct).ConfigureAwait(false) is not { } from
                || await RefAt(cwd, "refs/heads/" + name, ct).ConfigureAwait(false) is not { } now) continue;
            var moved = await Moved(cwd, now, from, to, ct).ConfigureAwait(false);
            if (await Halfway(cwd, id, moved, ct).ConfigureAwait(false) is { Count: > 0 } halfway)
                return new HistoryUnfinished(name, restore, 0, [], StashPrefix + id, null) { Stack = halfway, BranchMoved = moved };
            if (!moved && await Contains(cwd, now, from, ct).ConfigureAwait(false))
            {
                // From where the branch is now: what the user has committed since is in order.
                if (await Differ(cwd, now, to, ct).ConfigureAwait(false) is not { Count: > 0 } differ
                    || await Uncommitted(cwd, differ, ct).ConfigureAwait(false) is not { } changed) continue;
                // A file that only the new version has is no tracked one here, and can be ignored.
                string[] files = [.. changed.Select(c => c[3..]).Union(differ.Where(d => d.Old == Nothing && IsLeft(cwd, d, differ.Where(o => o.Old != Nothing))).Select(d => d.Path))];
                if (files.Length > 0)
                    return new HistoryUnfinished(name, restore, files.Length, [.. files.Take(MaxNamed)], StashPrefix + id, stashes.GetValueOrDefault(id));
            }
            // From here on a changed file is the user's own. Not the restore point: another session server can be at work on
            // this one, which does not need these refs to finish.
            await Refs(cwd, ct, $"delete {applying} {to}").ConfigureAwait(false);
            // These say which branch the note about the stash is not about.
            if (stashes.ContainsKey(id)) continue;
            foreach (var (_, going, at) in await StackOf(cwd, id, ct).ConfigureAwait(false))
                await Refs(cwd, ct, $"delete {going} {at}").ConfigureAwait(false);
        }
        if (await RefAt(cwd, "refs/heads/" + name, ct).ConfigureAwait(false) is { } top && !Running.ContainsKey(top)
            && await UnderOnTop(cwd, top, ct).ConfigureAwait(false) is not null)
            return new HistoryUnfinished(name, "", 0, [], "", null) { OnTop = top };
        foreach (var (id, stash) in stashes)
        {
            var restore = $"{RestoreRefs}{id}/heads/{name}";
            if (await RefAt(cwd, restore, ct).ConfigureAwait(false) is not null
                && await RefAt(cwd, $"{StackRefs}{id}/heads/{name}", ct).ConfigureAwait(false) is null)
                return new HistoryUnfinished(name, restore, 0, [], StashPrefix + id, stash);
        }
        return null;
    }

    /// <summary>The branches of a stack that were left behind, or that went alone. After a day the user knows, or it is meant.</summary>
    private async Task<List<string>> Halfway(string cwd, string id, bool moved, CancellationToken ct)
    {
        var halfway = new List<string>();
        if (MadeAt(id) is not { } made || _time.GetUtcNow() - made >= LeftBehindAfter) return halfway;
        foreach (var (branch, _, to) in await StackOf(cwd, id, ct).ConfigureAwait(false))
        {
            if (await RefAt(cwd, $"{RestoreRefs}{id}/heads/{branch}", ct).ConfigureAwait(false) is not { } from
                || await RefAt(cwd, "refs/heads/" + branch, ct).ConfigureAwait(false) is not { } now) continue;
            if (moved ? now == from : await Moved(cwd, now, from, to, ct).ConfigureAwait(false)) halfway.Add(branch);
        }
        return halfway;
    }

    /// <summary>The other branches of an Apply that has not ended, each with our ref for it and where it was to go.</summary>
    private async Task<List<(string Branch, string Ref, string To)>> StackOf(string cwd, string id, CancellationToken ct)
    {
        var heads = $"{StackRefs}{id}/heads/";
        var refs = await RunGitAsync(["for-each-ref", "--format=%(objectname) %(refname)", heads], cwd, ct).ConfigureAwait(false);
        return [.. refs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ', 2))
            .Where(l => l.Length == 2).Select(l => (l[1][heads.Length..], l[1], l[0]))];
    }

    private const string StashPrefix = "beagle-";
    /// <summary>The last line of the commit that holds changed files for the time of an Apply.</summary>
    internal const string OnTopMark = "Beagle-Not-Committed: yes";

    /// <summary>The stashes named after a restore point: its id, and the commit of the newest one.</summary>
    private async Task<Dictionary<string, string>> Stashes(string cwd, CancellationToken ct)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        var list = await RunGitAsync(["stash", "list", "--format=%H %gs"], cwd, ct).ConfigureAwait(false);
        foreach (var line in list.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line[(line.LastIndexOf(' ') + 1)..] is var called && called.StartsWith(StashPrefix, StringComparison.Ordinal)
                && MadeAt(called[StashPrefix.Length..]) is not null)
                found.TryAdd(called[StashPrefix.Length..], line.Split(' ')[0]);
        return found;
    }

    /// <summary>The top folder of the worktree. A folder further down can be one that the new version does not have.</summary>
    private async Task<string> TopOf(string cwd, CancellationToken ct) =>
        (await RunGitAsync(["rev-parse", "--show-toplevel"], cwd, ct).ConfigureAwait(false)).Stdout.TrimEnd('\n', '\r') is { Length: > 0 } top ? top : cwd;

    /// <summary>Whether a branch at <paramref name="now"/> has been moved, whatever was committed on it since.</summary>
    private async Task<bool> Moved(string cwd, string now, string from, string to, CancellationToken ct) =>
        await Contains(cwd, now, to, ct).ConfigureAwait(false)
        // One of the two can contain the other, when only commits without a change were left out, or on the way back.
        && (!await Contains(cwd, now, from, ct).ConfigureAwait(false) || await Contains(cwd, to, from, ct).ConfigureAwait(false));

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

    private async Task<bool> SameFiles(string cwd, string head, string tip, string? objects, CancellationToken ct)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (objects is not null) environment["GIT_OBJECT_DIRECTORY"] = objects;
        var trees = await RunGitAsync(["rev-parse", head + "^{tree}", tip + "^{tree}"], cwd, environment, ct).ConfigureAwait(false);
        return trees.ExitCode == 0 && trees.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries) is [var before, var after] && before == after;
    }

    /// <summary>Copies the new commits and what they are made of into the repository, as one pack that git writes and renames.</summary>
    private async Task<bool> Store(string cwd, HistoryPreview p, string tip, string? onTop, string objects, CancellationToken ct)
    {
        var target = await RunGitAsync(["rev-parse", "--path-format=absolute", "--git-path", "objects/pack/pack"], cwd, ct).ConfigureAwait(false);
        if (target.ExitCode != 0) return false;
        // Quoted, or git would split the folder at the character that separates paths.
        var also = "\"" + objects.Replace('\\', '/').Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
        var packed = await RunGitAsync(["pack-objects", "--revs", "--quiet", target.Stdout.Trim()], cwd,
            $"{tip}\n{(onTop is null ? "" : onTop + "\n")}^{p.Head}\n^{p.OntoHash}\n",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = also }, ct).ConfigureAwait(false);
        return packed.ExitCode == 0;
    }

    /// <summary>Reads every new object's name, so one that <c>git gc</c> took before our ref held it is noticed.</summary>
    private async Task<bool> AllThere(string cwd, string tip, string[] known, CancellationToken ct) =>
        (await RunGitAsync(["rev-list", "--objects", "--quiet", tip, .. known.Select(k => "^" + k)], cwd, ct).ConfigureAwait(false)).ExitCode == 0;

    private async Task<bool> OpenElsewhere(string cwd, string branch, CancellationToken ct)
    {
        var here = "refs/heads/" + await _preview.BranchHere(cwd, ct).ConfigureAwait(false) == branch;
        var list = await RunGitAsync(["worktree", "list", "--porcelain"], cwd, ct).ConfigureAwait(false);
        return list.Stdout.Split('\n').Count(l => l.TrimEnd('\r') == "branch " + branch) > (here ? 1 : 0);
    }

    /// <summary>
    /// The refs of an Apply that died. The restore point goes only with the other one, and only while the branch is
    /// where it was: git killed halfway can have moved the branch and left both. One whose files are still mixed stays.
    /// </summary>
    internal async Task RemoveLeftBehind(string cwd, CancellationToken ct)
    {
        var refs = await RunGitAsync(["for-each-ref", "--format=%(objectname) %(refname)", ApplyingRefs, StackRefs, RestoreRefs], cwd, ct).ConfigureAwait(false);
        var unfinished = (await UnfinishedAsync(cwd, ct).ConfigureAwait(false))?.RestorePoint;
        var all = refs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ', 2)).Where(l => l.Length == 2).ToList();
        foreach (var left in all.Where(r => r[1].StartsWith(ApplyingRefs, StringComparison.Ordinal)))
        {
            var id = left[1][ApplyingRefs.Length..];
            if (MadeAt(id) is not { } made || _time.GetUtcNow() - made < LeftBehindAfter) continue;
            string[] delete = [$"delete {left[1]} {left[0]}",
                .. all.Where(r => r[1].StartsWith($"{StackRefs}{id}/", StringComparison.Ordinal)).Select(r => $"delete {r[1]} {r[0]}")];
            var saved = $"{RestoreRefs}{id}/";
            if (unfinished?.StartsWith(saved, StringComparison.Ordinal) == true) continue;
            // It may be unfinished where the user's own branch is open; the others only move along.
            var open = false;
            foreach (var point in all.Where(r => r[1].StartsWith(saved, StringComparison.Ordinal)
                && !all.Any(s => s[1] == $"{StackRefs}{id}/{r[1][saved.Length..]}")))
                open |= await OpenElsewhere(cwd, "refs/" + point[1][saved.Length..], ct).ConfigureAwait(false);
            if (open) continue;
            string[] both = [.. all.Where(r => r[1].StartsWith(saved, StringComparison.Ordinal))
                .SelectMany(r => new[] { $"verify refs/{r[1][saved.Length..]} {r[0]}", $"delete {r[1]} {r[0]}" })];
            if (!await Refs(cwd, ct, [.. delete, .. both]).ConfigureAwait(false)) await Refs(cwd, ct, delete).ConfigureAwait(false);
        }
        // Kept for a note about a stash (UnfinishedAsync), until that is gone.
        var stashes = await Stashes(cwd, ct).ConfigureAwait(false);
        foreach (var left in all.Where(r => r[1].StartsWith(StackRefs, StringComparison.Ordinal)))
        {
            var id = left[1][StackRefs.Length..].Split('/')[0];
            if (MadeAt(id) is { } made && _time.GetUtcNow() - made >= LeftBehindAfter && !stashes.ContainsKey(id)
                && !all.Any(r => r[1] == ApplyingRefs + id))
                await Refs(cwd, ct, $"delete {left[1]} {left[0]}").ConfigureAwait(false);
        }
    }

    /// <summary>All of <paramref name="changes"/> or none. A line may hold only ref names and hashes, which have no spaces.</summary>
    private async Task<bool> Refs(string cwd, CancellationToken ct, params string[] changes) =>
        (await RunGitAsync(["update-ref", "-m", MoveNote, "--stdin"], cwd,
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
        var allowed = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
        // A hook that writes text the way of Windows. git commit takes these line ends out, commit-tree does not.
        return message.Contains('\r') ? allowed : allowed.Replace("\r\n", "\n");
    }

    /// <summary>
    /// As after <c>git rebase</c>: the user's notes go along (<c>notes.rewriteRef</c>) and the hook hears of it. The branch
    /// has moved, so nothing that goes wrong here may look as if Apply had failed.
    /// </summary>
    private async Task PostRewrite(string cwd, List<(string Old, string New)> rewritten)
    {
        var ct = CancellationToken.None;
        // For a commit that was split git names the last one made of it.
        var pairs = string.Concat(rewritten.GroupBy(r => HistorySplit.CommitOf(r.Old), StringComparer.Ordinal)
            .Select(g => $"{g.Key} {g.MaxBy(r => HistorySplit.PieceOf(r.Old)).New}\n"));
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
