using System.Security.Cryptography;
using System.Text.Json;
using System.Globalization;
using System.Text.RegularExpressions;
using BeagleTerm.Lifetimes;

namespace BeagleTerm.PowerShell.Git;

/// <summary>What happens to one commit when the branch is replayed.</summary>
public static class HistoryRowOutcome
{
    /// <summary>The commit itself stays: nothing below it changes.</summary>
    public const string Same = "same";
    /// <summary>Replayed without a question.</summary>
    public const string Replayed = "replayed";
    /// <summary>Its change is already in the new base, so git leaves it out.</summary>
    public const string AlreadyThere = "already-there";
    /// <summary>Stops here with a conflict.</summary>
    public const string Conflict = "conflict";
    /// <summary>Comes after a conflict, and its result depends on the answer.</summary>
    public const string Unknown = "unknown";
    /// <summary>
    /// Its files are the ones the branch had at this point: the same commits, all of them, are on the same base again,
    /// so nothing is asked.
    /// </summary>
    public const string Known = "known";
    /// <summary>The user took it out.</summary>
    public const string Dropped = "dropped";
    /// <summary>The user's edits left nothing of it to change, so there is no commit.</summary>
    public const string Empty = "empty";
}

/// <summary>Why there is no preview. The view owns the words.</summary>
public static class HistoryPreviewRefusal
{
    public const string GitTooOld = "git-too-old";
    public const string NoCommits = "no-commits";
    public const string UnknownBase = "unknown-base";
    public const string NothingInCommon = "nothing-in-common";
    public const string InProgress = "in-progress";
    public const string MergeCommits = "merge-commits";
    public const string TooLong = "too-long";
    /// <summary>The draft splits a commit in a way that the commit does not allow, or one that is too large to be read.</summary>
    public const string CannotSplit = "cannot-split";
    public const string Failed = "failed";
}

/// <summary><c>Message</c>: the whole message, title included, without the empty lines at its end.</summary>
public sealed record HistoryPreviewRow(
    string Hash, string Subject, string Message, string Author, string Outcome,
    IReadOnlyList<string> ConflictFiles, IReadOnlyList<string> Branches, bool OnRemote)
{
    /// <summary>What is open in this commit, for the first <see cref="GitHistoryPreviewService.MaxQuestions"/> files.</summary>
    public IReadOnlyList<HistoryQuestion> Questions { get; init; } = [];
    /// <summary>The user's answers that are used in this commit, without their texts.</summary>
    public IReadOnlyList<HistoryAnswer> Answered { get; init; } = [];
}

public sealed record HistoryPreviewFile(string Status, string Path);

/// <summary>
/// A file that is not as the branch has it. <c>Status</c> is git's letter, <c>?</c> for a new file. <c>Into</c>: the commit
/// the draft puts it in. <c>Problem</c> (<see cref="HistoryOpenProblem"/>): why it cannot go into one.
/// </summary>
public sealed record HistoryOpenFile(string Status, string Path, string? Into = null, string? Problem = null)
{
    /// <summary>"&lt;mode&gt; &lt;hash&gt;" of a file that is staged as it is on disk. Its executable bit can be only there.</summary>
    internal string? Staged { get; init; }
    /// <summary>Only these of its changes go into the commit (<see cref="HistoryChosen"/>); null for the whole file.</summary>
    public IReadOnlyList<int>? Parts { get; init; }
    public string? Diff { get; init; }
    /// <summary><see cref="Parts"/> are all the changes it has, so nothing of it stays uncommitted.</summary>
    public bool All { get; init; }
}

public static class HistoryOpenProblem
{
    /// <summary>The staged version is in no commit and not on disk, so it would be lost.</summary>
    public const string StagedInPart = "staged-in-part";
    public const string Conflict = "conflict";
    public const string Submodule = "submodule";
    /// <summary>A file is where a folder was, or the reverse. git's index has room for one of them.</summary>
    public const string FileAndFolder = "file-and-folder";
    /// <summary>Outside a sparse checkout, git takes the file off the disk in its next checkout.</summary>
    public const string OutsideSparse = "outside-sparse";
    /// <summary>git could not read the file, or a filter of the repository failed on it.</summary>
    public const string Unreadable = "unreadable";
    /// <summary>
    /// Some of its changes were chosen for <see cref="HistoryOpenFile.Into"/>, and since then the file or the commit below it has another
    /// text. None of it goes in until the user has chosen again.
    /// </summary>
    public const string SavedAgain = "saved-again";
}

/// <summary>The files of a commit of the result, by git's name for them, and the commits it is made of.</summary>
public sealed record HistoryResultFiles(string Tree, IReadOnlyList<string> From);

/// <summary>
/// The branch before and after a rebase onto <see cref="Onto"/>. <see cref="Files"/> is the difference between
/// the files now and the files after, and null while a conflict leaves that open. It can be there with a conflict in
/// <see cref="Rows"/>: that one does not change how the branch ends.
/// </summary>
public sealed record HistoryPreview
{
    /// <summary>No remote has a branch of this name. False also when it is not known. Not for the window.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NoRemoteCopy { get; init; }
    /// <summary><see cref="Head"/>, when it is known not to be a commit of ours that holds changed files. Not for the window.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? TheirHead { get; init; }
    public string? Refusal { get; init; }
    public string? Branch { get; init; }
    public string? Head { get; init; }
    public string? Onto { get; init; }
    public string? OntoHash { get; init; }
    /// <summary>Where the branch leaves <see cref="Onto"/>: replaying onto it keeps the branch where it is.</summary>
    public string? MergeBase { get; init; }
    /// <summary>Commits on the new base that the branch does not have yet.</summary>
    public int NewOnBase { get; init; }
    public int CommitCount { get; init; }
    public int MergeCount { get; init; }
    /// <summary>The commits as they are now, oldest first.</summary>
    public IReadOnlyList<HistoryPreviewRow> Rows { get; init; } = [];
    /// <summary>The commits as they would be, oldest first, each as the hashes of <see cref="Rows"/> it is made of.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Steps { get; init; } = [];
    /// <summary>The messages the user wrote for some of <see cref="Rows"/>.</summary>
    public IReadOnlyList<HistoryMessage> Messages { get; init; } = [];
    /// <summary>All answers of the draft, also those that fit nothing now.</summary>
    public IReadOnlyList<HistoryAnswer> Answers { get; init; } = [];
    /// <summary>The commits taken apart. <see cref="Rows"/> has their pieces.</summary>
    public IReadOnlyList<HistorySplit> Splits { get; init; } = [];
    /// <summary>This host can split commits.</summary>
    public bool CanSplit => true;
    /// <summary>This host can put some of the changes of a file into a commit. One that cannot would take the whole file.</summary>
    public bool CanPutParts => true;
    /// <summary>Names the remembered answers this result uses, for Apply to use the same ones; null without any.</summary>
    public string? Remembered { get; init; }
    /// <summary>This host remembers answers.</summary>
    public bool CanRemember { get; init; }
    public HistoryDraftState? Draft { get; init; }
    public HistoryProposalOffer? Proposal { get; init; }
    public IReadOnlyList<HistoryPreviewFile>? Files { get; init; }
    public int FileCount { get; init; }
    public int ChangedFiles { get; init; }
    public int UntrackedFiles { get; init; }
    /// <summary>The changed files, those in the draft first; not more than <see cref="GitHistoryPreviewService.MaxFiles"/>.</summary>
    public IReadOnlyList<HistoryOpenFile> OpenFiles { get; init; } = [];
    /// <summary>Names the texts of the changed files this result uses, for Apply to use the same ones; null without any.</summary>
    public string? Uncommitted { get; init; }
    /// <summary>The commits the branch would have, oldest first, also those that stay as they are; null while a conflict leaves them open.</summary>
    public IReadOnlyList<HistoryResultFiles>? ResultCommits { get; init; }
    /// <summary>This host can run a command on each of <see cref="ResultCommits"/>.</summary>
    public bool CanTest { get; init; }
    /// <summary>This host can apply a result (<see cref="GitHistoryApplyService"/>).</summary>
    public bool CanApply { get; init; }
    public HistoryUnfinished? Unfinished { get; init; }
    /// <summary>The other branches on commits that change; null while a conflict leaves that open.</summary>
    public IReadOnlyList<HistoryStackBranch>? Stack { get; init; }
    /// <summary>The copy on a remote, for as long as the draft has no edits: a push takes the branch as it is.</summary>
    public HistoryRemoteCopy? RemoteCopy { get; init; }
}

/// <summary>A commit that does not exist yet. <c>Date</c> is git's raw form; <c>From</c> are the commits it replaces.</summary>
internal sealed record HistoryNewCommit(
    string Tree, string Message, bool Reworded, string Author, string Email, string Date, IReadOnlyList<string> From);

/// <summary>A path that differs between two versions, with git's mode for it in each.</summary>
internal sealed record HistoryDifference(string Path, string Old, string New);

/// <summary>
/// What the branch would become: <see cref="Commits"/>, oldest first, on top of <see cref="Parent"/>. Their trees are
/// in <see cref="Objects"/>, a private folder that goes with the request. <see cref="Uncommitted"/> is the tree the branch has
/// now with the changed files that go into one of the commits, or null when none does.
/// </summary>
internal sealed record HistoryResult(string Objects, string Parent, IReadOnlyList<HistoryNewCommit> Commits, string? Uncommitted = null)
{
    /// <summary>The commits below <see cref="Commits"/> that stay as they are, oldest first. Nothing is made of them.</summary>
    public IReadOnlyList<HistoryTestCommit> Kept { get; init; } = [];

