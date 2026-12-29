using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>Common base parameters for Git RPCs. The working directory is always explicit.</summary>
public record GitCwdRequest([property: JsonPropertyName("cwd")] string Cwd);
public sealed record GitPathsRequest(string Cwd, IReadOnlyList<string> Paths) : GitCwdRequest(Cwd);
public sealed record GitPatchRequest(string Cwd, string Patch) : GitCwdRequest(Cwd);
public sealed record GitCommitRequest(string Cwd, string Message, bool Amend = false) : GitCwdRequest(Cwd);
public sealed record GitDiffRequest(string Cwd, bool Staged = false, string? Path = null) : GitCwdRequest(Cwd);
public sealed record GitBlameRequest(string Cwd, string Path, int? StartLine = null, int? EndLine = null) : GitCwdRequest(Cwd);
/// <summary><c>Hash</c> names the stash that was shown: positions shift with every push and drop, so it wins over <c>Index</c>.</summary>
public sealed record GitIndexRequest(string Cwd, int? Index = null, string? Hash = null) : GitCwdRequest(Cwd);
public sealed record GitStashPushRequest(string Cwd, string? Message = null, bool IncludeUntracked = false) : GitCwdRequest(Cwd);
public sealed record GitCountRequest(string Cwd, int Count = 50) : GitCwdRequest(Cwd);
/// <summary>
/// <c>Onto</c>: the branch, tag or commit to replay onto; without it the host picks the main branch.
/// <c>Remembers</c>: the window can show and change remembered answers; without it they are not used.
/// <c>Proposal</c>: show this proposal, on its own base, in place of the user's draft. One that is gone shows the draft.
/// </summary>
public sealed record GitHistoryPreviewRequest(string Cwd, string? Onto = null, bool Remembers = false, string? Proposal = null) : GitCwdRequest(Cwd);
/// <summary>
/// The commits the branch should become, oldest first, each as the hashes it is made of, and the ones taken out.
/// <c>Branch</c> (null for a detached HEAD) and <c>Version</c> are the ones the preview gave; an edit on an older
/// version is not accepted. <c>Name</c> is what the version is called. <c>Messages</c> are the new commit messages,
/// for commits in <c>Steps</c> or <c>Dropped</c>. <c>Answers</c> are the user's
/// answers to conflicts; null, from a window that does not know them, keeps the ones the draft has. <c>Uncommitted</c>, the
/// changed files that go into a commit, and <c>Splits</c>, in the same way. A split commit is named by its pieces everywhere
/// else in the plan: its hash with /1, /2 and so on.
/// </summary>
public sealed record GitHistoryEditRequest(string Cwd, long Version, string Name, IReadOnlyList<IReadOnlyList<string>> Steps,
    IReadOnlyList<string> Dropped, string? Branch = null, IReadOnlyList<GitHistoryMessage>? Messages = null,
    IReadOnlyList<GitHistoryAnswer>? Answers = null, IReadOnlyList<GitHistoryUncommitted>? Uncommitted = null,
    IReadOnlyList<GitHistorySplit>? Splits = null) : GitCwdRequest(Cwd);
/// <summary>The commit <c>Hash</c> in pieces. <c>Pieces</c> are what goes into each but the last, which has all the rest.</summary>
public sealed record GitHistorySplit(string Hash, IReadOnlyList<IReadOnlyList<GitHistoryChoice>> Pieces);
/// <summary>Changes of one file by their places in the reply to <see cref="GitHistoryChangesRequest"/>; without <c>Parts</c> the whole file.</summary>
public sealed record GitHistoryChoice(string Path, IReadOnlyList<int>? Parts = null);
/// <summary>
/// What the commit <c>Hash</c> changes, file by file, to choose from when it is split; or instead of it <c>Path</c>, a file that is not
/// committed, as the preview names it.
/// </summary>
public sealed record GitHistoryChangesRequest(string Cwd, string? Hash = null, string? Path = null) : GitCwdRequest(Cwd);
/// <summary>
/// The changed file <c>Path</c>, as the preview names it, goes into the commit <c>Into</c>. With <c>Parts</c> only these of its changes,
/// by their places in the reply to <see cref="GitHistoryChangesRequest"/>, whose <c>Diff</c> goes with them. A window that does not know
/// parts leaves out <c>Whole</c>: a choice the draft has for this file then stays, so that nothing goes in that nobody chose.
/// </summary>
public sealed record GitHistoryUncommitted(string Path, string Into, IReadOnlyList<int>? Parts = null, string? Diff = null, bool Whole = false);
/// <summary>
/// A plan in the form of <see cref="GitHistoryEditRequest"/>, worked out and not kept. It names every commit of the
/// branch, in <c>Steps</c> or in <c>Dropped</c>; without <c>Steps</c>, those not dropped stay as they are.
/// </summary>
public record GitHistoryTryRequest(string Cwd, string? Onto = null, IReadOnlyList<IReadOnlyList<string>>? Steps = null,
    IReadOnlyList<string>? Dropped = null, IReadOnlyList<GitHistoryMessage>? Messages = null,
    IReadOnlyList<GitHistoryAnswer>? Answers = null) : GitCwdRequest(Cwd);
