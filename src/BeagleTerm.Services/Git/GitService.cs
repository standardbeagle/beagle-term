namespace BeagleTerm.PowerShell.Git;

/// <summary>
/// Delegate for running a process and capturing output.
/// Signature: (command, arguments, workingDirectory, ct) => (stdout, stderr, exitCode).
/// </summary>
public delegate Task<(string Stdout, string Stderr, int ExitCode)> ProcessRunnerDelegate(
    string command, IReadOnlyList<string> arguments, string? workingDirectory, CancellationToken ct);

/// <summary>
/// Facade that delegates git operations to domain-specific sub-services.
/// Callers that need only one domain can inject the sub-service directly.
/// </summary>
public sealed class GitService
{
    public GitStatusService Status { get; }
    public GitBlameService Blame { get; }
    public GitBisectService Bisect { get; }
    public GitDagService Dag { get; }
    public GitBranchService Branch { get; }

    /// <summary>
    /// Creates a GitService using the local ProcessRunner.
    /// </summary>
    public GitService()
    {
        Status = new GitStatusService();
        Blame = new GitBlameService();
        Bisect = new GitBisectService();
        Dag = new GitDagService();
        Branch = new GitBranchService();
    }

    /// <summary>
    /// Creates a GitService using a custom process runner (e.g., for remote execution).
    /// </summary>
    public GitService(ProcessRunnerDelegate processRunner)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        Status = new GitStatusService(processRunner);
        Blame = new GitBlameService(processRunner);
        Bisect = new GitBisectService(processRunner);
        Dag = new GitDagService(processRunner);
        Branch = new GitBranchService(processRunner);
    }

    // ── Delegated core methods ──────────────────────────────────────────

    public Task<GitCommandResult> RunGitAsync(
        IReadOnlyList<string> args, string workDir, CancellationToken ct = default)
        => Status.RunGitAsync(args, workDir, ct);

    /// <inheritdoc cref="GitHistoryPreviewService.LastingNameAsync"/>
    public Task<string?> GetLastingName(string dir, string commit, CancellationToken ct = default)
        => new GitHistoryPreviewService().LastingNameAsync(dir, commit, ct);

    public Task<bool> IsGitRepository(string dir, CancellationToken ct = default)
        => Status.IsGitRepository(dir, ct);

    public Task<string?> GetRepositoryRoot(string dir, CancellationToken ct = default)
        => Status.GetRepositoryRoot(dir, ct);

    // ── Status / Staging / Diff ─────────────────────────────────────────

    public Task<GitStatusResult> GetStatus(string dir, CancellationToken ct = default)
        => Status.GetStatus(dir, ct);

    public Task<GitCommandResult> StageFiles(string dir, IEnumerable<string> paths, CancellationToken ct = default)
        => Status.StageFiles(dir, paths, ct);

    public Task<GitCommandResult> UnstageFiles(string dir, IEnumerable<string> paths, CancellationToken ct = default)
        => Status.UnstageFiles(dir, paths, ct);

    public Task<GitCommandResult> StageAll(string dir, CancellationToken ct = default)
        => Status.StageAll(dir, ct);

    public Task<GitCommandResult> StageHunk(string dir, string patchContent, CancellationToken ct = default)
        => Status.StageHunk(dir, patchContent, ct);

    public Task<GitDiffResult> GetDiff(string dir, bool staged = false, string? path = null, CancellationToken ct = default)
        => Status.GetDiff(dir, staged, path, ct);

    public Task<GitPatchSinceBase> GetDiffSinceBase(string dir, string baseRef, string? path = null, string? oldPath = null, CancellationToken ct = default)
        => Status.GetDiffSinceBase(dir, baseRef, path, oldPath, ct);

    public Task<GitChangesSinceBase> GetChangesSinceBase(string dir, string baseRef, string? pathPrefix = null, CancellationToken ct = default)
        => Status.GetChangesSinceBase(dir, baseRef, pathPrefix, ct);

    public Task<GitDiffResult> GetDiffBetween(string dir, string from, string to, CancellationToken ct = default)
        => Status.GetDiffBetween(dir, from, to, ct);

    public Task<GitCommandResult> Commit(string dir, string message, bool amend = false, CancellationToken ct = default)
        => Status.Commit(dir, message, amend, ct);

    // ── Blame ───────────────────────────────────────────────────────────

    public Task<GitBlameResult> GetBlame(string dir, string path, int? startLine = null, int? endLine = null, CancellationToken ct = default)
        => Blame.GetBlame(dir, path, startLine, endLine, ct);

    // ── Bisect ──────────────────────────────────────────────────────────

    public Task<GitCommandResult> StartBisect(string dir, string bad, string good, CancellationToken ct = default)
        => Bisect.StartBisect(dir, bad, good, ct);

    public Task<GitCommandResult> BisectGood(string dir, string? rev = null, CancellationToken ct = default)
        => Bisect.BisectGood(dir, rev, ct);

    public Task<GitCommandResult> BisectBad(string dir, string? rev = null, CancellationToken ct = default)
        => Bisect.BisectBad(dir, rev, ct);

    public Task<GitCommandResult> BisectSkip(string dir, string? rev = null, CancellationToken ct = default)
        => Bisect.BisectSkip(dir, rev, ct);

    public Task<GitCommandResult> BisectReset(string dir, CancellationToken ct = default)
        => Bisect.BisectReset(dir, ct);

    public Task<List<GitBisectLogEntry>> GetBisectLog(string dir, CancellationToken ct = default)
        => Bisect.GetBisectLog(dir, ct);

    public Task<GitBisectState> GetBisectState(string dir, CancellationToken ct = default)
        => Bisect.GetBisectState(dir, ct);

    // ── DAG / Log / Stash / Reflog / Tags ───────────────────────────────

    public Task<List<GitCommitInfo>> GetLog(string dir, int count = 50, string? path = null, string? author = null, string? since = null, string? until = null, string? branch = null, CancellationToken ct = default)
        => Dag.GetLog(dir, count, path, author, since, until, branch, ct);

    public Task<(GitCommitInfo? Commit, List<GitCommitFileStat> FileStats)> GetCommitDetail(string dir, string hash, CancellationToken ct = default)
        => Dag.GetCommitDetail(dir, hash, ct);

    public Task<GitDagResult> GetDag(string dir, int count = 100, bool all = false, CancellationToken ct = default)
        => Dag.GetDag(dir, count, all, ct);

    public Task<List<GitStashEntry>> ListStash(string dir, CancellationToken ct = default)
        => Dag.ListStash(dir, ct);

    public Task<GitDiffResult> ShowStash(string dir, int index, CancellationToken ct = default)
        => Dag.ShowStash(dir, index, ct);

    public Task<GitCommandResult> PushStash(string dir, string? message = null, bool includeUntracked = false, CancellationToken ct = default)
        => Dag.PushStash(dir, message, includeUntracked, ct);

    public Task<GitCommandResult> PopStash(string dir, int? index = null, CancellationToken ct = default)
        => Dag.PopStash(dir, index, ct);

    public Task<GitCommandResult> DropStash(string dir, int index, CancellationToken ct = default)
        => Dag.DropStash(dir, index, ct);

    public Task<GitCommandResult> ApplyStash(string dir, int? index = null, CancellationToken ct = default)
        => Dag.ApplyStash(dir, index, ct);

    public Task<List<GitReflogEntry>> GetReflog(string dir, int count = 50, CancellationToken ct = default)
        => Dag.GetReflog(dir, count, ct);

    public Task<List<GitTagInfo>> ListTags(string dir, CancellationToken ct = default)
        => Dag.ListTags(dir, ct);

    public Task<GitCommandResult> CreateTag(string dir, string name, string? message = null, string? hash = null, CancellationToken ct = default)
        => Dag.CreateTag(dir, name, message, hash, ct);

    public Task<GitCommandResult> DeleteTag(string dir, string name, CancellationToken ct = default)
        => Dag.DeleteTag(dir, name, ct);

    // ── Branches / Remotes ──────────────────────────────────────────────

    public Task<List<GitBranchInfo>> GetBranches(string dir, bool all = false, CancellationToken ct = default)
        => Branch.GetBranches(dir, all, ct);

    public Task<List<GitRemoteInfo>> GetRemotes(string dir, CancellationToken ct = default)
        => Branch.GetRemotes(dir, ct);

    public Task<GitCommandResult> CreateBranch(string dir, string name, string? startPoint = null, CancellationToken ct = default)
        => Branch.CreateBranch(dir, name, startPoint, ct);

    public Task<GitCommandResult> DeleteBranch(string dir, string name, bool force = false, CancellationToken ct = default)
        => Branch.DeleteBranch(dir, name, force, ct);

    public Task<GitCommandResult> SwitchBranch(string dir, string name, CancellationToken ct = default)
        => Branch.SwitchBranch(dir, name, ct);

    public Task<GitCommandResult> Push(string dir, string? remote = null, string? branch = null, bool setUpstream = false, CancellationToken ct = default)
        => Branch.Push(dir, remote, branch, setUpstream, ct);

    public Task<GitCommandResult> Pull(string dir, string? remote = null, string? branch = null, bool rebase = false, CancellationToken ct = default)
        => Branch.Pull(dir, remote, branch, rebase, ct);

    public Task<GitCommandResult> Fetch(string dir, string? remote = null, bool prune = false, CancellationToken ct = default)
        => Branch.Fetch(dir, remote, prune, ct);

    // ── Merge / Rebase / Cherry-Pick / Conflict ─────────────────────────

    public Task<GitMergeState> GetMergeState(string dir, CancellationToken ct = default)
        => Branch.GetMergeState(dir, ct);

    public Task<GitRebaseState?> GetRebaseState(string dir, CancellationToken ct = default)
        => Branch.GetRebaseState(dir, ct);

    public Task<GitConflictFile?> GetConflictFile(string dir, string path, CancellationToken ct = default)
        => Branch.GetConflictFile(dir, path, ct);

    public Task<GitCommandResult> Merge(string dir, string branch, bool noFf = false, bool squash = false, CancellationToken ct = default)
        => Branch.Merge(dir, branch, noFf, squash, ct);

    public Task<GitCommandResult> MergeAbort(string dir, CancellationToken ct = default)
        => Branch.MergeAbort(dir, ct);

    public Task<GitCommandResult> MergeContinue(string dir, CancellationToken ct = default)
        => Branch.MergeContinue(dir, ct);

    public Task<GitCommandResult> Rebase(string dir, string onto, bool interactive = false, CancellationToken ct = default)
        => Branch.Rebase(dir, onto, interactive, ct);

    public Task<GitCommandResult> RebaseContinue(string dir, CancellationToken ct = default)
        => Branch.RebaseContinue(dir, ct);

    public Task<GitCommandResult> RebaseAbort(string dir, CancellationToken ct = default)
        => Branch.RebaseAbort(dir, ct);

    public Task<GitCommandResult> RebaseSkip(string dir, CancellationToken ct = default)
        => Branch.RebaseSkip(dir, ct);

    public Task<bool> EditRebaseTodo(string dir, List<GitRebaseTodoEntry> entries, CancellationToken ct = default)
        => Branch.EditRebaseTodo(dir, entries, ct);

    public Task<GitCommandResult> CherryPick(string dir, string hash, CancellationToken ct = default)
        => Branch.CherryPick(dir, hash, ct);

    public Task<GitCommandResult> CherryPickAbort(string dir, CancellationToken ct = default)
        => Branch.CherryPickAbort(dir, ct);

    public Task<GitCommandResult> CherryPickContinue(string dir, CancellationToken ct = default)
        => Branch.CherryPickContinue(dir, ct);

    public Task<GitCommandResult> MarkResolved(string dir, string path, CancellationToken ct = default)
        => Branch.MarkResolved(dir, path, ct);

    public Task<GitCommandResult> CheckoutConflict(string dir, string path, string side, CancellationToken ct = default)
        => Branch.CheckoutConflict(dir, path, side, ct);
}