    /// <summary>What the preview has read of the repository, so that an Apply need not ask for it again.</summary>
    internal HistoryPlace? Place { get; init; }
    internal HistoryRefs? Refs { get; init; }
    /// <summary>What git has to change to get from the files of the branch, with the changed ones that go in, to those of the result.</summary>
    internal IReadOnlyList<HistoryDifference> Differences { get; init; } = [];

    /// <summary>
    /// The same for the same commits. The same plan can give others: git's settings, attributes and replace refs have a
    /// say in a merge too.
    /// </summary>
    public string Name { get; } = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Parent, Commits, Uncommitted })));
}

/// <summary>
/// Works out a rebase without doing it. Every commit is merged in git's object store
/// (<c>merge-tree --write-tree</c>), so no branch, index or file is touched, and what git writes goes to
/// a private folder that is deleted afterwards, not into the repository.
/// </summary>
public sealed partial class GitHistoryPreviewService : GitServiceBase
{
    /// <summary>A bound on how long one request can keep a host busy.</summary>
    public const int MaxCommits = 200;
    internal const int MaxFiles = 500;
    /// <summary>In bytes: the diff of a commit that is split is read whole.</summary>
    internal const int MaxSplitDiff = 16 * 1024 * 1024;
    /// <summary>All files a commit changes, before and after: git would write their whole difference before it can be measured.</summary>
    internal const long MaxSplitFiles = 256L * 1024 * 1024;
    /// <summary>All pieces of a draft but the last ones: each takes git a few calls.</summary>
    public const int MaxPieces = 50;
    /// <summary>The changes a draft can choose. Bounded because every version of it keeps its own copy.</summary>
    public const int MaxChoices = 10_000;
    private const int MaxShownChanges = 1024 * 1024;
    internal const int MaxQuestions = 20;
    /// <summary>Longer than this, a file in conflict can only be taken whole from one side.</summary>
    internal const int MaxQuestionText = 256 * 1024;
    /// <summary>For all texts together: they travel with every preview.</summary>
    internal const int MaxQuestionTexts = 1024 * 1024;

    internal static readonly Version MinimumGit = new(2, 38);
    /// <summary>From here <c>merge-tree --merge-base</c> takes plain trees, so nothing has to be committed.</summary>
    private static readonly Version MergesTreesGit = new(2, 45);

    /// <summary>Test seam: answer the way this version would, whichever git is installed.</summary>
    internal Version? AnswerAs { get; init; }
    /// <summary>
    /// The git installed here, once it is one this can use. One that is updated meanwhile can still do all that its older self could.
    /// </summary>
    private static Version? _installed;

    /// <summary>Null when git does not say.</summary>
    internal async Task<Version?> GitVersion(string cwd, CancellationToken ct)
    {
        if ((AnswerAs ?? _installed) is { } known) return known;
        var git = ParseVersion((await Git(cwd, ct, "--version").ConfigureAwait(false)).Stdout);
        if (git >= MinimumGit) _installed = git;
        return git;
    }

    /// <summary>
    /// <c>GIT_OPTIONAL_LOCKS=0</c> because <c>git status</c> otherwise rewrites the index. The identity is for the
    /// throwaway commits only: <c>commit-tree</c> fails on a host where the user has none configured.
    /// </summary>
    private static readonly Dictionary<string, string> ReadOnlyEnvironment = new(StringComparer.Ordinal)
    {
        ["GIT_OPTIONAL_LOCKS"] = "0",
        ["GIT_AUTHOR_NAME"] = "preview", ["GIT_AUTHOR_EMAIL"] = "preview@localhost",
        ["GIT_COMMITTER_NAME"] = "preview", ["GIT_COMMITTER_EMAIL"] = "preview@localhost",
    };

    /// <param name="draftOf">The user's edits to a branch, by its name; null for a detached HEAD.</param>
    public Task<HistoryPreview> PreviewAsync(
        string cwd, string? onto, CancellationToken ct = default, Func<string?, HistoryDraft>? draftOf = null,
        HistoryRemembered? remembered = null) =>
        PreviewAsync(cwd, onto, draftOf, then: null, ct, remembered);

    /// <summary>
    /// Whether the preview shows what this <c>git rebase</c> would do, and has commits to show: the checks a preview makes
    /// before it works anything out, and the two cases in which git picks or folds the commits in another way.
    /// </summary>
    /// <param name="onto">Null for a rebase without a base, which means the upstream.</param>
    public async Task<bool> StandsForRebaseAsync(string cwd, string? onto, bool interactive, CancellationToken ct = default)
    {
        var version = await GitVersion(cwd, ct).ConfigureAwait(false);
        if (version is null || version < MinimumGit) return false;
        if (await BranchHere(cwd, ct).ConfigureAwait(false) is null
            || await Resolve(cwd, "HEAD", ct).ConfigureAwait(false) is not { } head
            || await Resolve(cwd, onto ?? Upstream, ct).ConfigureAwait(false) is not { } ontoHash
            || await OperationInProgress(cwd, ct).ConfigureAwait(false)
            || await Line(cwd, ct, "merge-base", ontoHash, head).ConfigureAwait(false) is not { } mergeBase) return false;
        // Without a base git leaves out what the upstream had once and dropped since.
        if (onto is null && await Line(cwd, ct, "config", "--type=bool", "rebase.forkPoint").ConfigureAwait(false) != "false"
            && await Line(cwd, ct, "merge-base", "--fork-point", Upstream, "HEAD").ConfigureAwait(false) is { } fork && fork != mergeBase)
            return false;
        var range = $"{ontoHash}..{head}";
        if (await Count(cwd, ct, range).ConfigureAwait(false) is not (> 0 and <= MaxCommits)
            || await Count(cwd, ct, "--merges", range).ConfigureAwait(false) != 0) return false;
        // With this setting git folds the fixups in by itself; the view only suggests it.
        return !interactive || await Line(cwd, ct, "config", "--type=bool", "rebase.autoSquash").ConfigureAwait(false) != "true"
            || !(await Git(cwd, ct, "log", "--format=%s", range).ConfigureAwait(false)).Stdout.Split('\n')
                .Any(s => s.StartsWith("fixup! ", StringComparison.Ordinal) || s.StartsWith("squash! ", StringComparison.Ordinal) || s.StartsWith("amend! ", StringComparison.Ordinal));
    }

    public const string Upstream = "@{upstream}";

    /// <summary>
    /// A base as a panel can keep it: a branch or tag by its name, anything else (<c>HEAD~5</c>) as the commit it is now,
    /// because it would name another one once the branch has changed. Null when there is no such commit.
    /// </summary>
    public async Task<string?> LastingNameAsync(string cwd, string onto, CancellationToken ct = default)
    {
        if (onto.StartsWith('-') || await Resolve(cwd, onto, ct).ConfigureAwait(false) is not { } hash) return null;
        var full = await Line(cwd, ct, "rev-parse", "--symbolic-full-name", onto).ConfigureAwait(false);
        return full?.StartsWith("refs/", StringComparison.Ordinal) == true
            ? await Line(cwd, ct, "rev-parse", "--abbrev-ref", onto).ConfigureAwait(false) ?? hash : hash;
    }

    /// <summary>What answers are remembered under: the git directory that all worktrees of a repository share.</summary>
    public Task<string?> RepositoryOf(string cwd, CancellationToken ct = default) =>
        Line(cwd, ct, "rev-parse", "--path-format=absolute", "--git-common-dir");

    /// <param name="then">Gets a result without conflicts while the objects it is made of still exist.</param>
    internal async Task<HistoryPreview> PreviewAsync(
        string cwd, string? onto, Func<string?, HistoryDraft>? draftOf, Func<HistoryPreview, HistoryResult, Task>? then, CancellationToken ct,
        HistoryRemembered? remembered = null)
    {
        var version = await GitVersion(cwd, ct).ConfigureAwait(false);
        if (version is null || version < MinimumGit) return Refused(HistoryPreviewRefusal.GitTooOld);

        if (await Status(cwd, ct).ConfigureAwait(false) is not { } open)
            return Refused(await Resolve(cwd, "HEAD", ct).ConfigureAwait(false) is null ? HistoryPreviewRefusal.NoCommits : HistoryPreviewRefusal.Failed);
        if (open.Head is not { } head) return Refused(HistoryPreviewRefusal.NoCommits);
        var branch = open.Branch;

        (HistoryPlace, string Hash, string Tree)? based = null;
        if (!string.IsNullOrWhiteSpace(onto)) based = await PlaceAndBase(cwd, onto, ct).ConfigureAwait(false);
        else (onto, based) = await DefaultBase(cwd, branch, ct).ConfigureAwait(false);
        if (based is not (var place, var ontoHash, var ontoTree))
            return Refused(HistoryPreviewRefusal.UnknownBase) with { Branch = branch, Head = head, Onto = onto };

        var preview = new HistoryPreview { Branch = branch, Head = head, Onto = onto, OntoHash = ontoHash, CanRemember = remembered is not null };
        if (place.OperationInProgress()) return preview with { Refusal = HistoryPreviewRefusal.InProgress };

        var range = $"{ontoHash}..{head}";
        var commits = await Commits(cwd, range, ct).ConfigureAwait(false);
        // Without a merge the branch is one line of commits, and the one below its first is where it left the base.
        var mergeBase = commits is [] ? head : commits?.Exists(c => c.IsMerge) != false || commits.Count > MaxCommits
            ? await Line(cwd, ct, "merge-base", ontoHash, head).ConfigureAwait(false) : commits[0].Parent is { Length: > 0 } below ? below : null;
        if (mergeBase is null) return preview with { Refusal = HistoryPreviewRefusal.NothingInCommon };

        // git rebase leaves a commit out before replaying it when the base already has the same change. Without this,
        // a picked commit whose lines main edited again would read as a conflict the real rebase never has.
        HashSet<string>? toReplay = null;
        var newOnBase = 0;
        if (mergeBase != ontoHash)
        {
            // Commits only in the base, only in the branch, and with the same change in both.
            var sides = commits?.Count <= MaxCommits
                ? await Line(cwd, ct, "rev-list", "--count", "--left-right", "--cherry-mark", $"{ontoHash}...{head}").ConfigureAwait(false) : null;
            if (sides?.Split('\t') is [var left, _, "0"]) newOnBase = int.Parse(left, CultureInfo.InvariantCulture);
            else
            {
                newOnBase = await Count(cwd, ct, $"{head}..{ontoHash}").ConfigureAwait(false);
                if (sides is not null)
                {
                    var kept = await Git(cwd, ct, "rev-list", "--cherry-pick", "--right-only", $"{ontoHash}...{head}").ConfigureAwait(false);
                    if (kept.ExitCode != 0 || kept.StdoutTruncated) return preview with { Refusal = HistoryPreviewRefusal.Failed };
                    toReplay = kept.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                }
                else if (commits?.Count <= MaxCommits) return preview with { Refusal = HistoryPreviewRefusal.Failed };
            }
        }
        preview = preview with
        {
            MergeBase = mergeBase,
            NewOnBase = newOnBase,
            CommitCount = commits?.Count ?? await Count(cwd, ct, range).ConfigureAwait(false),
            MergeCount = commits?.Count(c => c.IsMerge) ?? await Count(cwd, ct, "--merges", range).ConfigureAwait(false),
        };
        // Replaying a merge flattens it, which is a different history from the one on screen.
        if (preview.MergeCount > 0) return preview with { Refusal = HistoryPreviewRefusal.MergeCommits };
        if (preview.CommitCount > MaxCommits) return preview with { Refusal = HistoryPreviewRefusal.TooLong };
        if (commits is null) return preview with { Refusal = HistoryPreviewRefusal.Failed };
        open = await Judge(place, open, ct).ConfigureAwait(false);
        preview = preview with { ChangedFiles = open.Files.Count(f => f.Status != "?"), UntrackedFiles = open.Untracked };

        var refs = await ReadRefs(cwd, ct).ConfigureAwait(false);
        var all = refs.OtherBranches(branch);
        var branches = all.GroupBy(b => b.Hash, b => b.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)[.. g], StringComparer.Ordinal);
        // Without a remote branch nothing was pushed.
        var unpushed = !refs.Below(HistoryRefs.Remotes).Any() ? null
            : (await Git(cwd, ct, "rev-list", range, "--not", "--remotes").ConfigureAwait(false))
                .Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