/// <summary>The same plan, for the user to decide on: <c>Title</c> says what it is for, <c>Reasons</c> why, per commit.</summary>
public sealed record GitHistoryProposeRequest(string Cwd, string Title, IReadOnlyList<GitHistoryMessage>? Reasons = null, string? Onto = null,
    IReadOnlyList<IReadOnlyList<string>>? Steps = null, IReadOnlyList<string>? Dropped = null, IReadOnlyList<GitHistoryMessage>? Messages = null,
    IReadOnlyList<GitHistoryAnswer>? Answers = null) : GitHistoryTryRequest(Cwd, Onto, Steps, Dropped, Messages, Answers);
/// <summary><c>Take</c>: put the proposal in the draft of its branch, as one more version. Either way it is then gone.</summary>
public sealed record GitHistorySettleRequest(string Cwd, string Proposal, bool Take) : GitCwdRequest(Cwd);
public sealed record GitHistoryRequestApplyRequest(string Cwd, string Proposal) : GitCwdRequest(Cwd);
/// <summary><c>Command</c>, <c>First</c> and <c>Again</c> as in <see cref="GitHistoryTestRequest"/>.</summary>
public sealed record GitHistoryRequestTestRequest(string Cwd, string Proposal, string Command, string? First = null, bool Again = false) : GitCwdRequest(Cwd);
/// <summary><c>Text</c>: the whole message, title and body; in a proposal's reasons, one line.</summary>
public sealed record GitHistoryMessage(string Hash, string Text);
/// <summary>
/// For the file <c>Path</c> and the three objects the question named (null or left out: that side has no such file). <c>Take</c> is
/// "below" (the file as the result has it so far), "commit" (the commit's own), "text", with the whole file in <c>Text</c>, or
/// "ask", to be asked although there is a remembered answer. Apply remembers the answer when <c>Remember</c> is true, and
/// forgets the one it remembered before when it is false.
/// </summary>
public sealed record GitHistoryAnswer(string Path, string? Base = null, string? BelowHash = null, string? CommitHash = null, string Take = "", string? Text = null, bool? Remember = null);
/// <summary><c>At</c>: 0 is the branch as it is, n the n-th version of its draft.</summary>
public sealed record GitHistoryGoToRequest(string Cwd, long Version, int At, string? Branch = null) : GitCwdRequest(Cwd);
/// <summary>
/// Make the result on screen real. <c>Head</c>, <c>OntoHash</c>, <c>Version</c>, <c>Remembered</c> and <c>Uncommitted</c> are the ones its preview gave;
/// when any of them is not the same any more, nothing happens.
/// </summary>
public sealed record GitHistoryApplyRequest(string Cwd, string Head, string OntoHash, long Version, string? Onto = null,
    string? Remembered = null, IReadOnlyList<GitHistoryStackMove>? Stack = null, string? Uncommitted = null) : GitCwdRequest(Cwd);
/// <summary>
/// Run <c>Command</c> on every commit that the result on screen would make, and <c>First</c> once before that. The other values are those of
/// <see cref="GitHistoryApplyRequest"/>. Commits whose files have a result for the same commands are left out unless <c>Again</c>.
/// </summary>
public sealed record GitHistoryTestRequest(string Cwd, string Head, string OntoHash, long Version, string Command, string? First = null,
    bool Again = false, string? Onto = null, string? Remembered = null, string? Uncommitted = null) : GitCwdRequest(Cwd);
public sealed record GitHistoryTestStopRequest(string Cwd, string? Branch = null) : GitCwdRequest(Cwd);
/// <summary>The results of these commands for <c>Trees</c>, as <c>resultCommits</c> of the preview names them; without a command only the run, and those of other branches of this worktree.</summary>
public sealed record GitHistoryTestResultsRequest(string Cwd, string? Command, IReadOnlyList<string> Trees, string? First = null, string? Branch = null)
    : GitCwdRequest(Cwd);
/// <summary>Another branch to move along, if it is still at the commit <c>From</c>.</summary>
public sealed record GitHistoryStackMove(string Name, string From);
/// <summary>Put the branch back on the commits of <c>RestorePoint</c>, if it is still at <c>Head</c>.</summary>
public sealed record GitHistoryGoBackRequest(string Cwd, string RestorePoint, string Head,
    IReadOnlyList<GitHistoryStackMove>? Stack = null) : GitCwdRequest(Cwd);