        HistoryPreviewRow Row(Commit c, string outcome, IReadOnlyList<string>? conflicts = null) => new(
            c.Id, Subject(c.Message), c.Message, c.Author, outcome, conflicts ?? [],
            branches.TryGetValue(c.Id, out var names) ? names : [], unpushed?.Contains(HistorySplit.CommitOf(c.Id)) == false);

        List<string> hashes = [.. commits.Select(c => c.Hash)];
        var draft = draftOf?.Invoke(branch) ?? HistoryDraft.None;
        var plan = draft.Plan?.For(hashes) ?? HistoryPlan.Unedited(hashes);
        // A branch on a commit that is split points at its last piece.
        foreach (var split in plan.Splits) if (branches.Remove(split.Hash, out var there)) branches[split.Names[^1]] = there;
        preview = preview with
        {
            NoRemoteCopy = !refs.Below(HistoryRefs.Remotes).Any(r => r.Name.EndsWith("/" + branch, StringComparison.Ordinal)),
            TheirHead = commits.Exists(c => c.Hash == head && !c.Message.EndsWith(GitHistoryApplyService.OnTopMark, StringComparison.Ordinal)) ? head : null,
            Steps = plan.Steps,
            Messages = plan.Messages,
            Splits = plan.Splits,
            Answers = plan.Answers,
            OpenFiles = [.. open.Files.Select(f => f.Problem is not null ? f
                    : plan.Chosen.LastOrDefault(u => u.Path == f.Path) is { } some ? f with { Into = some.Into, Parts = some.Parts, Diff = some.Diff }
                    : f with { Into = plan.Uncommitted.LastOrDefault(u => u.Path == f.Path)?.Into })
                .OrderBy(f => f.Into is null).Take(MaxFiles)],
            Draft = draft.State with { Gone = await Gone(cwd, draft.Plan, hashes, head, ct).ConfigureAwait(false) },
        };
        var edited = !plan.ChangesNothing(hashes);
        // Whoever wants the commits themselves, to test them, gets them from the long way.
        if (mergeBase == ontoHash && !edited && then is null)
            return preview with
            {
                Rows = [.. commits.Select(c => Row(c, HistoryRowOutcome.Same))], Files = [], Stack = [],
                ResultCommits = [.. commits.Select(StaysAsItIs)],
            };

        return await Replay(cwd, place, refs, preview, ontoTree, commits, plan, edited, toReplay, all, Row, version, then, remembered, ct)
            .ConfigureAwait(false);
    }

    private static HistoryResultFiles StaysAsItIs(Commit c) => new(c.Tree, [c.Id]);

    /// <summary>
    /// How many commits of the plan the branch no longer has. One that is in the base by now is not gone, it arrived.
    /// </summary>
    private async Task<int> Gone(string cwd, HistoryPlan? plan, List<string> range, string head, CancellationToken ct)
    {
        string[] others = [.. (plan?.Commits ?? []).Except(range, StringComparer.Ordinal)];
        if (others.Length == 0) return 0;
        async Task<IEnumerable<string>> Listed(params string[] not) =>
            (await Git(cwd, ct, ["rev-list", "--no-walk", "--ignore-missing", .. others, .. not]).ConfigureAwait(false))
                .Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Intersect(others, StringComparer.Ordinal);
        var existing = (await Listed().ConfigureAwait(false)).Count();
        var elsewhere = (await Listed("--not", head).ConfigureAwait(false)).Count();
        return others.Length - (existing - elsewhere);
    }

    private async Task<HistoryPreview> Replay(
        string cwd, HistoryPlace place, HistoryRefs refs, HistoryPreview preview, string tip, List<Commit> commits, HistoryPlan plan, bool edited, HashSet<string>? toReplay,
        List<HistoryBranchAt> branches,
        Func<Commit, string, IReadOnlyList<string>?, HistoryPreviewRow> row, Version git,
        Func<HistoryPreview, HistoryResult, Task>? then, HistoryRemembered? remembered, CancellationToken ct)
    {
        // The files of the branch as they are committed now.
        var headTree = commits.Count > 0 ? commits[^1].Tree : tip;
        if (commits.Count == 0 && preview.Head != preview.OntoHash)
        {
            if (await Line(cwd, ct, "rev-parse", preview.Head + "^{tree}").ConfigureAwait(false) is not { } tree) return preview with { Refusal = HistoryPreviewRefusal.Failed };
            headTree = tree;
        }

        // Owner-only by construction: what git writes here is the user's source.
        var folder = new TempFolder("history");
        try
        {
            var env = await OwnObjects(folder, place.Objects, ct).ConfigureAwait(false);

            if (await SplitUp(place.Top, folder.FullName, commits, plan.Splits, git, env, ct).ConfigureAwait(false) is not { } units)
                return preview with { Refusal = HistoryPreviewRefusal.CannotSplit };
            commits = units;
            var byHash = commits.ToDictionary(c => c.Id, StringComparer.Ordinal);
            var outcomes = plan.Dropped.ToDictionary(
                h => h, _ => (Outcome: HistoryRowOutcome.Dropped, Conflicts: (IReadOnlyList<string>?)null), StringComparer.Ordinal);
            var questions = new Dictionary<string, IReadOnlyList<HistoryQuestion>>(StringComparer.Ordinal);
            var answered = new Dictionary<string, IReadOnlyList<HistoryAnswer>>(StringComparer.Ordinal);
            var used = new List<HistoryAnswer>();
            HistoryAnswer? Remembered(HistoryConflict c) =>
                remembered is not null && c.CanAnswer && remembered(place.Common, HistoryAnswer.AskFor(c)) is { } earlier && earlier.Fits(c) ? earlier : null;
            HistoryPreview Done() => preview with
            {
                Remembered = used.Count == 0 ? null : NameOf(used),
                Rows = [.. commits.Select(c => row(c, outcomes[c.Id].Outcome, outcomes[c.Id].Conflicts) with
                {
                    Questions = outcomes[c.Id].Outcome == HistoryRowOutcome.Conflict ? questions[c.Id] : [],
                    Answered = outcomes[c.Id].Outcome is HistoryRowOutcome.Conflict or HistoryRowOutcome.Replayed
                            or HistoryRowOutcome.Empty or HistoryRowOutcome.AlreadyThere
                        && answered.TryGetValue(c.Id, out var files) ? files : [],
                })],
            };

            if (await PutIn(place.Top, folder.FullName, preview, headTree, plan, git, env, ct).ConfigureAwait(false) is not { } putIn)
                return preview with { Refusal = HistoryPreviewRefusal.Failed };
            preview = preview with
            {
                Uncommitted = putIn.Tree,
                OpenFiles = [.. preview.OpenFiles.Select(f => putIn.Unreadable.Contains(f.Path) ? f with { Into = null, Problem = HistoryOpenProblem.Unreadable }
                    : putIn.SavedAgain.Contains(f.Path) ? f with { Problem = HistoryOpenProblem.SavedAgain }
                    : f with { All = putIn.All.Contains(f.Path) })],
            };
            // On its own base the branch keeps every commit below the first edit, as git does.
            // A new message makes a new commit, and so new commits of all above it.
            var kept = 0;
            var ownBase = preview.MergeBase == preview.OntoHash;
            var reworded = plan.Messages.Select(m => m.Hash).ToHashSet(StringComparer.Ordinal);
            if (ownBase)
            {
                while (kept < plan.Steps.Count && plan.Steps[kept] is [var only] && only == commits[kept].Hash && !reworded.Contains(only)
                    && !putIn.Changes.ContainsKey(only))
                {
                    outcomes[only] = (HistoryRowOutcome.Same, null);
                    tip = commits[kept++].Tree;
                }
            }

            using var stream = new Merges(() => new GitMergeStream(cwd, WithGitEnvironment(env), LocalTimeout));
            // stopped: a conflict leaves the files open from here on. asked: there is one, wherever the branch ends.
            // steered: an answer went into the files, so from the next known point on they are the known ones again,
            // also where git has no question. Otherwise an answer in the middle could change how the branch ends.
            var (stopped, asked, steered, added) = (false, false, false, false);
            var room = MaxQuestionTexts;
            var position = commits.Select((c, i) => (c.Id, i)).ToDictionary(c => c.Id, c => c.i, StringComparer.Ordinal);
            var (placed, last) = (kept, kept - 1);
            var written = plan.Messages.ToDictionary(m => m.Hash, m => m.Text, StringComparer.Ordinal);
            var made = new List<HistoryNewCommit>();
            foreach (var step in plan.Steps.Skip(kept))
            {
                var (before, wasOpen) = (tip, stopped);
                var replayed = new List<Commit>();
                placed += step.Count;
                last = Math.Max(last, step.Max(h => position[h]));
                // In the order they have on the branch, whichever leads the step: a commit played before one it was made on would
                // undo its own change to the same line, or ask about it.
                List<string> inOrder = [.. step.OrderBy(h => position[h])];
                // Last in the step, because a changed file was changed on top of all the commits.
                List<(string Row, Commit Commit)> parts = [.. inOrder.Select(h => (h, byHash[h])),
                    .. inOrder.Where(putIn.Changes.ContainsKey).Select(h => (h, putIn.Changes[h]))];
                added |= parts.Count > step.Count;
                foreach (var (hash, commit) in parts)
                {
                    var uncommitted = commit.Id != hash;
                    var replay = toReplay?.Contains(HistorySplit.CommitOf(hash)) != false;
                    if (uncommitted && stopped) continue;
                    if (!uncommitted && !replay || !uncommitted && stopped)
                    {
                        outcomes[hash] = (replay ? HistoryRowOutcome.Unknown : HistoryRowOutcome.AlreadyThere, null);
                        continue;
                    }
                    // One cherry-pick: base = the commit's parent, ours = the files so far, theirs = the commit.
                    // On the files it was made on there is nothing to merge.
                    var answer = commit.ParentTree == tip ? (commit.Tree, [])
                        : git >= GitMergeStream.MinimumGit ? await stream.Git.MergeAsync(commit.Parent, tip, commit.Hash, ct).ConfigureAwait(false)
                        : await MergeOne(cwd, tip, commit, git < MergesTreesGit, env, ct).ConfigureAwait(false);
                    if (answer is not { } merged) return preview with { Refusal = HistoryPreviewRefusal.Failed };
                    if (merged.Conflicts.Count > 0)
                    {
                        var (conflicts, texts) = await Checked(cwd, tip, commit.Hash, merged, env, ct).ConfigureAwait(false);
                        var answers = new List<(HistoryConflict Conflict, HistoryAnswer? Answer)>();
                        var askedAnyway = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var c in conflicts)
                        {
                            var given = plan.Answers.LastOrDefault(a => a.Fits(c));
                            if (given is null && Remembered(c) is { } earlier)
                            {
                                if (plan.Answers.Any(a => a.Take == HistoryAnswer.Ask && a.IsFor(c))) askedAnyway.Add(c.Path);
                                else used.Add(given = earlier);
                            }
                            answers.Add((c, given));
                        }
                        var open = answers.Where(a => a.Answer is null).Select(a => a.Conflict).ToList();
                        answered[hash] = [.. uncommitted && answered.TryGetValue(hash, out var its) ? its : [], .. answers.Select(a => a.Answer).OfType<HistoryAnswer>().Select(a => a with { Text = null })];
                        if (open.Count > 0)
                        {
                            outcomes[hash] = (HistoryRowOutcome.Conflict, [.. open.Select(c => c.Path)]);
                            questions[hash] = [.. (await Questions(cwd, texts, open, room, env, ct).ConfigureAwait(false))
                                .Select(q => q with { Remembered = askedAnyway.Contains(q.Path) })];
                            room -= questions[hash].Sum(q => q.Merged?.Length ?? 0);
                            stopped = true;
                            continue;
                        }
                        if (await Answer(cwd, folder.FullName, merged.Tree, answers!, env, ct).ConfigureAwait(false) is not { } tree)
                            return preview with { Refusal = HistoryPreviewRefusal.Failed };
                        (merged, steered) = ((tree, []), true);
                    }
                    tip = merged.Tree;
                    replayed.Add(commit);
                    if (!uncommitted) outcomes[hash] = (HistoryRowOutcome.Replayed, null);
                }
                // The branch's oldest commits, whole and on their own base, whatever their order: their files are known.
                // Only used where git had a question. Where it had none, the result stays the one a rebase gives.
                // With a changed file among them they are not.
                if ((stopped || steered) && !added && ownBase && last == placed - 1)
                {
                    (stopped, steered, tip) = (false, false, commits[last].Tree);
                    replayed = [.. step.Select(h => byHash[h])];
                    foreach (var hash in step) outcomes[hash] = (HistoryRowOutcome.Known, null);
                }
                asked |= wasOpen || stopped;
                // A commit that was empty to begin with is kept by git; one that became empty is left out.
                if (!stopped && !wasOpen && tip == before && replayed.Exists(c => !c.WasEmpty))
                {
                    foreach (var commit in replayed)
                        outcomes[commit.Id] = (edited ? HistoryRowOutcome.Empty : HistoryRowOutcome.AlreadyThere, null);
                }
                else if (replayed.Count > 0)
                {
                    var first = byHash[step[0]];
                    var message = written.GetValueOrDefault(first.Id);
                    made.Add(new HistoryNewCommit(tip, message ?? first.Message, message is not null,
                        first.Author, first.Email, first.Date, [.. step.Where(h => parts.Exists(p => p.Row == h && replayed.Contains(p.Commit)))]));
                }
            }
            if (stopped) return Done();

            var differences = new List<HistoryDifference>();
            var files = new List<HistoryPreviewFile>();
            if ((putIn.Tree ?? headTree) != tip)
            {
                var diff = await RunGitAsync(
                    ["diff-tree", "-r", "-z", "--raw", "--no-renames", putIn.Tree ?? headTree, tip], cwd, env, ct).ConfigureAwait(false);
                if (diff.ExitCode != 0 || diff.StdoutTruncated) return preview with { Refusal = HistoryPreviewRefusal.Failed };
                // ":<mode> <mode> <hash> <hash> <letter>", and then the path.
                foreach (var d in diff.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Chunk(2).Where(d => d.Length == 2))
                {
                    files.Add(new(d[0][(d[0].LastIndexOf(' ') + 1)..], d[1]));
                    differences.Add(new(d[1], d[0][1..7], d[0][8..14]));
                }
            }
            var done = Done() with { FileCount = files.Count, Files = [.. files.Take(MaxFiles)] };
            // Behind a conflict that changes nothing in the end, the commits are not known yet.
            if (!asked)
            {
                var lastPiece = plan.Splits.ToDictionary(s => s.Hash, s => s.Names[^1], StringComparer.Ordinal);
                done = done with
                {
                    ResultCommits = [.. commits.Take(kept).Select(StaysAsItIs), .. made.Select(m => new HistoryResultFiles(m.Tree, m.From))],
                    Stack = [.. HistoryStack.Place([.. commits.Select(c => c.Id)], kept, [.. made.Select(m => m.From)],
                            branches.Select(b => b with { Hash = lastPiece.GetValueOrDefault(b.Hash, b.Hash) }))
                        .Select(b => b with { From = HistorySplit.CommitOf(b.From) })],
                };
            }
            if (then is not null && !asked)
                await then(done, new HistoryResult(
                    folder.FullName, kept == 0 ? preview.OntoHash! : commits[kept - 1].Hash, made, putIn.Tree)
                {
                    Place = place, Refs = refs, Differences = differences,
                    Kept = [.. commits.Take(kept).Select(c => new HistoryTestCommit(c.Hash, c.Tree, c.Message.Split('\n')[0], [c.Id]))],
                }).ConfigureAwait(false);
            return done;
        }
        finally
        {
            folder.Dispose();
        }
    }

    /// <summary>One process for all merges of a preview, begun with the first: some need none.</summary>
    private sealed class Merges(Func<GitMergeStream> begin) : IDisposable
    {
        private GitMergeStream? _git;
        public GitMergeStream Git => _git ??= begin();
        public void Dispose() => _git?.Dispose();
    }

    /// <summary>What the commit changes. A choice is a place in this list, so a split and the list to choose from both come from here.</summary>
    private async Task<IReadOnlyList<HistoryFileChange>?> ReadChanges(
        string top, string file, string parent, string commit, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var raw = await RunGitAsync(["diff-tree", "-r", "-z", "--raw", "--no-abbrev", "--no-renames", "--ignore-submodules=none", parent, commit], top, env, ct).ConfigureAwait(false);
        if (raw.ExitCode != 0 || raw.StdoutTruncated) return null;
        // For each file ":<mode> <mode> <hash> <hash> <letter>" and its path.
        var fields = raw.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        string[] paths = [.. fields.Where((_, i) => i % 2 == 1)];
        var blobs = fields.Where((_, i) => i % 2 == 0).Select(f => f.Split(' ')).Where(f => f.Length > 3)
            .SelectMany(f => new (string Mode, string Hash)[] { (f[0][1..], f[2]), (f[1], f[3]) })
            .Where(b => b.Mode is not ("000000" or "160000")).Select(b => b.Hash + "\n");
        // In a partial clone this would fetch file by file what the diff then gets at once: those that are not here do not count.
        // git 2.43 stops with an error at the first of them, so that is no reason to refuse: what cannot be read fails in the diff.
        var here = new Dictionary<string, string>(env, StringComparer.Ordinal) { ["GIT_NO_LAZY_FETCH"] = "1" };
        var sizes = await RunGitAsync(["cat-file", "--batch-check=%(objectsize)"], top, string.Concat(blobs), here, ct).ConfigureAwait(false);
        if (sizes.StdoutTruncated
            || sizes.Stdout.Split('\n').Sum(s => long.TryParse(s, out var size) ? size : 0) > MaxSplitFiles) return null;
        var diff = await RunGitAsync([.. HistoryChanges.DiffArguments, "--output=" + file, parent, commit], top, env, ct).ConfigureAwait(false);
        if (diff.ExitCode != 0 || new FileInfo(file).Length > MaxSplitDiff) return null;
        return HistoryChanges.Read(await File.ReadAllTextAsync(file, System.Text.Encoding.Latin1, ct).ConfigureAwait(false), paths) is not { } files ? null
            : [.. files.Select((f, i) => fields[2 * i].Split(' ') is { Length: > 3 } of ? f with { Diff = $"{of[2]}..{of[3]}" } : f)];
    }

    /// <summary>Null when git cannot say, which is so where there is no worktree.</summary>
    internal async Task<HistoryPlace?> PlaceOf(string cwd, CancellationToken ct) =>
        HistoryPlace.Read((await Git(cwd, ct, ["rev-parse", .. HistoryPlace.Questions]).ConfigureAwait(false)).Stdout)?.Place;

    /// <summary>The place, and the commit a base names and its tree; null when there is no such commit.</summary>
    private async Task<(HistoryPlace Place, string Hash, string Tree)?> PlaceAndBase(string cwd, string onto, CancellationToken ct)
    {
        // Of an option, a range or "not this one" rev-parse makes something else than a commit.
        if (onto[0] is '-' or '^' || onto.Contains("..", StringComparison.Ordinal)) return null;
        // Last, because it stops at the first thing that it cannot find.
        var answer = await Git(cwd, ct, ["rev-parse", .. HistoryPlace.Questions, onto + "^{commit}", onto + "^{tree}"]).ConfigureAwait(false);
        // It gives a name back that is one of a file here.
        static bool IsHash(string text) => text.Length >= 40 && text.All(char.IsAsciiHexDigit);
        return answer.ExitCode == 0 && HistoryPlace.Read(answer.Stdout) is (var place, [var hash, var tree]) && IsHash(hash) && IsHash(tree) ? (place, hash, tree) : null;
    }

    /// <summary>What git has now. Between two of these the user can have done anything.</summary>
    internal async Task<HistoryRefs> ReadRefs(string cwd, CancellationToken ct) => new((await Git(cwd, ct,
        "for-each-ref", HistoryRefs.Format, HistoryRefs.Heads, HistoryRefs.Remotes, "refs/beagle/", HistoryRefs.StashRef).ConfigureAwait(false)).Stdout);

    internal async Task<HistorySettings> Settings(string cwd, CancellationToken ct) =>
        HistorySettings.Read((await Git(cwd, ct, "config", "-z", "--get-regexp", HistorySettings.Names).ConfigureAwait(false)).Stdout);

    /// <summary>What makes git write its objects to <paramref name="folder"/>, and read those of the repository too.</summary>
    private static async Task<Dictionary<string, string>> OwnObjects(TempFolder folder, string objects, CancellationToken ct)
    {
        // The alternates FILE, not the environment variable: that one splits a path at ':'.
        Directory.CreateDirectory(Path.Combine(folder.FullName, "info"));
        await File.WriteAllTextAsync(
            Path.Combine(folder.FullName, "info", "alternates"), objects.Replace('\\', '/') + "\n", ct).ConfigureAwait(false);
        return new(ReadOnlyEnvironment, StringComparer.Ordinal) { ["GIT_OBJECT_DIRECTORY"] = folder.FullName };
    }

    /// <summary>What a file that is not committed changes, to choose from: the same diff that a choice is looked up in later.</summary>
    /// <param name="path">As <see cref="HistoryPreview.OpenFiles"/> names it.</param>
    public async Task<HistoryCommitChanges> OpenChangesAsync(string cwd, string path, CancellationToken ct = default)
    {
        var no = new HistoryCommitChanges(HistoryPreviewRefusal.CannotSplit, []);
        if (await PlaceOf(cwd, ct).ConfigureAwait(false) is not { Top: var top } place
            || await Uncommitted(place, ct).ConfigureAwait(false) is not { Head: { } head } open
            || open.Files.FirstOrDefault(f => f.Path == path) is not { Problem: null, Status: "M" } file) return no;
        var folder = new TempFolder("history");
        try
        {
            var env = await OwnObjects(folder, place.Objects, ct).ConfigureAwait(false);
            return await With(top, folder.FullName, head, [file], [], [], env, ct).ConfigureAwait(false) is { } tree
                && await ReadChanges(top, Path.Combine(folder.FullName, "open.diff"), head, tree, env, ct).ConfigureAwait(false) is [{ } change]
                ? new(null, HistoryChanges.Shown([change], MaxShownChanges)) { Diff = change.Diff } : no;
        }
        finally { folder.Dispose(); }
    }

    /// <summary>What a commit changes, to choose from. Not for a merge or a first commit, which no plan can split.</summary>
    public async Task<HistoryCommitChanges> ChangesAsync(string cwd, string commit, CancellationToken ct = default)
    {
        var family = (await Line(cwd, ct, "rev-list", "--no-walk", "--parents", commit).ConfigureAwait(false))?.Split(' ');
        if (family is not { Length: 2 } || await Line(cwd, ct, "rev-parse", "--show-toplevel").ConfigureAwait(false) is not { } top)
            return new(HistoryPreviewRefusal.CannotSplit, []);
        var folder = new TempFolder("history");
        try
        {
            return await ReadChanges(top, Path.Combine(folder.FullName, "split.diff"), family[1], family[0], ReadOnlyEnvironment, ct).ConfigureAwait(false) is { } files
                ? new(null, HistoryChanges.Shown(files, MaxShownChanges)) : new(HistoryPreviewRefusal.CannotSplit, []);
        }
        finally { folder.Dispose(); }
    }

    /// <summary>
    /// The commits with those that are split replaced by their pieces: commits in our own objects, each with the files of the one
    /// before it and the changes chosen for it. The last one has the files of the commit itself. Null when a choice does not fit.
    /// </summary>
    private async Task<List<Commit>?> SplitUp(
        string top, string folder, List<Commit> commits, IReadOnlyList<HistorySplit> splits, Version git, Dictionary<string, string> env, CancellationToken ct)
    {
        if (splits.Count == 0) return commits;
        // At the top: from a folder below, git apply leaves out every file outside it and says nothing.
        var (diff, patch) = (Path.Combine(folder, "split.diff"), Path.Combine(folder, "split.patch"));
        var own = new Dictionary<string, string>(env, StringComparer.Ordinal) { ["GIT_INDEX_FILE"] = Path.Combine(folder, "split.index") };
        string[] apart = Apart(folder);
        async Task<bool> Done(params string[] args) => (await RunGitAsync([.. apart, .. args], top, own, ct).ConfigureAwait(false)).ExitCode == 0;

        var units = new List<Commit>();
        foreach (var commit in commits)
        {
            if (splits.FirstOrDefault(s => s.Hash == commit.Hash) is not { } split)
            {
                units.Add(commit);
                continue;
            }
            if (await ReadChanges(top, diff, commit.Parent, commit.Hash, env, ct).ConfigureAwait(false) is not { } files) return null;

            var (chosen, before) = (new List<HistoryChoice>(), commit with { Hash = commit.Parent, Tree = commit.ParentTree });
            for (var i = 0; i < split.Names.Count; i++)
            {
                var tree = commit.Tree;
                if (i < split.Pieces.Count)
                {
                    // Always from the commit's parent, with all that was chosen so far: then every place is one in the same diff.
                    chosen.AddRange(split.Pieces[i]);
                    if (HistoryChanges.Patch(files, chosen) is not { } text) return null;
                    await File.WriteAllTextAsync(patch, text, System.Text.Encoding.Latin1, ct).ConfigureAwait(false);
                    if (!await Done("read-tree", commit.Parent).ConfigureAwait(false)
                        || !await Done([.. HistoryChanges.ApplyArguments, patch]).ConfigureAwait(false)) return null;
                    var written = await RunGitAsync([.. apart, "write-tree"], top, own, ct).ConfigureAwait(false);
                    if (written.ExitCode != 0) return null;
                    tree = written.Stdout.Trim();
                }
                // Also the last one: a piece without a change is no split.
                if (tree == before.Tree || await StandIn(top, tree, before.Hash, git, env, ct).ConfigureAwait(false) is not { } hash) return null;
                units.Add(before = commit with { Hash = hash, Parent = before.Hash, ParentTree = before.Tree, Tree = tree, Id = split.Names[i] });
            }
        }
        return units;
    }

    /// <param name="All">Files of which every change was chosen.</param>
    private sealed record PutInFiles(
        string? Tree, Dictionary<string, Commit> Changes, HashSet<string> Unreadable, HashSet<string> SavedAgain, HashSet<string> All);

    /// <summary>git's raw list of differences: ":&lt;mode&gt; &lt;mode&gt; &lt;hash&gt; &lt;hash&gt; &lt;letter&gt;", and then the path.</summary>
    internal static IEnumerable<(string Old, string New, string Path)> Entries(string raw) =>
        raw.Split('\0', StringSplitOptions.RemoveEmptyEntries).Chunk(2)
            .Select(d => (Is: d[0][1..].Split(' '), Path: d[1])).Select(d => ($"{d.Is[0]} {d.Is[2]}", $"{d.Is[1]} {d.Is[3]}", d.Path));

    /// <summary>For an index of ours: nothing of it in the repository, and no hook that hears of it.</summary>
    private static string[] Apart(string folder) =>
        ["-c", "core.splitIndex=false", "-c", "core.fsmonitor=false", "-c", "core.hooksPath=" + Path.Combine(folder, "no-hooks")];

    /// <summary>
    /// The changed files of the plan as they are on disk, through the repository's filters: for each commit they go into, a
    /// commit on top of the branch with only those, and the tree with all of them. In an index and objects of our own.
    /// Of a file with chosen changes only those are in it. Files that git cannot read stay out, and so do those whose changes were
    /// chosen from another text. Null when git fails in another way.
    /// </summary>
    private async Task<PutInFiles?> PutIn(
        string top, string folder, HistoryPreview preview, string headTree, HistoryPlan plan, Version git, Dictionary<string, string> env, CancellationToken ct)
    {
        var changes = new Dictionary<string, Commit>(StringComparer.Ordinal);
        var unreadable = new HashSet<string>(StringComparer.Ordinal);
        var savedAgain = new HashSet<string>(StringComparer.Ordinal);
        var every = new HashSet<string>(StringComparer.Ordinal);
        List<HistoryOpenFile> files = [.. preview.OpenFiles.Where(f => f.Into is not null && !plan.Dropped.Contains(f.Into))];
        if (files.Count == 0) return new(null, changes, unreadable, savedAgain, every);
        // All at the top: update-index takes names from the folder it runs in, and status gives them from the top.
        var patches = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in files.Where(f => f.Parts is not null))
        {
            if (await With(top, folder, preview.Head!, [file], [], unreadable, env, ct).ConfigureAwait(false) is not { } now) return null;
            if (unreadable.Contains(file.Path)) continue;
            if (await ReadChanges(top, Path.Combine(folder, "open.diff"), preview.Head!, now, env, ct).ConfigureAwait(false) is [{ } change]
                && change.Diff == file.Diff && HistoryChanges.Patch(change, [.. file.Parts!]) is { } patch)
            {
                patches[file.Path] = patch;
                if (file.Parts!.Distinct().Count() == change.Parts.Count) every.Add(file.Path);
            }
            else savedAgain.Add(file.Path);
        }
        files.RemoveAll(f => savedAgain.Contains(f.Path) || unreadable.Contains(f.Path));
        if (files.Count == 0) return new(null, changes, unreadable, savedAgain, every);
        // From one reading: a file saved in between must not be old in the commit and new in what Apply compares.
        if (await With(top, folder, preview.Head!, files, patches, unreadable, env, ct).ConfigureAwait(false) is not { } all) return null;
        var groups = files.Where(f => !unreadable.Contains(f.Path)).GroupBy(f => f.Into!, f => f.Path, StringComparer.Ordinal).ToList();
        if (groups.Count == 0) return new(null, changes, unreadable, savedAgain, every);
        List<(string Old, string New, string Path)> entries = [];
        if (groups.Count > 1)
        {
            var diff = await RunGitAsync(["diff-tree", "-r", "-z", "--raw", "--no-abbrev", "--no-renames", preview.Head!, all], top, env, ct).ConfigureAwait(false);
            if (diff.ExitCode != 0 || diff.StdoutTruncated) return null;
            entries.AddRange(Entries(diff.Stdout));
        }
        foreach (var group in groups)
        {
            var tree = all;
            if (groups.Count > 1)
            {
                // The index has all of them by now: the files of the other commits go back to what the branch has.
                var own = new Dictionary<string, string>(env, StringComparer.Ordinal) { ["GIT_INDEX_FILE"] = Path.Combine(folder, "index") };
                var its = group.ToHashSet(StringComparer.Ordinal);
                if ((await RunGitAsync([.. Apart(folder), "update-index", "-z", "--add", "--index-info"], top,
                        string.Concat(entries.Select(e => $"{(its.Contains(e.Path) ? e.New : e.Old)}\t{e.Path}\0")), own, ct).ConfigureAwait(false)).ExitCode != 0) return null;
                var made = await RunGitAsync([.. Apart(folder), "write-tree"], top, own, ct).ConfigureAwait(false);
                if (made.ExitCode != 0 || NullIfEmpty(made.Stdout.Trim()) is not { } written) return null;
                tree = written;
            }
            if (await StandIn(top, tree, preview.Head!, git, env, ct).ConfigureAwait(false) is not { } commit) return null;
            changes[group.Key] = new Commit(commit, preview.Head!, tree, "", "", "", "", headTree, IsMerge: false);
        }
        return new(all, changes, unreadable, savedAgain, every);
    }

    /// <summary>
    /// The tree of <paramref name="head"/> with these files as they are on disk, or with only the changes that <paramref name="patches"/>
    /// has for one. Those that git cannot read stay out and are added to <paramref name="unreadable"/>. Null when git fails.
    /// </summary>
    private async Task<string?> With(
        string top, string folder, string head, IReadOnlyList<HistoryOpenFile> some, Dictionary<string, string> patches,
        HashSet<string> unreadable, Dictionary<string, string> env, CancellationToken ct)
    {
        var own = new Dictionary<string, string>(env, StringComparer.Ordinal) { ["GIT_INDEX_FILE"] = Path.Combine(folder, "index") };
        string[] apart = Apart(folder);
        // Not `git add`: its pathspec for a file also takes what is in a folder of that name, ignored files too.
        async Task<bool> Add(IEnumerable<HistoryOpenFile> files) =>
            (await RunGitAsync([.. apart, "update-index", "-z", "--add", "--stdin"], top, string.Concat(files.Select(f => f.Path + "\0")), own, ct).ConfigureAwait(false)).ExitCode == 0;
        if ((await RunGitAsync([.. apart, "read-tree", head], top, own, ct).ConfigureAwait(false)).ExitCode != 0) return null;
        var whole = some.Where(f => !patches.ContainsKey(f.Path)).ToLookup(f => f.Status == "D" || f.Staged is not null);
        // By what git said of it, not by what is on disk now: after `git rm --cached` the file is still there.
        var known = string.Concat(whole[true].Select(f => $"{(f.Status == "D" ? "0 " + new string('0', head.Length) : f.Staged)}\t{f.Path}\0"));
        if (known.Length > 0 && (await RunGitAsync([.. apart, "update-index", "-z", "--index-info"], top, known, own, ct).ConfigureAwait(false)).ExitCode != 0) return null;
        // It takes all of them or none.
        if (whole[false].Any() && !await Add(whole[false]).ConfigureAwait(false))
            foreach (var file in whole[false])
                if (!await Add([file]).ConfigureAwait(false)) unreadable.Add(file.Path);
        var patch = string.Concat(some.Select(f => patches.GetValueOrDefault(f.Path)));
        if (patch.Length > 0)
        {
            var at = Path.Combine(folder, "open.patch");
            await File.WriteAllTextAsync(at, patch, System.Text.Encoding.Latin1, ct).ConfigureAwait(false);
            if ((await RunGitAsync([.. apart, .. HistoryChanges.ApplyArguments, at], top, own, ct).ConfigureAwait(false)).ExitCode != 0) return null;
        }
        var tree = await RunGitAsync([.. apart, "write-tree"], top, own, ct).ConfigureAwait(false);
        return tree.ExitCode == 0 ? NullIfEmpty(tree.Stdout.Trim()) : null;
    }

    /// <summary>The same for the same answers to the same questions, whenever they were remembered.</summary>
    private static string NameOf(IEnumerable<HistoryAnswer> answers) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(answers.Select(a => new[] { a.Path, a.Base, a.BelowHash, a.CommitHash, a.Take, a.Text }))));

    /// <summary>One merge in a git process of its own, for a git that <see cref="GitMergeStream"/> cannot use.</summary>
    private async Task<(string Tree, IReadOnlyList<HistoryConflict> Conflicts)?> MergeOne(
        string cwd, string tip, Commit commit, bool standIns, Dictionary<string, string> env, CancellationToken ct)
    {
        List<string> args = ["merge-tree", "--write-tree", "-z", "--no-messages"];
        if (standIns)
        {
            // This git wants commits, and before 2.40 finds the base itself, so give it three commits whose base is the right one.
            var origin = await CommitTree(cwd, commit.Parent + "^{tree}", null, env, ct).ConfigureAwait(false);
            if (origin is null) return null;
            var ours = await CommitTree(cwd, tip, origin, env, ct).ConfigureAwait(false);
            var theirs = await CommitTree(cwd, commit.Hash + "^{tree}", origin, env, ct).ConfigureAwait(false);
            if (ours is null || theirs is null) return null;
            args.AddRange([ours, theirs]);
        }
        else
        {
            args.AddRange([$"--merge-base={commit.Parent}", tip, commit.Hash]);
        }

        // 0 = clean, 1 = conflicts, anything else = the merge did not happen.
        var result = await RunGitAsync(args, cwd, env, ct).ConfigureAwait(false);
        if (result.ExitCode is not (0 or 1) || result.StdoutTruncated) return null;
        var parts = result.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || (result.ExitCode == 1 && parts.Length == 1)) return null;
        return HistoryConflict.Read(result.ExitCode == 0 ? [] : parts.Skip(1)) is { } conflicts ? (parts[0].Trim(), conflicts) : null;
    }

    /// <summary>The tree git left with the conflicts in it, with the user's answers in their place; null when git failed.</summary>
    private async Task<string?> Answer(
        string cwd, string folder, string tree, List<(HistoryConflict Conflict, HistoryAnswer Answer)> answers,
        Dictionary<string, string> env, CancellationToken ct)
    {
        var index = Path.Combine(folder, "answer-index");
        var own = new Dictionary<string, string>(env, StringComparer.Ordinal) { ["GIT_INDEX_FILE"] = index };
        // A split index would put its other half in the repository, and any change of an index runs a hook.
        string[] apart = Apart(folder);
        try
        {
            if ((await RunGitAsync([.. apart, "read-tree", tree], cwd, own, ct).ConfigureAwait(false)).ExitCode != 0) return null;
            var entries = new System.Text.StringBuilder();
            foreach (var (conflict, answer) in answers)
            {
                var side = conflict.Chosen(answer);
                if (side is { Hash: "" })
                {
                    // No path: a filter of the repository would change what the user wrote.
                    var blob = await RunGitAsync(["hash-object", "-w", "--stdin"], cwd, answer.Text!, own, ct).ConfigureAwait(false);
                    if (blob.ExitCode != 0) return null;
                    side = side with { Hash = blob.Stdout.Trim() };
                }
                entries.Append(side is null ? "0 " + new string('0', tree.Length) : $"{side.Mode} {side.Hash}")
                    .Append(" 0\t").Append(conflict.Path).Append('\0');
            }
            var written = await RunGitAsync([.. apart, "update-index", "-z", "--index-info"], cwd, entries.ToString(), own, ct).ConfigureAwait(false);
            if (written.ExitCode != 0) return null;
            var result = await RunGitAsync([.. apart, "write-tree"], cwd, own, ct).ConfigureAwait(false);
            return result.ExitCode == 0 ? NullIfEmpty(result.Stdout) : null;
        }
        finally
        {
            File.Delete(index);
        }
    }

    /// <param name="merged">What git made of each file, with its marks in it.</param>
    /// <param name="room">How many characters the texts may have together.</param>
    private async Task<IReadOnlyList<HistoryQuestion>> Questions(
        string cwd, Dictionary<string, string> merged, List<HistoryConflict> open, int room, Dictionary<string, string> env, CancellationToken ct)
    {
        var questions = new List<HistoryQuestion>();
        var asked = open.Take(MaxQuestions).ToList();
        foreach (var c in asked)
        {
            // Written by hand only where both sides have lines: against a deleted file the choice is to keep it or not.
            var text = c is { CanAnswer: true, Below.IsFile: true, Commit.IsFile: true } && c.Base is null or { IsFile: true }
                && merged.GetValueOrDefault(c.Path) is { } hash ? await ExactText(cwd, hash, env, ct).ConfigureAwait(false) : null;
            if (text?.Length > room) text = null;
            room -= text?.Length ?? 0;
            questions.Add(new HistoryQuestion(c.Path, c.Base?.Hash, c.Below?.Hash, c.Commit?.Hash, c.CanAnswer, text));
        }
        return questions;
    }

    /// <summary>
    /// The text of a file, or null when it is too long or not text that can be given back unchanged. Reading takes a byte
    /// order mark away, and one of UTF-16 changes how the rest is read, so what was read has to have git's own hash.
    /// </summary>
    private async Task<string?> ExactText(string cwd, string hash, Dictionary<string, string> env, CancellationToken ct)
    {
        var blob = await RunGitAsync(["cat-file", "blob", hash], cwd, env, ct).ConfigureAwait(false);
        if (blob.ExitCode != 0 || blob.StdoutTruncated || blob.Stdout.Length > MaxQuestionText || blob.Stdout.Contains('\0')) return null;
        return new[] { blob.Stdout, "\uFEFF" + blob.Stdout }.FirstOrDefault(t => BlobHash(t, hash.Length) == hash);
    }

    private static string BlobHash(string text, int length)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        byte[] whole = [.. System.Text.Encoding.ASCII.GetBytes($"blob {bytes.Length}\0"), .. bytes];