/// <summary>
/// Put <c>Head</c> on the remote branch <c>Name</c> (<c>origin/feature</c>). When <c>Branch</c> here is not at <c>Head</c>, or
/// the remote branch not at <c>Tip</c>, nothing happens.
/// </summary>
public sealed record GitHistoryPushRequest(string Cwd, string Branch, string Head, string Name, string Tip) : GitCwdRequest(Cwd);
/// <summary>
/// Delete <c>RestorePoint</c>, if it still names the commit <c>Hash</c> and no more commits are on no branch or tag
/// than <c>OnlyHere</c>, the number the user was shown; null when they were shown that it is not known.
/// </summary>
public sealed record GitHistoryForgetRequest(string Cwd, string RestorePoint, string Hash, int? OnlyHere = null) : GitCwdRequest(Cwd);
/// <summary>The commit graph: the last <c>Count</c> commits of HEAD, or of every ref when <c>All</c>.</summary>
public sealed record GitDagRequest(string Cwd, int Count = 50, bool All = false) : GitCwdRequest(Cwd);
public sealed record GitNameRequest(string Cwd, string Name) : GitCwdRequest(Cwd);
public sealed record GitTagCreateRequest(string Cwd, string Name, string? Message = null, string? Hash = null) : GitCwdRequest(Cwd);
public sealed record GitRefRequest(string Cwd, string Hash) : GitCwdRequest(Cwd);
public sealed record GitBisectStartRequest(string Cwd, string Bad, string Good) : GitCwdRequest(Cwd);
public sealed record GitPushRequest(string Cwd, string? Remote = null, string? Branch = null, bool SetUpstream = false) : GitCwdRequest(Cwd);
public sealed record GitPullRequest(string Cwd, string? Remote = null, string? Branch = null, bool Rebase = false) : GitCwdRequest(Cwd);
public sealed record GitFetchRequest(string Cwd, string? Remote = null, bool Prune = false) : GitCwdRequest(Cwd);
/// <summary>The patch of ONE root-relative <c>Path</c> since the branch left <c>Base</c>; <c>OldPath</c> is a rename's source, so git pairs the two.</summary>
public sealed record GitDiffSinceBaseRequest(string Cwd, string Base, string? Path = null, string? OldPath = null) : GitCwdRequest(Cwd);
/// <summary>The change inventory since the branch left <c>Base</c>, optionally under one root-relative <c>PathPrefix</c>.</summary>
public sealed record GitChangesSinceBaseRequest(string Cwd, string Base, string? PathPrefix = null) : GitCwdRequest(Cwd);
/// <summary>Add a worktree at an absolute, not-yet-existing <c>Path</c> on a new branch <c>Branch</c> cut from <c>Base</c> (default HEAD). A <c>TaskId</c> binds the worktree to that task: later requests naming the task are held to it.</summary>
public sealed record GitWorktreeAddRequest(string Cwd, string Path, string Branch, string? Base = null, string? TaskId = null) : GitCwdRequest(Cwd);
/// <summary>
/// Remove the worktree at <c>Path</c>. Refused while it holds anything unsaved unless <c>Acknowledge</c>
/// names exactly the kinds of loss the refusal listed (dirty, untracked, stashed, in-progress, unpushed).
/// <c>WorkerProcessId</c> names the terminal that works in it: the host ends that one, and waits until it is gone,
/// once nothing stands against the removal. The caller must be allowed to end it, as for <c>process.kill</c>.
/// </summary>
public sealed record GitWorktreeRemoveRequest(string Cwd, string Path, IReadOnlyList<string>? Acknowledge = null,
    string? WorkerProcessId = null) : GitCwdRequest(Cwd);
public sealed record GitWorktreePathRequest(string Cwd, string Path) : GitCwdRequest(Cwd);
public sealed record GitBranchCreateRequest(string Cwd, string Name, string? Base = null) : GitCwdRequest(Cwd);
/// <summary>Delete a branch. Unmerged work needs <c>Acknowledge: ["unmerged"]</c>.</summary>
public sealed record GitBranchDeleteRequest(string Cwd, string Name, IReadOnlyList<string>? Acknowledge = null) : GitCwdRequest(Cwd);
public sealed record GitBranchesRequest(string Cwd, bool All = false) : GitCwdRequest(Cwd);
public sealed record GitMergeRequest(string Cwd, string Branch, bool NoFf = false, bool Squash = false) : GitCwdRequest(Cwd);
public sealed record GitRebaseRequest(string Cwd, string Onto, bool Interactive = false) : GitCwdRequest(Cwd);
public sealed record GitConflictRequest(string Cwd, string Path, string? Side = null) : GitCwdRequest(Cwd);
public sealed record GitResolveFileRequest(string Cwd, string Path, string? Content = null) : GitCwdRequest(Cwd);
/// <summary><c>Expected</c>: the plan the edit started from. The host refuses the edit when the rebase has moved on since.</summary>
public sealed record GitRebaseTodoRequest(string Cwd, IReadOnlyList<GitRebaseTodoItem> Entries,
    IReadOnlyList<GitRebaseTodoItem>? Expected = null) : GitCwdRequest(Cwd);
public sealed record GitRebaseTodoItem(string Action, string Hash, string Subject);

public sealed record GitCommandResponse(bool Success, string? Output = null, string? Error = null);