#pragma warning disable CA5350 // Git's own name for the object, not a protection.
        return Convert.ToHexStringLower(length == 40
            ? System.Security.Cryptography.SHA1.HashData(whole) : System.Security.Cryptography.SHA256.HashData(whole));
#pragma warning restore CA5350
    }

    /// <summary>The conflicts of a merge, each with whether it can be answered, and the file git made of each.</summary>
    private async Task<(List<HistoryConflict> Conflicts, Dictionary<string, string> Merged)> Checked(
        string cwd, string tip, string commit, (string Tree, IReadOnlyList<HistoryConflict> Conflicts) merged, Dictionary<string, string> env, CancellationToken ct)
    {
        string[] trees = [tip, commit, merged.Tree];
        // git has no object for a submodule, and it answers by lines.
        var listed = merged.Conflicts.ToLookup(c => c.Path.Contains('\n') || new[] { c.Base, c.Below, c.Commit }.Any(s => s?.Mode == "160000"), c => c.Path);
        var at = trees.Select(_ => new Dictionary<string, string>(StringComparer.Ordinal)).ToArray();
        if (listed[false].ToList() is { Count: > 0 } paths)
        {
            var found = await RunGitAsync(["cat-file", "--batch-check=%(objectname)", "-z"], cwd,
                string.Concat(trees.SelectMany(t => paths.Select(p => $"{t}:{p}\0"))), env, ct).ConfigureAwait(false);
            var lines = found.Stdout.Split('\n');
            if (found.ExitCode == 0 && !found.StdoutTruncated && lines.Length == trees.Length * paths.Count + 1)
                for (var i = 0; i < lines.Length - 1; i++)
                    // Else it says that there is nothing of that name.
                    if (lines[i].TrimEnd('\r') is var hash && hash.Length == merged.Tree.Length && hash.All(char.IsAsciiHexDigit)) at[i / paths.Count][paths[i % paths.Count]] = hash;
        }
        if (listed[true].Any())
            for (var i = 0; i < trees.Length; i++) await ObjectsAt(cwd, trees[i], listed[true], at[i], env, ct).ConfigureAwait(false);
        return ([.. merged.Conflicts.Select(c => c.Checked(at[0].GetValueOrDefault(c.Path), at[1].GetValueOrDefault(c.Path)))], at[2]);
    }

    /// <summary>Adds what the tree has at these paths. One that git cannot tell is missing, so nothing is concluded from it.</summary>
    private async Task ObjectsAt(
        string cwd, string tree, IEnumerable<string> paths, Dictionary<string, string> found, Dictionary<string, string> env, CancellationToken ct)
    {
        foreach (var some in paths.Chunk(100))
        {
            var list = await RunGitAsync(["--literal-pathspecs", "ls-tree", "-z", "--full-tree", tree, "--", .. some], cwd, env, ct).ConfigureAwait(false);
            if (list.ExitCode != 0 || list.StdoutTruncated) continue;
            foreach (var entry in list.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                if (entry.Split('\t', 2) is [var about, var path] && about.Split(' ') is [_, _, var hash]) found[path] = hash;
        }
    }

    /// <summary>What a merge takes for a commit with these files: the files themselves, or a commit for a git that insists on one.</summary>
    private async Task<string?> StandIn(string top, string tree, string parent, Version git, Dictionary<string, string> env, CancellationToken ct) =>
        git >= MergesTreesGit ? tree : await CommitTree(top, tree, parent, env, ct).ConfigureAwait(false);

    private async Task<string?> CommitTree(
        string cwd, string tree, string? parent, Dictionary<string, string> env, CancellationToken ct)
    {
        List<string> args = ["commit-tree", "--no-gpg-sign", "-m", "preview"];
        if (parent is not null) args.AddRange(["-p", parent]);
        args.Add(tree);
        var result = await RunGitAsync(args, cwd, env, ct).ConfigureAwait(false);
        return result.ExitCode == 0 ? NullIfEmpty(result.Stdout) : null;
    }

    private sealed record Commit(
        string Hash, string Parent, string Tree, string Author, string Email, string Date, string Message,
        string ParentTree, bool IsMerge)
    {
        public bool WasEmpty => Tree == ParentTree;

        /// <summary>What a plan calls it. For a piece of a commit, <see cref="Hash"/> is a commit in our own objects.</summary>
        public string Id { get; init; } = Hash;
    }

    /// <summary>
    /// The branch HEAD is on, or null. Not git's own short name, which is <c>heads/x</c> as soon as a tag is called x too.
    /// </summary>
    internal async Task<string?> BranchHere(string cwd, CancellationToken ct)
    {
        const string heads = "refs/heads/";
        var name = await Line(cwd, ct, "symbolic-ref", "--quiet", "HEAD").ConfigureAwait(false);
        return name?.StartsWith(heads, StringComparison.Ordinal) == true ? name[heads.Length..] : null;
    }

    /// <summary>The commits of a range, oldest first. Null when git cannot list them all.</summary>
    private async Task<List<Commit>?> Commits(string cwd, string range, CancellationToken ct)
    {
        // --boundary adds the commits right below the range, for the tree the first one was made on.
        var log = await Git(cwd, ct, "log", "--reverse", "--topo-order", "--boundary", "-z", "--no-show-signature", "--encoding=UTF-8",
            $"--format=%m{FieldSep}%H{FieldSep}%P{FieldSep}%T{FieldSep}%an{FieldSep}%ae{FieldSep}%ad{FieldSep}%B", "--date=raw", range).ConfigureAwait(false);
        // Cut short, the last message would be half a message that the user could then edit and keep.
        if (log.ExitCode != 0 || log.StdoutTruncated) return null;
        var listed = log.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(r => r.Trim('\n').Split(FieldSep[0], 8)).ToList();
        if (listed.Exists(f => f.Length != 8)) return null;
        var trees = listed.ToDictionary(f => f[1], f => f[3], StringComparer.Ordinal);
        return [.. listed.Where(f => f[0] != "-")
            .Select(f => new Commit(f[1], f[2], f[3], f[4], f[5], f[6], f[7].TrimEnd(), trees.GetValueOrDefault(f[2], ""), f[2].Contains(' ')))];
    }

    /// <summary>The title as git shows it (<c>%s</c>): the first paragraph on one line.</summary>
    internal static string Subject(string message) => string.Join(' ', message.Split('\n')
        .Select(l => l.TrimEnd()).SkipWhile(l => l.Length == 0).TakeWhile(l => l.Length > 0));

    /// <param name="Head">The commit HEAD is on, or null before the first one.</param>
    /// <param name="Branch">The branch HEAD is on, or null.</param>
    internal sealed record Work(string? Head, string? Branch, List<HistoryOpenFile> Files, int Untracked)
    {
        /// <summary>There are too many new files to list them, so they are only counted.</summary>
        internal bool NewOnesCounted { get; init; }
    }

    /// <summary>
    /// What is not as the branch has it, each new file by its own name. With more new files than git's answer has room for,
    /// they are only counted, a folder as one. Null when git cannot say.
    /// </summary>
    internal async Task<Work?> Uncommitted(HistoryPlace place, CancellationToken ct) =>
        await Status(place.Top, ct).ConfigureAwait(false) is { } open ? await Judge(place, open, ct).ConfigureAwait(false) : null;

    /// <summary>The same before <see cref="Judge"/>: what git says of the files, and not yet all that keeps one from going into a commit.</summary>
    private async Task<Work?> Status(string cwd, CancellationToken ct)
    {
        var status = await Git(cwd, ct, "status", "--porcelain=v2", "--branch", "--no-ahead-behind", "-z", "--no-renames", "--untracked-files=all").ConfigureAwait(false);
        var tooMany = status.StdoutTruncated;
        if (tooMany) status = await Git(cwd, ct, "status", "--porcelain=v2", "--branch", "--no-ahead-behind", "-z", "--no-renames", "--untracked-files=normal").ConfigureAwait(false);
        if (status.ExitCode != 0 || status.StdoutTruncated) return null;
        var files = new List<HistoryOpenFile>();
        var lines = status.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var (head, branch) = HeadIn(lines);
        foreach (var line in lines)
        {
            // A folder is listed by its name only when it is a repository of its own.
            if (line[0] == '?') files.Add(new("?", line[2..], Problem: line[^1] == '/' ? HistoryOpenProblem.Submodule : null));
            // "u XY sub m1 m2 m3 mW h1 h2 h3 path" and "1 XY sub mH mI mW hH hI path".
            else if (line[0] == 'u') files.Add(new("U", line.Split(' ', 11)[^1], Problem: HistoryOpenProblem.Conflict));
            else if (line[0] == '1' && line.Split(' ', 9) is [_, [var staged, var changed], var sub, _, var mode, _, _, var hash, var path])
                files.Add(new((changed == '.' ? staged : changed).ToString(), path, Problem:
                    sub[0] == 'S' ? HistoryOpenProblem.Submodule : staged != '.' && changed != '.' ? HistoryOpenProblem.StagedInPart : null)
                    { Staged = staged is not ('.' or 'D') && changed == '.' ? $"{mode} {hash}" : null });
        }
        var untracked = files.Count(f => f.Status == "?");
        return new(head, branch, files, untracked) { NewOnesCounted = tooMany };
    }

    /// <summary>Names what keeps a file from going into a commit, where it is not its own status.</summary>
    private async Task<Work> Judge(HistoryPlace place, Work open, CancellationToken ct)
    {
        var files = open.Files;
        // Staged as deleted, and there again: git names it twice.
        var twice = files.GroupBy(f => f.Path, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        static IEnumerable<string> Above(string path)
        {
            for (var at = path.TrimEnd('/').LastIndexOf('/'); at > 0; at = path.LastIndexOf('/', at - 1)) yield return path[..at];
        }
        var names = files.Select(f => f.Path.TrimEnd('/')).ToHashSet(StringComparer.Ordinal);
        var folders = files.SelectMany(f => Above(f.Path)).ToHashSet(StringComparer.Ordinal);
        HashSet<string>? inside = null;
        // Without this file git leaves nothing out, whatever the setting says.
        if (files.Count > 0 && File.Exists(Path.Combine(place.GitDir, "info", "sparse-checkout"))
            && await Line(place.Top, ct, "config", "--type=bool", "core.sparseCheckout").ConfigureAwait(false) == "true")
        {
            // A git without this command (before 2.41) takes none.
            var rules = await RunGitAsync(["sparse-checkout", "check-rules", "-z"], place.Top, string.Concat(names.Select(n => n + "\0")), ct).ConfigureAwait(false);
            inside = rules.ExitCode == 0 && !rules.StdoutTruncated ? rules.Stdout.Split('\0').ToHashSet(StringComparer.Ordinal) : [];
        }
        string? Why(HistoryOpenFile f) => f.Problem
            ?? (twice.Contains(f.Path) ? HistoryOpenProblem.StagedInPart
                : folders.Contains(f.Path) || Above(f.Path).Any(names.Contains) ? HistoryOpenProblem.FileAndFolder
                : inside?.Contains(f.Path) == false ? HistoryOpenProblem.OutsideSparse
                // A name that is not UTF-8 cannot be given back to git.
                : f.Path.Contains('\uFFFD') ? HistoryOpenProblem.Unreadable : null);
        return open with { Files = [.. files.Where(f => !open.NewOnesCounted || f.Status != "?").Select(f => f with { Problem = Why(f) })] };
    }

    /// <summary>The commit and the branch HEAD is on, as the lines of <c>git status --porcelain=v2 --branch</c> begin.</summary>
    internal static (string? Head, string? Branch) HeadIn(IEnumerable<string> lines)
    {
        const string oid = "# branch.oid ", name = "# branch.head ";
        (string? Head, string? Branch) at = default;
        foreach (var line in lines.TakeWhile(l => l[0] == '#'))
            if (line.StartsWith(oid, StringComparison.Ordinal) && line[oid.Length] != '(') at.Head = line[oid.Length..];
            else if (line.StartsWith(name, StringComparison.Ordinal) && line[name.Length..] is var branch and not "(detached)") at.Branch = branch;
        return at;
    }

    private async Task<(string? Onto, (HistoryPlace, string, string)? Base)> DefaultBase(string cwd, string? branch, CancellationToken ct)
    {
        var remote = await Line(cwd, ct, "symbolic-ref", "--quiet", "--short", "refs/remotes/origin/HEAD").ConfigureAwait(false);
        foreach (var candidate in new[] { remote, "main", "master" })
        {
            if (candidate is null) continue;
            if (candidate == branch || candidate == "origin/" + branch)
                return await Line(cwd, ct, "rev-parse", "--abbrev-ref", "--symbolic-full-name", Upstream).ConfigureAwait(false) is { } upstream
                    ? (upstream, await PlaceAndBase(cwd, upstream, ct).ConfigureAwait(false)) : default;
            if (await PlaceAndBase(cwd, candidate, ct).ConfigureAwait(false) is { } found) return (candidate, found);
        }
        return default;
    }

    private async Task<bool> OperationInProgress(string cwd, CancellationToken ct) =>
        await Line(cwd, ct, "rev-parse", "--absolute-git-dir").ConfigureAwait(false) is { } gitDir && HistoryPlace.OperationInProgress(gitDir);

    /// <summary>False once every commit the proposal is about has been replaced: nothing of it would be left to show.</summary>
    public async Task<bool> IsAboutAsync(string cwd, HistoryProposal proposal, string head, CancellationToken ct)
    {
        if (head == proposal.Head) return true;
        var commits = await Git(cwd, ct, "rev-list", head, "^" + proposal.OntoHash).ConfigureAwait(false);
        return commits.ExitCode == 0 && commits.Stdout.Split('\n').Intersect(proposal.Plan.Commits, StringComparer.Ordinal).Any();
    }

    public async Task<HistoryProposalOffer> OfferAsync(string cwd, HistoryProposal proposal, string? head, bool shown, CancellationToken ct) =>
        new(proposal.Summary,
            head == proposal.Head && await Resolve(cwd, proposal.Summary.Onto, ct).ConfigureAwait(false) == proposal.OntoHash,
            shown, shown ? proposal.Reasons : null);

    private Task<string?> Resolve(string cwd, string name, CancellationToken ct) =>
        Line(cwd, ct, "rev-parse", "--verify", "--quiet", "--end-of-options", name + "^{commit}");

    private async Task<int> Count(string cwd, CancellationToken ct, params string[] range) =>
        int.TryParse(await Line(cwd, ct, ["rev-list", "--count", .. range]).ConfigureAwait(false),
            NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private async Task<string?> Line(string cwd, CancellationToken ct, params string[] args)
    {
        var result = await Git(cwd, ct, args).ConfigureAwait(false);
        return result.ExitCode == 0 ? NullIfEmpty(result.Stdout) : null;
    }

    private Task<GitCommandResult> Git(string cwd, CancellationToken ct, params string[] args) =>
        RunGitAsync(args, cwd, ReadOnlyEnvironment, ct);

    private static string? NullIfEmpty(string text) => text.Trim() is { Length: > 0 } t ? t : null;

    private static HistoryPreview Refused(string reason) => new() { Refusal = reason };

    internal static Version? ParseVersion(string text) =>
        VersionPattern().Match(text) is { Success: true } m ? new Version(
            int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)) : null;

    [GeneratedRegex(@"(\d{1,4})\.(\d{1,4})")]
    private static partial Regex VersionPattern();
}
